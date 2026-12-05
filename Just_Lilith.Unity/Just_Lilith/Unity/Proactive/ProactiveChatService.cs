using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using Just_Lilith.Core.Llm;
using Just_Lilith.Core.Proactive;
using Just_Lilith.Unity.Game;
using Just_Lilith.Unity.Speech;
using Just_Lilith.Unity.Ui;
using UnityEngine;

namespace Just_Lilith.Unity.Proactive;

/// <summary>
/// 主线程调度主动对话与窥屏。视觉请求在后台执行，结果由主线程按尝试编号处理。
/// </summary>
internal sealed class ProactiveChatService : IDisposable
{
	private const string Module = "module=Proactive";

	private readonly LlmConfigurationController _controller;

	private readonly LlmConfigurationView _view;

	private readonly LlmGameBridge _bridge;

	private readonly MainThreadSpeechController? _speech;

	private readonly ProactiveContextProbe _probe;

	private readonly ProactiveGenerator _generator;

	private readonly ManualLogSource _log;

	private readonly string _settingsPath;

	/// <summary>提示词文件路径（local.just_lilith.prompts.json），和主动对话配置放同一目录。</summary>
	private readonly string _promptsPath;

	private ProactivePrompts _prompts = new ProactivePrompts();

	private DateTime _promptsStamp = DateTime.MinValue;

	private readonly System.Random _random = new System.Random();

	private ProactiveSettings _settings;

	private StagedCueQueue _staged;

	private DateTime _settingsStamp = DateTime.MinValue;

	private double _nextTickAt;
	private double _nextTestTickAt;
	private long _userMessageVersion;

	private double _lastUserMessageAt;

	/// <summary>上一次真正发起主动发言的时刻：额度自愈除了看用户静默，也看这条，避免刚说完就立刻再放额度。</summary>
	private double _lastProactiveAt;

	private double _interest;

	private int _count;

	private bool _generating;

	private bool _testDelivered;

	private bool _disposed;

	private enum PeekChannel { Scheduled, Activity, Manual }

	private sealed record PeekAttempt(long Id, PeekChannel Channel, ActivityCategory Activity,
		bool Test, bool UsesQuota, bool NativeImage, DateTimeOffset CapturedAt, double Deadline, LlmProfileSettings Profile,
		CancellationTokenSource Cancellation, Task<(string? Description, string? Error)> Task);

	private PeekAttempt? _peek;
	private long _nextPeekId;
	private LlmProfileSettings? _failedProfile;
	private string? _visionConfigurationError;
	private int _peekFailureCount;
	private DateTimeOffset _retryVisionAt;
	private DateTimeOffset _lastScheduledPeek;
	private DateTimeOffset _nextManualPeek;
	private DateTime _peekDay;
	private int _scheduledPeeksToday;
	private int _activityPeeksToday;
	private DateTimeOffset? _preferWaitStarted;
	private string _peekAvailability = "等待下一次自动检查";
	private string _lastPeekResult = "暂无窥屏记录";
	private bool _privacyNoticeLogged;

	private IReadOnlyList<SceneMemoryEntry> _sceneMemory = Array.Empty<SceneMemoryEntry>();
	private string _sceneMemoryPath = "";

	private static readonly TimeSpan ActivityConfirmWindow = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan ActivityPeekCooldown = TimeSpan.FromMinutes(30);
	private readonly Dictionary<ActivityCategory, DateTimeOffset> _lastActivityPeeks = new();
	private ActivityCategory _lastActivity;
	private DateTimeOffset _activitySinceUtc;
	private double _activityPeekDueAt;

	public ProactiveChatService(LlmConfigurationController controller, LlmConfigurationView view, LlmGameBridge bridge, MainThreadSpeechController? speech, string settingsPath, ManualLogSource log)
	{
		_controller = controller ?? throw new ArgumentNullException("controller");
		_view = view;
		_bridge = bridge;
		_speech = speech;
		_log = log;
		_settingsPath = settingsPath;
		try
		{
			_sceneMemoryPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath)) ?? ".", "local.just_lilith.scene-memory.json");
			_sceneMemory = SceneMemoryStore.Load(_sceneMemoryPath);
		}
		catch (Exception)
		{
			_sceneMemoryPath = settingsPath + ".scene-memory.json";
			_sceneMemory = Array.Empty<SceneMemoryEntry>();
		}
		_promptsPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath)) ?? ".", ProactivePrompts.FileName);
		_probe = new ProactiveContextProbe(log);
		_generator = new ProactiveGenerator(_random);
		_settings = ProactiveSettingsStore.LoadOrCreate(settingsPath, out string? diagnostic);
		_prompts = ProactivePromptsStore.LoadOrCreate(_promptsPath, out string? promptsDiagnostic);
		_controller.SetProactivePrompts(_prompts);
		_promptsStamp = ReadPromptsStamp();
		_staged = new StagedCueQueue(_settings.StageLimit);
		_settingsStamp = ReadStamp();
		_lastUserMessageAt = Time.unscaledTimeAsDouble;
		_nextTickAt = Time.unscaledTimeAsDouble;
		if (diagnostic != null)
		{
			Log("module=Proactive; state=settings_fallback; reason=" + diagnostic + "; path_preserved=true");
		}
		if (promptsDiagnostic != null)
		{
			Log("module=Proactive; state=prompts_diagnostic; reason=" + promptsDiagnostic + "; path_preserved=true");
		}
		Log("module=Proactive; state=prompts; path=" + _promptsPath + "; shapes=" + ((_prompts.TopicShapes == null) ? 0 : _prompts.TopicShapes.Count));
		Log("module=Proactive; state=ready; enabled=" + Bool(_settings.Enabled) + "; target_s=" + _settings.TargetIntervalSeconds + "; period_s=" + _settings.CheckPeriodSeconds + "; cap=" + _settings.MaxPerUserMessage + "; increment=" + InterestModel.DescribeIncrement(InterestModel.SolveIncrement(_settings.TargetIntervalSeconds, _settings.MaxPerUserMessage, _settings.CheckPeriodSeconds)) + "; peek=" + Bool(_settings.Sources.Screen && GetPeekProfile(_settings) != null) + "; scene_memory=" + _sceneMemory.Count);
		if (_settings.Enabled && _settings.Sources.Screen)
		{
			LogPrivacyNotice();
		}
	}

	/// <summary>2.7：首次开启窥屏时把隐私说明说清楚（目前以日志形式给出一次，不弹窗）。</summary>
	private void LogPrivacyNotice()
	{
		if (_privacyNoticeLogged)
		{
			return;
		}
		_privacyNoticeLogged = true;
		Log("module=Proactive; state=privacy_notice; screen_capture=on; detail=抽中窥屏时会截取一次桌面画面并只发送给当前所选的对话模型或旁白模型；截图不落盘、不进日志、不进记忆；旁白转述模式可保留文字描述");
	}

	/// <summary>每帧由 view 调用，内部按 checkPeriodSeconds 节流。</summary>
	public void Update()
	{
		if (_disposed)
		{
			return;
		}
		try
		{
			double now = Time.unscaledTimeAsDouble;
			ReloadSettingsIfChanged();
			ReloadPromptsIfChanged();
			UpdatePeek(now);
			ProactiveSettings settings = _settings;
			if (!settings.Enabled)
			{
				return;
			}
			if (settings.TestMode.Enabled && !_testDelivered && !_generating && _peek == null)
			{
				double due = _lastUserMessageAt + Math.Max(5, settings.TestMode.ForceAfterSeconds);
				if (now >= due && now >= _nextTestTickAt)
				{
					_nextTestTickAt = now + settings.CheckPeriodSeconds;
					_nextTickAt = _nextTestTickAt;
					Tick(now, forced: true);
					return;
				}
			}
			if (now < _nextTickAt)
			{
				return;
			}
			_nextTickAt = now + Math.Max(10, settings.CheckPeriodSeconds);
			Tick(now, forced: false);
		}
		catch (Exception error)
		{
			Log("module=Proactive; event=skipped; reason=update_failed; code=" + error.GetType().Name);
		}
	}

	/// <summary>用户发了一条消息：兴趣、次数、测试钩子、暂存全部清零。</summary>
	public void NotifyUserMessage()
	{
		if (_disposed)
		{
			return;
		}
		_userMessageVersion++;
		_interest = 0.0;
		_count = 0;
		_testDelivered = false;
		_lastUserMessageAt = Time.unscaledTimeAsDouble;
		_nextTickAt = _lastUserMessageAt;
		_nextTestTickAt = _lastUserMessageAt;
		_staged.Clear();
		_preferWaitStarted = null;
		CancelPeek("user_message");
		LogEvent("reset", "-", reason: "user_message");
	}

	private void Tick(double now, bool forced)
	{
		if (_peek != null)
		{
			return;
		}
		ProactiveSettings settings = _settings;
		DateTimeOffset utc = DateTimeOffset.UtcNow;
		RollPeekDay(utc);
		_staged.Prune(utc, cue => LogEvent("expired", cue.SourceTag, reason: "stage_timeout"));
		RelaxCapAfterLongSilence(settings, now);
		ProactiveContextProbe.ProbeResult probe = _probe.Probe();
		UpdateActivity(probe.Activity, utc, now);
		string gate = EvaluateGate(probe);
		LlmProfileSettings? vision = GetPeekProfile(settings);
		string denial = PeekDenial(settings, vision, PeekChannel.Scheduled, utc);
		_peekAvailability = denial.Length != 0 ? DescribePeekDenial(denial) :
			(gate.Length == 0 ? "自动窥屏可用" : "等待：" + DescribePeekDenial(gate));
		if (gate.Length != 0)
		{
			LogEvent("waiting", "-", reason: gate);
			return;
		}
		if (_controller.NativeScreenProfile != null)
		{
			// 暂存的旁白只适用于发起时的转述模式。
			_staged.Clear();
		}
		else if (_staged.TryTake(utc, out AmbientCue? staged) && staged != null)
		{
			Deliver(staged, settings, test: false, staged: true, usesQuota: false);
			return;
		}

		AmbientCueSource? source = ChooseSource(settings, denial, utc);
		int bonus = ProactiveContextProbe.ComputeStateBonus(settings.UserState, probe.IdleMilliseconds, probe.IsGaming, probe.IsBrowsing);
		if (source.HasValue && (forced || TryDecide(settings, bonus)))
		{
			_testDelivered |= forced;
			if (source == AmbientCueSource.Screen)
			{
				BeginPeek(PeekChannel.Scheduled, vision!, probe.Activity, utc, forced, usesQuota: !forced);
			}
			else if (BuildIdleCue(settings, probe, utc) is { } idle)
			{
				Deliver(idle, settings, forced, staged: false, usesQuota: !forced);
			}
			return;
		}
		if (!forced)
		{
			TryActivityPeek(settings, vision, probe.Activity, utc, now);
		}
	}

	private AmbientCueSource? ChooseSource(ProactiveSettings settings, string denial, DateTimeOffset now)
	{
		if (settings.EffectiveSourcePolicy == ProactiveSourcePolicy.Auto)
		{
			return _generator.PickAutomaticSource(settings, denial.Length == 0);
		}
		if (denial.Length == 0)
		{
			_preferWaitStarted = null;
			return AmbientCueSource.Screen;
		}
		if (settings.EffectiveSourcePolicy == ProactiveSourcePolicy.PreferScreen && settings.FallbackToIdle)
		{
			_preferWaitStarted ??= now;
			if (now - _preferWaitStarted.Value >= TimeSpan.FromSeconds(settings.ScreenWaitMaxSeconds) &&
				ProactiveGenerator.IsUsable(settings, AmbientCueSource.IdleChat))
			{
				return AmbientCueSource.IdleChat;
			}
		}
		return null;
	}

	/// <summary>
	/// 额度自愈：<c>maxPerUserMessage</c> 只按「用户发过消息」清零的话，用户一直不说话
	/// 就会永久停在 cap_reached。静默超过 2 个期望间隔后把额度放出来。
	/// </summary>
	private void RelaxCapAfterLongSilence(ProactiveSettings settings, double now)
	{
		if (settings.MaxPerUserMessage <= 0 || _count < settings.MaxPerUserMessage)
		{
			return;
		}
		double idle = now - _lastUserMessageAt;
		double relaxAfter = Math.Max(60.0, (double)settings.TargetIntervalSeconds * 2.0);
		if (idle < relaxAfter)
		{
			return;
		}
		// 也要隔开两条主动发言：否则额度一会就自愈，变成每拍都能开口。
		if (now - _lastProactiveAt < relaxAfter)
		{
			return;
		}
		_count = 0;
		LogEvent("cap_relaxed", "-", interest: _interest, count: 0, cap: settings.MaxPerUserMessage, reason: "idle_s=" + (int)idle + "; relax_after_s=" + (int)relaxAfter);
	}

	private void UpdateActivity(ActivityCategory activity, DateTimeOffset utc, double now)
	{
		if (activity != _lastActivity)
		{
			_lastActivity = activity;
			_activitySinceUtc = utc;
			_activityPeekDueAt = 0;
		}
		if (activity != ActivityCategory.None && _activityPeekDueAt == 0 && utc - _activitySinceUtc >= ActivityConfirmWindow)
		{
			_activityPeekDueAt = now + 20;
		}
	}

	private void TryActivityPeek(ProactiveSettings settings, LlmProfileSettings? vision, ActivityCategory activity, DateTimeOffset utc, double now)
	{
		if (activity == ActivityCategory.None || _activityPeekDueAt <= 0 || now < _activityPeekDueAt ||
			(_lastActivityPeeks.TryGetValue(activity, out var last) && utc - last < ActivityPeekCooldown) ||
			PeekDenial(settings, vision, PeekChannel.Activity, utc).Length != 0)
		{
			return;
		}
		BeginPeek(PeekChannel.Activity, vision!, activity, utc, test: false, usesQuota: false);
	}

	// 命中只预留当前机会。暂存成功或模型回复发布后再消耗兴趣和次数。
	private bool TryDecide(ProactiveSettings settings, int bonus)
	{
		if (_count >= settings.MaxPerUserMessage)
		{
			return false;
		}
		double lower = InterestModel.SolveIncrement(settings.TargetIntervalSeconds, settings.MaxPerUserMessage, settings.CheckPeriodSeconds);
		_interest = InterestModel.ClampInterest(_interest + InterestModel.NextIncrement(_random, lower));
		double chance = InterestModel.RollChance(_interest, bonus, settings.MaxPerUserMessage, _count, settings.DecayProbability);
		bool hit = _interest > InterestModel.RollThreshold && chance > 0 && _random.NextDouble() < chance;
		LogEvent("roll", "-", interest: _interest, count: _count, cap: settings.MaxPerUserMessage, chance: chance, reason: hit ? "hit" : "waiting");
		return hit;
	}

	private void CommitDecision()
	{
		_interest = 0;
		_count++;
		_preferWaitStarted = null;
	}

	private AmbientCue? BuildIdleCue(ProactiveSettings settings, ProactiveContextProbe.ProbeResult probe, DateTimeOffset nowUtc)
	{
		if (!ProactiveGenerator.IsUsable(settings, AmbientCueSource.IdleChat))
		{
			return null;
		}
		return ProactiveGenerator.CreateCue(settings, AmbientCueSource.IdleChat, nowUtc, IdleSeconds(probe));
	}

	private LlmProfileSettings? GetPeekProfile(ProactiveSettings settings)
	{
		LlmProfileSettings? native = _controller.NativeScreenProfile;
		return native == null ? _controller.GetVisionProfile(settings.VisionProfileId) :
			native.IsConfigured ? native : null;
	}

	private string PeekDenial(ProactiveSettings settings, LlmProfileSettings? profile, PeekChannel channel, DateTimeOffset now)
	{
		if (!settings.Sources.Screen) return "source_off";
		if (profile == null) return _controller.NativeScreenProfile == null ? "vision_unconfigured" : "native_unconfigured";
		if (_peek != null) return "peeking";
		if (channel == PeekChannel.Manual)
		{
			return now < _nextManualPeek ? WithSeconds("manual_interval", _nextManualPeek - now) : "";
		}
		if (profile == _failedProfile)
		{
			if (_visionConfigurationError != null) return "vision_configuration";
			if (now < _retryVisionAt)
			{
				return WithSeconds(_peekFailureCount >= 3 ? "vision_degraded" : "failure_backoff", _retryVisionAt - now);
			}
		}
		if (channel == PeekChannel.Scheduled)
		{
			if (settings.PeekMaxPerDay > 0 && _scheduledPeeksToday >= settings.PeekMaxPerDay) return "daily_cap";
			var remaining = TimeSpan.FromSeconds(settings.PeekMinIntervalSeconds) - (now - _lastScheduledPeek);
			return remaining > TimeSpan.Zero ? WithSeconds("min_interval", remaining) : "";
		}
		return settings.PeekActivityMaxPerDay > 0 && _activityPeeksToday >= settings.PeekActivityMaxPerDay ? "activity_daily_cap" : "";
	}

	private static string WithSeconds(string reason, TimeSpan remaining) => $"{reason}|{Math.Ceiling(remaining.TotalSeconds)}";

	private static string DescribePeekDenial(string reason)
	{
		int separator = reason.IndexOf('|');
		string code = separator < 0 ? reason : reason[..separator];
		string detail = separator < 0 ? "" : $"（约 {reason[(separator + 1)..]} 秒）";
		string label = code switch
		{
			"source_off" => "窥屏开关已关闭",
			"native_unconfigured" => "请先保存当前聊天 API 配置的地址、密钥和模型",
			"vision_unconfigured" => "请在模型/API 中保存视觉模型、地址与密钥，再选择该配置",
			"vision_configuration" => "视觉配置无法使用，请检查地址、模型、协议和密钥，也可手动重试",
			"daily_cap" => "自动窥屏已达当天上限（本地零点重置）",
			"activity_daily_cap" => "活动窥屏已达当天上限（本地零点重置）",
			"min_interval" => "等待自动窥屏最小间隔",
			"manual_interval" => "两次手动试窥屏至少间隔 10 秒",
			"vision_degraded" => "视觉模型连续失败，已暂停自动窥屏",
			"failure_backoff" => "视觉请求失败，等待重试",
			"peeking" => "正在等待视觉转述",
			"timeout" or "watchdog_timeout" => "视觉请求超时",
			"capture_timeout" => "截图耗时过长",
			"capture_black_frame" => "未取得可用的桌面画面",
			"network_error" => "连接视觉服务失败",
			"image_input_rejected" => "模型或接口拒绝了图像请求，请确认当前配置支持图片输入",
			"generate_failed" or "publish_failed" => "识图回复生成或投递失败",
			"busy" => "当前对话模型正在忙碌",
			"vision_changed" => "识图配置已变化",
			"peek_empty" or "empty_reply" => "视觉模型未返回画面描述",
			"chat_focused" => "聊天输入框有焦点",
			"generating" or "conversation_active" or "speech_active" => "当前对话正在进行",
			"story" or "character_state" => "角色当前忙碌",
			"chat_unavailable" => "请先完成聊天所用的 API 配置，或等配置操作结束",
			_ => reason
		};
		return label + detail;
	}

	private void RollPeekDay(DateTimeOffset now)
	{
		DateTime localDay = now.LocalDateTime.Date;
		if (_peekDay != localDay)
		{
			_peekDay = localDay;
			_scheduledPeeksToday = 0;
			_activityPeeksToday = 0;
		}
	}

	private void BeginPeek(PeekChannel channel, LlmProfileSettings profile, ActivityCategory activity, DateTimeOffset utc, bool test, bool usesQuota)
	{
		long id = ++_nextPeekId;
		bool native = profile == _controller.NativeScreenProfile;
		int timeout = _settings.VisionTimeoutSeconds;
		_lastPeekResult = $"{utc.ToLocalTime():HH:mm:ss} · {profile.DisplayName} / {profile.ModelId} · 正在窥屏";
		ShowThinkingSafe();
		try
		{
			ScreenCapture.CaptureResult capture = ScreenCapture.TryCapture();
			if (!capture.Ok || capture.ElapsedMs > 3000)
			{
				EndThinkingSafe();
				PeekFailed(id, channel, profile, utc, capture.Ok ? "capture_timeout" : "capture_" + capture.Reason);
				return;
			}
			var cancellation = new CancellationTokenSource();
			Task<(string? Description, string? Error)> task;
			if (native)
			{
				var completion = new TaskCompletionSource<(string?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
				var cue = ProactiveGenerator.CreateCue(_settings, AmbientCueSource.Screen, utc, IdleSeconds(_probe.Probe())) with
				{
					SceneMemory = BuildSceneReference(_settings, _sceneMemory)
				};
				try
				{
					_controller.SendNativeScreenReply(cue, profile, capture.Jpeg!, timeout,
						error => completion.TrySetResult((null, error)), cancellation.Token);
				}
				catch
				{
					cancellation.Dispose();
					throw;
				}
				task = completion.Task;
			}
			else
			{
				task = _controller.TranscribeScreenAsync(capture.Jpeg!, profile, timeout, cancellation.Token);
			}
			_peek = new PeekAttempt(id, channel, activity, test, usesQuota, native, utc,
				Time.unscaledTimeAsDouble + timeout + 5, profile, cancellation, task);
			LogEvent("peek", "screen", extra: $"; attempt_id={id}; channel={channel}; native_image={Bool(native)}; capture_ms={capture.ElapsedMs}; timeout_s={timeout}");
		}
		catch (Exception error)
		{
			EndThinkingSafe();
			PeekFailed(id, channel, profile, utc, "capture_" + error.GetType().Name);
		}
	}

	private void UpdatePeek(double now)
	{
		if (_peek is not { } attempt)
		{
			return;
		}
		if (attempt.NativeImage != (_controller.NativeScreenProfile != null))
		{
			CancelPeek("vision_changed");
			return;
		}
		if (!attempt.Task.IsCompleted)
		{
			if (now >= attempt.Deadline)
			{
				CancelPeek("watchdog_timeout");
				PeekFailed(attempt.Id, attempt.Channel, attempt.Profile, attempt.CapturedAt, "watchdog_timeout");
			}
			return;
		}
		if (attempt.Profile != GetPeekProfile(_settings))
		{
			CancelPeek("vision_changed");
			return;
		}
		_peek = null;
		attempt.Cancellation.Dispose();
		EndThinkingSafe();
		(string? description, string? error) = attempt.Task.GetAwaiter().GetResult();
		if (error != null || (!attempt.NativeImage && description == null))
		{
			PeekFailed(attempt.Id, attempt.Channel, attempt.Profile, attempt.CapturedAt, error ?? "peek_empty");
			return;
		}
		DateTimeOffset utc = DateTimeOffset.UtcNow;
		RollPeekDay(utc);
		_peekFailureCount = 0;
		_failedProfile = null;
		_visionConfigurationError = null;
		_retryVisionAt = default;
		if (attempt.Channel == PeekChannel.Activity)
		{
			_activityPeeksToday++;
			_lastActivityPeeks[attempt.Activity] = utc;
			_activityPeekDueAt = -1;
		}
		else if (attempt.Channel == PeekChannel.Scheduled)
		{
			_scheduledPeeksToday++;
			_lastScheduledPeek = utc;
			_preferWaitStarted = null;
		}
		string scheduledDenial = PeekDenial(_settings, attempt.Profile, PeekChannel.Scheduled, utc);
		_peekAvailability = scheduledDenial.Length == 0 ? "自动窥屏可用" : DescribePeekDenial(scheduledDenial);
		ReportPeek(attempt.Id, attempt.Channel, attempt.Profile, attempt.CapturedAt, attempt.NativeImage ? "原生识图回复已生成" : "视觉转述成功", "ok");
		if (attempt.NativeImage)
		{
			_lastProactiveAt = now;
			if (attempt.UsesQuota) CommitDecision();
			return;
		}
		ProactiveSettings settings = _settings;
		AmbientCue cue = ProactiveGenerator.CreateCue(settings, AmbientCueSource.Screen, attempt.CapturedAt, null, description!);
		_sceneMemory = SceneMemoryStore.Append(_sceneMemoryPath, _sceneMemory, description!, attempt.CapturedAt, settings.SceneMemoryLimit, settings.SceneMemoryDays);
		if (cue.IsExpired(utc))
		{
			LogEvent("skipped", "screen", reason: "peek_cue_expired", extra: $"; attempt_id={attempt.Id}");
			return;
		}
		string gate = EvaluateGate(_probe.Probe());
		if (gate.Length != 0)
		{
			_staged.TryEnqueue(cue, out _);
			if (attempt.UsesQuota) CommitDecision();
			LogEvent("staged", cue.SourceTag, reason: gate, extra: $"; attempt_id={attempt.Id}");
			return;
		}
		Deliver(cue, settings, attempt.Test, staged: false, attempt.UsesQuota);
	}

	private void PeekFailed(long id, PeekChannel channel, LlmProfileSettings profile, DateTimeOffset started, string reason)
	{
		if (reason is "cancelled" or "busy" or "vision_changed")
		{
			ReportPeek(id, channel, profile, started, "已取消", reason);
			return;
		}
		if (profile != _failedProfile)
		{
			_failedProfile = profile;
			_visionConfigurationError = null;
			_peekFailureCount = 0;
		}
		if (reason is "vision_configuration" or "key_required" or "invalid_key" or "invalid_url" or "model_required" or "api_format" or "redirect_blocked")
		{
			_visionConfigurationError = reason;
		}
		else
		{
			_peekFailureCount = Math.Min(_peekFailureCount + 1, 4);
			_retryVisionAt = DateTimeOffset.UtcNow.AddSeconds(_peekFailureCount switch { 1 => 30, 2 => 60, _ => 300 });
		}
		_peekAvailability = _visionConfigurationError != null ? DescribePeekDenial("vision_configuration") :
			DescribePeekDenial(PeekDenial(_settings, profile, PeekChannel.Scheduled, DateTimeOffset.UtcNow));
		ReportPeek(id, channel, profile, started, "失败 · " + DescribePeekDenial(reason), reason);
	}

	private void ReportPeek(long id, PeekChannel channel, LlmProfileSettings profile, DateTimeOffset started, string label, string reason)
	{
		double elapsed = Math.Max(0, (DateTimeOffset.UtcNow - started).TotalSeconds);
		_lastPeekResult = $"{started.ToLocalTime():HH:mm:ss} · {profile.DisplayName} / {profile.ModelId} · {label}（{elapsed:F1} 秒）";
		LogEvent("peek_finished", "screen", reason: reason, extra: $"; attempt_id={id}; channel={channel}; elapsed_s={elapsed:F1}; text_logged=false");
	}

	private void CancelPeek(string reason)
	{
		if (_peek is not { } attempt)
		{
			return;
		}
		_peek = null;
		attempt.Cancellation.Cancel();
		EndThinkingSafe();
		ReportPeek(attempt.Id, attempt.Channel, attempt.Profile, attempt.CapturedAt, "已取消", reason);
		_ = attempt.Task.ContinueWith(completed =>
		{
			attempt.Cancellation.Dispose();
			LogEvent("stale_callback", "screen", reason: reason, extra: $"; attempt_id={attempt.Id}");
		}, TaskScheduler.Default);
	}

	internal string PeekStatus => !_settings.Enabled ? "主动对话未开启" :
		!_settings.Sources.Screen ? "窥屏开关已关闭" :
		(_peek is { } attempt ? (attempt.NativeImage ? "正在等待对话模型识图回复" : "正在等待视觉转述") : _peekAvailability) + "\n上次：" + _lastPeekResult;

	internal string RequestTestPeek()
	{
		if (_disposed) return "主动对话服务未就绪";
		ReloadSettingsIfChanged();
		ProactiveSettings settings = _settings;
		if (!settings.Enabled) return "请先打开主动对话";
		DateTimeOffset utc = DateTimeOffset.UtcNow;
		LlmProfileSettings? vision = GetPeekProfile(settings);
		string denial = PeekDenial(settings, vision, PeekChannel.Manual, utc);
		if (denial.Length != 0) return DescribePeekDenial(denial);
		var probe = _probe.Probe();
		string gate = EvaluateGate(probe);
		if (gate.Length != 0) return DescribePeekDenial(gate);
		_nextManualPeek = utc.AddSeconds(10);
		BeginPeek(PeekChannel.Manual, vision!, probe.Activity, utc, test: true, usesQuota: false);
		return _peek == null ? _lastPeekResult : "";
	}

	private void ShowThinkingSafe() => _bridge.ShowThinking();

	private void EndThinkingSafe() => _bridge.EndThinking();

	private void Deliver(AmbientCue cue, ProactiveSettings settings, bool test, bool staged, bool usesQuota)
	{
		if (_generating || _disposed || !_controller.CanStartProactive)
		{
			LogEvent("skipped", cue.SourceTag, reason: "chat_unavailable");
			return;
		}
		string tag = test ? cue.SourceTag + "(test)" : cue.SourceTag;
		long userMessageVersion = _userMessageVersion;
		_generating = true;
		LogEvent("delivered", tag, interest: _interest, count: _count, cap: settings.MaxPerUserMessage,
			reason: staged ? "staged" : test ? "test_mode" : "scheduled");
		try
		{
			ShowThinkingSafe();
			var currentProbe = _probe.Probe();
			var earlierScenes = cue.Source == AmbientCueSource.Screen ?
				_sceneMemory.Where(entry => entry.AtUtc < cue.CreatedAt).ToArray() : _sceneMemory;
			string? sceneMemory = BuildSceneReference(settings, earlierScenes);
			_controller.SendProactive(cue with { IdleSeconds = IdleSeconds(currentProbe), SceneMemory = sceneMemory }, ok =>
			{
				_generating = false;
				EndThinkingSafe();
				if (ok)
				{
					_lastProactiveAt = Time.unscaledTimeAsDouble;
					if (usesQuota && userMessageVersion == _userMessageVersion) CommitDecision();
				}
				else
				{
					LogEvent("skipped", tag, reason: "generate_failed");
				}
			}, tag);
		}
		catch (Exception error)
		{
			_generating = false;
			EndThinkingSafe();
			LogEvent("skipped", tag, reason: "send_failed; code=" + error.GetType().Name);
		}
	}

	private static string? BuildSceneReference(ProactiveSettings settings, IReadOnlyList<SceneMemoryEntry> scenes) =>
		SceneMemoryStore.BuildReference(scenes, Math.Min(settings.SceneMemoryLimit, settings.SceneMemoryInjectCount),
			settings.SceneMemoryDays, DateTimeOffset.Now);

	private string EvaluateGate(ProactiveContextProbe.ProbeResult probe)
	{
		if (_view != null && _view.IsChatInputFocused)
		{
			return "chat_focused";
		}
		if (_controller.IsGenerating || _generating || _peek != null)
		{
			return "generating";
		}
		if (_speech != null && _speech.SpeechActive)
		{
			return "speech_active";
		}
		if (_bridge != null && _bridge.IsConversationActive)
		{
			return "conversation_active";
		}
		if (!_controller.CanStartProactive)
		{
			return "chat_unavailable";
		}
		if (probe.StoryPerforming)
		{
			return "story";
		}
		if (probe.CharacterBlocked)
		{
			return "character_state";
		}
		return "";
	}

	private int? IdleSeconds(ProactiveContextProbe.ProbeResult probe)
	{
		if (!probe.IdleMilliseconds.HasValue)
		{
			return null;
		}
		return (int)(probe.IdleMilliseconds.GetValueOrDefault() / 1000);
	}

	private void ReloadSettingsIfChanged()
	{
		DateTime stamp = ReadStamp();
		if (stamp == _settingsStamp)
		{
			return;
		}
		_settingsStamp = stamp;
		ProactiveSettings previous = _settings;
		ProactiveSettings reloaded = ProactiveSettingsStore.LoadOrCreate(_settingsPath, out string? diagnostic);
		_settings = reloaded;
		_nextTickAt = Time.unscaledTimeAsDouble;
		_nextTestTickAt = _nextTickAt;
		_preferWaitStarted = null;
		if (!reloaded.Enabled || !reloaded.Sources.Screen || reloaded.VisionProfileId != previous.VisionProfileId)
		{
			CancelPeek("settings_changed");
			_staged.Clear();
		}
		if (reloaded.StageLimit != previous.StageLimit)
		{
			_staged = new StagedCueQueue(reloaded.StageLimit);
		}
		if (!reloaded.Enabled)
		{
			_staged.Clear();
			_testDelivered = false;
		}
		else if (!previous.Enabled)
		{
			_lastUserMessageAt = Time.unscaledTimeAsDouble;
			_nextTickAt = _lastUserMessageAt;
			_testDelivered = false;
		}
		// 新加"很久没说话"的由头时把隐私说明补一次；窥屏刚被打开时也说一次。
		if (reloaded.Enabled && reloaded.Sources.Screen && !previous.Sources.Screen)
		{
			LogPrivacyNotice();
		}
		if (previous.Sources.Screen && !reloaded.Sources.Screen)
		{
			Log("module=Proactive; state=screen_capture_off; detail=已停止截屏；已存在的场景记忆保留，可用 sceneMemoryLimit=0 清空");
		}
		Log("module=Proactive; state=settings_reloaded; enabled=" + Bool(reloaded.Enabled) + "; target_s=" + reloaded.TargetIntervalSeconds + "; period_s=" + reloaded.CheckPeriodSeconds + "; cap=" + reloaded.MaxPerUserMessage + "; test_mode=" + Bool(reloaded.TestMode.Enabled) + "; peek=" + Bool(reloaded.Sources.Screen && GetPeekProfile(reloaded) != null) + ((diagnostic != null) ? ("; reason=" + diagnostic) : ""));
	}

	private DateTime ReadStamp()
	{
		try
		{
			return File.Exists(_settingsPath) ? File.GetLastWriteTimeUtc(_settingsPath) : DateTime.MinValue;
		}
		catch (Exception)
		{
			return DateTime.MinValue;
		}
	}

	private DateTime ReadPromptsStamp()
	{
		try
		{
			return File.Exists(_promptsPath) ? File.GetLastWriteTimeUtc(_promptsPath) : DateTime.MinValue;
		}
		catch (Exception)
		{
			return DateTime.MinValue;
		}
	}

	/// <summary>提示词文件改动即热载入（和 settings 一样按 mtime 判断），不用重启游戏。</summary>
	private void ReloadPromptsIfChanged()
	{
		DateTime stamp = ReadPromptsStamp();
		if (stamp == _promptsStamp)
		{
			return;
		}
		_promptsStamp = stamp;
		_prompts = ProactivePromptsStore.LoadOrCreate(_promptsPath, out string? diagnostic);
		_controller.SetProactivePrompts(_prompts);
		Log("module=Proactive; event=prompts_reloaded; path=" + _promptsPath + "; shapes=" + ((_prompts.TopicShapes == null) ? 0 : _prompts.TopicShapes.Count) + ((diagnostic != null) ? ("; reason=" + diagnostic) : ""));
	}

	private void LogEvent(string node, string source, double? interest = null, double? chance = null, int? count = null, int? cap = null, string? reason = null, string? extra = null)
	{
		string text = "module=Proactive; event=" + node + "; source=" + (string.IsNullOrEmpty(source) ? "-" : source);
		if (interest.HasValue)
		{
			text += "; interest=" + interest.GetValueOrDefault().ToString("0.0", CultureInfo.InvariantCulture);
		}
		if (chance.HasValue)
		{
			text += "; chance=" + chance.GetValueOrDefault().ToString("0.000", CultureInfo.InvariantCulture);
		}
		if (count.HasValue)
		{
			text += "; count=" + count.GetValueOrDefault();
		}
		if (cap.HasValue)
		{
			text += "; cap=" + cap.GetValueOrDefault();
		}
		if (reason != null)
		{
			text += "; reason=" + reason;
		}
		if (extra != null)
		{
			text += extra;
		}
		Log(text);
	}

	private void Log(string message)
	{
		ManualLogSource log = _log;
		if (log != null)
		{
			log.LogInfo(message);
		}
	}

	private static string Bool(bool value)
	{
		return value ? "1" : "0";
	}

	public void Dispose()
	{
		if (!_disposed)
		{
			_disposed = true;
			CancelPeek("disposed");
			_staged.Clear();
		}
	}
}
