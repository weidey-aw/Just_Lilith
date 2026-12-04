using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using Il2CppInterop.Runtime.InteropTypes;
using Just_Lilith.Core.Llm;
using Just_Lilith.Sync;
using UnityEngine;

namespace Just_Lilith.Unity.Game;

internal sealed class LlmGameBridge : IOrdinaryChatOutputSink, IThinkingBubbleSink, IDisposable
{
	private sealed record PendingBubble(OrdinaryChatOutput Output, DateTimeOffset EnqueuedAt, BubblePresentationSchedule Timing)
	{
		public int Interruptions { get; set; }
		public bool WaitingLogged { get; set; }
		public bool RejectionLogged { get; set; }
	}

	private const float NativeEndGuardSeconds = 0.3f;
	private static readonly TimeSpan PlayerBubbleWait = TimeSpan.FromMinutes(5);

	[ThreadStatic]
	private static bool _callingForceSay;

	private readonly ManualLogSource _log;
	private readonly object _messageGate = new object();
	private readonly LinkedList<PendingBubble> _playerReplies = new LinkedList<PendingBubble>();
	private PendingBubble? _proactiveReply;
	private PendingBubble? _presenting;
	private OrdinaryChatOutput? _speechReady;
	private bool _speechPending;
	private string _lastDeliveryStatus = "尚无回复";
	private bool _thinkingRequested;
	private bool _thinkingShownForRequest;
	private IntPtr _thinkingNode;
	private float _thinkingShownAt;
	private int _disposed;

	private object? _dialogueManager;
	private RuntimeValueAccessor? _busyValue;
	private RuntimeValueAccessor? _dialogueActiveValue;
	private RuntimeValueAccessor? _currentNodeValue;
	private RuntimeValueAccessor? _currentNodeTextValue;
	private MethodInfo? _forceSay;
	private MethodInfo? _resetAutoDismiss;
	private MethodInfo? _isBubbleTyping;
	private float _nextResolveAt;
	private float _nextAttemptAt;
	private bool _readyLogged;
	private bool _unavailableLogged;

	private IntPtr _replyNode;
	private string? _replyText;
	private float _replyShownAt;
	private float _replyTypingFloor;
	private float _replyTypingObserved;
	private bool _replyTypingClosed;
	private float _replyHoldUntil;
	private float _speechProgressUntil;
	private float _nextKeepAliveAt;
	private bool _nativeActive;
	private IntPtr _nativeNode;
	private string? _nativeText;
	private long _nativeId;
	private float _nativeClearAt;

	internal static bool CallingForceSay => _callingForceSay;

	public LlmGameBridge(ManualLogSource log)
	{
		_log = log;
	}

	public string DeliveryStatus
	{
		get
		{
			lock (_messageGate)
			{
				int waiting = _playerReplies.Count + (_proactiveReply == null ? 0 : 1);
				return (_thinkingRequested ? "思考中 · " : "") + $"气泡等待 {waiting} · {_lastDeliveryStatus}";
			}
		}
	}

	internal bool IsConversationActive
	{
		get
		{
			lock (_messageGate)
			{
				return _thinkingRequested || _playerReplies.Count > 0 || _proactiveReply != null || _presenting != null;
			}
		}
	}

	public void ShowThinking()
	{
		lock (_messageGate)
		{
			if (_disposed != 0)
			{
				return;
			}
			_thinkingRequested = true;
			_thinkingShownForRequest = false;
			_lastDeliveryStatus = "等待模型输出";
		}
	}

	public void EndThinking()
	{
		lock (_messageGate)
		{
			_thinkingRequested = false;
		}
	}

	public void Publish(OrdinaryChatOutput output)
	{
		ArgumentNullException.ThrowIfNull(output);
		lock (_messageGate)
		{
			if (_disposed != 0)
			{
				throw new ObjectDisposedException(nameof(LlmGameBridge));
			}
			PendingBubble pending = new PendingBubble(output, DateTimeOffset.UtcNow, BubbleSpeechSync.Plan(output));
			_thinkingRequested = false;
			if (output.IsProactive)
			{
				if (_proactiveReply != null || _presenting?.Output.IsProactive == true)
				{
					LogDeliveryEnd(pending, "dropped", "proactive_already_pending");
					return;
				}
				_proactiveReply = pending;
			}
			else
			{
				_playerReplies.AddLast(pending);
			}
			_lastDeliveryStatus = "等待气泡 " + MessageTag(output.MessageId);
			_log.LogInfo($"module=GameBridge; event=reply_queued; message_id={output.MessageId}; proactive={output.IsProactive}");
		}
	}

	public bool TryDequeueTtsText(out OrdinaryChatOutput? output)
	{
		lock (_messageGate)
		{
			output = _speechReady;
			_speechReady = null;
			return output != null;
		}
	}

	public void ClearPendingSpeech()
	{
		lock (_messageGate)
		{
			_speechReady = null;
			_speechPending = false;
		}
	}

	internal bool OwnsReplyBubble(Guid messageId)
	{
		lock (_messageGate)
		{
			return _replyNode != IntPtr.Zero && _presenting?.Output.MessageId == messageId;
		}
	}

	internal void OnReplySpeechFinished(Guid messageId, bool played)
	{
		lock (_messageGate)
		{
			if (_presenting?.Output.MessageId == messageId)
			{
				_speechPending = false;
				if (played)
				{
					_replyHoldUntil = Math.Max(_replyHoldUntil, Time.unscaledTime + (float)BubblePresentationTiming.PostSpeechTailSeconds.TotalSeconds);
				}
			}
		}
	}

	internal void OnReplySpeechChunkStarted(Guid messageId, double durationSeconds)
	{
		lock (_messageGate)
		{
			if (_presenting?.Output.MessageId == messageId)
			{
				// 语音还在推进时给当前段播完，并为下一段留出合成时间。
				_speechProgressUntil = Time.unscaledTime + (float)durationSeconds + 15f;
			}
		}
	}

	// The same observation is also made each frame, for native dialogue paths that bypass these hooks.
	internal void ObserveNativeDialogue(object manager)
	{
		lock (_messageGate)
		{
			try
			{
				if (_disposed == 0 && _dialogueManager is UnityEngine.Object current &&
					manager is UnityEngine.Object caller && current == caller)
				{
					ObserveDialogue(Time.unscaledTime);
				}
			}
			catch (Exception error)
			{
				LogDisplayFailure(error);
			}
		}
	}

	internal event Action<Guid>? ReplyInterrupted;

	public void Update()
	{
		lock (_messageGate)
		{
			if (_disposed != 0)
			{
				return;
			}
			DateTimeOffset utcNow = DateTimeOffset.UtcNow;
			ExpirePendingReplies(utcNow);
			if (!ResolveDialogueManager())
			{
				InterruptReply("manager_unavailable");
				return;
			}
			try
			{
				float now = Time.unscaledTime;
				bool nativeBusy = ObserveDialogue(now);
				if (_presenting != null)
				{
					UpdateReplyHold(now);
					return;
				}
				PendingBubble? pending = _playerReplies.First?.Value ?? _proactiveReply;
				if (nativeBusy)
				{
					if (pending != null && !pending.WaitingLogged)
					{
						pending.WaitingLogged = true;
						_log.LogInfo($"module=GameBridge; event=bubble_waiting; message_id={pending.Output.MessageId}; native_id={_nativeId}; reason=native_busy");
					}
					return;
				}
				if (now < _nextAttemptAt)
				{
					return;
				}
				if (pending == null)
				{
					if (_thinkingRequested && !_thinkingShownForRequest && !IsDialogueActive())
					{
						_nextAttemptAt = now + (float)BubbleDeliveryRetryPolicy.RetryInterval.TotalSeconds;
						if (TryShowBubble(BubblePresentationTiming.ThinkingText, out _thinkingNode))
						{
							_thinkingShownForRequest = true;
							_thinkingShownAt = now;
							_log.LogInfo("module=GameBridge; event=thinking_shown; source=DialogueManager.ForceSay");
						}
					}
					return;
				}
				if (utcNow - pending.EnqueuedAt < pending.Timing.Delay ||
					(_thinkingNode != IntPtr.Zero && now - _thinkingShownAt < BubblePresentationTiming.ThinkingMinimumVisible.TotalSeconds))
				{
					return;
				}
				_nextAttemptAt = now + (float)BubbleDeliveryRetryPolicy.RetryInterval.TotalSeconds;
				PresentReply(pending, now);
			}
			catch (Exception error)
			{
				LogDisplayFailure(error);
			}
		}
	}

	private bool ObserveDialogue(float now)
	{
		bool active = IsDialogueActive();
		string? text = null;
		IntPtr node = active ? GetCurrentNode(out text) : IntPtr.Zero;
		bool ownReply = active && node != IntPtr.Zero && node == _replyNode && text == _replyText;
		bool ownThinking = active && node != IntPtr.Zero && node == _thinkingNode && text == BubblePresentationTiming.ThinkingText;
		bool nativeBusy = !ownReply && !ownThinking && (active || _busyValue?.GetValue(_dialogueManager) is true ||
			VoiceFallbackService.Instance?.IsNativeVoiceActive == true);
		if (nativeBusy)
		{
			if (!_nativeActive || (node != IntPtr.Zero && (node != _nativeNode || text != _nativeText)))
			{
				_nativeActive = true;
				_nativeNode = node;
				_nativeText = text;
				_nativeId++;
				_log.LogInfo($"module=GameBridge; event=native_start; native_id={_nativeId}");
			}
			_nativeClearAt = 0f;
		}
		else if (_nativeActive)
		{
			if (_nativeClearAt == 0f)
			{
				_nativeClearAt = now + NativeEndGuardSeconds;
			}
			else if (now >= _nativeClearAt)
			{
				_nativeActive = false;
				_nativeNode = IntPtr.Zero;
				_nativeText = null;
				_log.LogInfo($"module=GameBridge; event=native_end; native_id={_nativeId}");
			}
		}
		if (_presenting != null && !ownReply)
		{
			if (nativeBusy || !_replyTypingClosed || _speechPending)
			{
				InterruptReply(nativeBusy ? "native_dialogue" : "bubble_closed_before_presentation_finished");
			}
			else
			{
				FinishReply("bubble_closed");
			}
		}
		if (!ownThinking)
		{
			_thinkingNode = IntPtr.Zero;
		}
		if (!ownReply)
		{
			_replyNode = IntPtr.Zero;
		}
		return _nativeActive;
	}

	private void PresentReply(PendingBubble pending, float now)
	{
		string text = pending.Output.DisplayText.Replace('<', '＜').Replace('>', '＞');
		if (!TryShowBubble(text, out IntPtr node))
		{
			if (!pending.RejectionLogged)
			{
				pending.RejectionLogged = true;
				_log.LogInfo($"module=GameBridge; event=bubble_retrying; message_id={pending.Output.MessageId}; reason=ForceSay_rejected_or_bubble_unconfirmed");
			}
			return;
		}
		if (pending.Output.IsProactive)
		{
			_proactiveReply = null;
		}
		else
		{
			_playerReplies.RemoveFirst();
		}
		_presenting = pending;
		_thinkingNode = IntPtr.Zero;
		_replyNode = node;
		_replyText = text;
		_replyShownAt = now;
		_replyTypingClosed = false;
		_replyTypingObserved = 0f;
		_replyTypingFloor = (float)BubblePresentationTiming.PlanTypingDuration(text).TotalSeconds;
		_replyHoldUntil = now + _replyTypingFloor + (float)pending.Timing.HoldDuration.TotalSeconds;
		_speechProgressUntil = now + (float)BubblePresentationTiming.MaximumTotalVisible.TotalSeconds;
		_nextKeepAliveAt = now;
		if (BubbleSpeechSync.HasSpeechText(pending.Output))
		{
			_speechReady = pending.Output;
			_speechPending = true;
		}
		_lastDeliveryStatus = "气泡已显示 " + MessageTag(pending.Output.MessageId);
		string eventName = pending.Interruptions == 0 ? "bubble_display_accepted" : "bubble_resumed";
		_log.LogInfo($"module=GameBridge; event={eventName}; message_id={pending.Output.MessageId}; interruptions={pending.Interruptions}");
	}

	private bool TryShowBubble(string text, out IntPtr node)
	{
		node = IntPtr.Zero;
		bool previous = _callingForceSay;
		_callingForceSay = true;
		try
		{
			if (_forceSay?.Invoke(_dialogueManager, new object[] { text, "", (float)BubblePresentationTiming.KeepAliveNodeDuration.TotalSeconds }) is not true)
			{
				return false;
			}
			return TryReadCurrentBubble(out node, out string? currentText) && currentText == text;
		}
		finally
		{
			_callingForceSay = previous;
		}
	}

	private void UpdateReplyHold(float now)
	{
		if (now < _nextKeepAliveAt)
		{
			return;
		}
		float elapsed = now - _replyShownAt;
		if (!_replyTypingClosed)
		{
			if (elapsed < BubblePresentationTiming.MaximumTypingEstimate.TotalSeconds &&
				_isBubbleTyping?.Invoke(_dialogueManager, Array.Empty<object>()) is true)
			{
				_replyTypingObserved = elapsed;
			}
			else
			{
				_replyTypingClosed = true;
				_replyHoldUntil = Math.Max(_replyHoldUntil,
					_replyShownAt + Math.Max(_replyTypingObserved, _replyTypingFloor) + (float)_presenting!.Timing.HoldDuration.TotalSeconds);
			}
		}
		float displayDeadline = _replyShownAt + (float)BubblePresentationTiming.MaximumTotalVisible.TotalSeconds;
		float holdUntil = Math.Min(_replyHoldUntil, displayDeadline);
		if (_speechPending)
		{
			holdUntil = Math.Max(holdUntil, _speechProgressUntil);
		}
		if (_replyTypingClosed && now >= holdUntil)
		{
			FinishReply("hold_finished");
			return;
		}
		_resetAutoDismiss?.Invoke(_dialogueManager, Array.Empty<object>());
		_nextKeepAliveAt = now + (float)BubblePresentationTiming.KeepAliveInterval.TotalSeconds;
	}

	private void InterruptReply(string reason)
	{
		PendingBubble? pending = _presenting;
		if (pending == null)
		{
			return;
		}
		_presenting = null;
		_speechReady = null;
		_speechPending = false;
		_replyNode = IntPtr.Zero;
		pending.Interruptions++;
		if (pending.Output.IsProactive)
		{
			_proactiveReply = pending;
		}
		else
		{
			_playerReplies.AddFirst(pending);
		}
		_lastDeliveryStatus = "气泡等待恢复 " + MessageTag(pending.Output.MessageId);
		_log.LogInfo($"module=GameBridge; event=bubble_interrupted; message_id={pending.Output.MessageId}; native_id={_nativeId}; reason={reason}");
		ReplyInterrupted?.Invoke(pending.Output.MessageId);
	}

	private void FinishReply(string reason)
	{
		PendingBubble pending = _presenting!;
		_presenting = null;
		_speechReady = null;
		_speechPending = false;
		LogDeliveryEnd(pending, pending.Interruptions == 0 ? "displayed" : "interrupted_then_displayed", reason);
	}

	private void ExpirePendingReplies(DateTimeOffset now)
	{
		while (_playerReplies.First is { Value: var player } && now - player.EnqueuedAt >= PlayerBubbleWait)
		{
			_playerReplies.RemoveFirst();
			_lastDeliveryStatus = "气泡等待超时，回复已保留在聊天面板 " + MessageTag(player.Output.MessageId);
			LogDeliveryEnd(player, "fallback", "player_bubble_timeout");
		}
		if (_proactiveReply is { } proactive && BubbleDeliveryRetryPolicy.HasExpired(proactive.EnqueuedAt, now))
		{
			_proactiveReply = null;
			_lastDeliveryStatus = "主动回复气泡超时 " + MessageTag(proactive.Output.MessageId);
			LogDeliveryEnd(proactive, "dropped", "proactive_bubble_timeout");
		}
	}

	private void LogDeliveryEnd(PendingBubble pending, string outcome, string reason)
	{
		var waitedSeconds = (DateTimeOffset.UtcNow - pending.EnqueuedAt).TotalSeconds;
		_log.LogInfo($"module=GameBridge; event=bubble_delivery_finished; message_id={pending.Output.MessageId}; outcome={outcome}; reason={reason}; interruptions={pending.Interruptions}; elapsed_seconds={waitedSeconds:F1}");
	}

	private bool TryReadCurrentBubble(out IntPtr node, out string? text)
	{
		node = IntPtr.Zero;
		text = null;
		if (!IsDialogueActive())
		{
			return false;
		}
		node = GetCurrentNode(out text);
		return node != IntPtr.Zero && text != null;
	}

	private IntPtr GetCurrentNode(out string? text)
	{
		text = null;
		if (_currentNodeValue?.GetValue(_dialogueManager) is not Il2CppObjectBase node)
		{
			return IntPtr.Zero;
		}
		_currentNodeTextValue ??= RuntimeValueAccessor.Find(node.GetType(), "text");
		text = _currentNodeTextValue?.GetValue(node) as string;
		return node.Pointer;
	}

	private bool IsDialogueActive() => _dialogueActiveValue?.GetValue(_dialogueManager) is true;

	private bool ResolveDialogueManager()
	{
		if (_dialogueManager is UnityEngine.Object manager && manager != null)
		{
			return true;
		}
		if (Time.unscaledTime < _nextResolveAt)
		{
			return false;
		}
		_nextResolveAt = Time.unscaledTime + 2f;
		try
		{
			if (UnityRuntimeObjectLocator.TryFind("DialogueManager, Assembly-CSharp", out var located))
			{
				const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
				Type type = located.ReflectedType;
				_forceSay = type.GetMethod("ForceSay", Flags, null, new[] { typeof(string), typeof(string), typeof(float) }, null);
				_busyValue = RuntimeValueAccessor.Find(type, "IsBusyOrAwaitingResponse") ?? RuntimeValueAccessor.Find(type, "IsBusy");
				_dialogueActiveValue = RuntimeValueAccessor.Find(type, "IsDialogueActive");
				_currentNodeValue = RuntimeValueAccessor.Find(type, "CurrentNode");
				_currentNodeTextValue = null;
				_resetAutoDismiss = type.GetMethod("ResetAutoDismissTimer", Flags, null, Type.EmptyTypes, null);
				_isBubbleTyping = type.GetMethod("IsBubbleTyping", Flags, null, Type.EmptyTypes, null);
				if (_forceSay?.ReturnType == typeof(bool) && _dialogueActiveValue != null && _currentNodeValue != null)
				{
					_dialogueManager = located.Instance;
					_unavailableLogged = false;
					if (!_readyLogged)
					{
						_readyLogged = true;
						_log.LogInfo($"module=GameBridge; state=ready; locator={located.Strategy}; bubble=DialogueManager.ForceSay");
					}
					return true;
				}
			}
			if (!_unavailableLogged)
			{
				_unavailableLogged = true;
				_log.LogWarning("module=GameBridge; state=waiting; reason=DialogueManager_or_members_unavailable");
			}
		}
		catch (Exception error)
		{
			LogDisplayFailure(error);
		}
		return false;
	}

	private void LogDisplayFailure(Exception error)
	{
		InterruptReply("dialogue_access_failed");
		_dialogueManager = null;
		_replyNode = IntPtr.Zero;
		_thinkingNode = IntPtr.Zero;
		_nextResolveAt = Time.unscaledTime + 2f;
		_log.LogWarning($"module=GameBridge; event=bubble_display_failed; code={(error as TargetInvocationException)?.InnerException?.GetType().Name ?? error.GetType().Name}");
	}

	private static string MessageTag(Guid messageId) => messageId.ToString("N").Substring(0, 8);

	public void Dispose()
	{
		lock (_messageGate)
		{
			_disposed = 1;
			_playerReplies.Clear();
			_proactiveReply = null;
			_presenting = null;
			_speechReady = null;
			_thinkingRequested = false;
			_lastDeliveryStatus = "已停止";
		}
	}
}
