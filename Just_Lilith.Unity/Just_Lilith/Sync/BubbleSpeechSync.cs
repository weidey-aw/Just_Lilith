using System;
using System.Linq;
using Just_Lilith.Core.Llm;

namespace Just_Lilith.Sync;

public static class BubbleSpeechSync
{
	public const double MinimumDisplayDelaySeconds = 1.25;

	public const double MaximumDisplayDelaySeconds = 4.0;

	public const double ClosingTailSeconds = 3.0;

	public const double SpeechWaitFallbackSeconds = 12.0;

	private static int Length(string text)
	{
		return text?.Count((char c) => !char.IsWhiteSpace(c)) ?? 0;
	}

	private static bool HasSpeech(OrdinaryChatOutput o)
	{
		if (o.SpeechEnabled && o.SpeechDiagnostic == null)
		{
			return Length(o.TtsText) > 0;
		}
		return false;
	}

	public static bool HasSpeechText(OrdinaryChatOutput o)
	{
		return HasSpeech(o);
	}

	public static BubblePresentationSchedule Plan(OrdinaryChatOutput o)
	{
		BubblePresentationSchedule result = BubblePresentationTiming.Plan(o.DisplayText, o.TtsText, o.SpeechLanguage, o.SpeechEnabled);
		if (!HasSpeech(o))
		{
			return result;
		}
		double value = Math.Clamp(1.25 + (double)Length(o.TtsText) / 60.0, 1.25, 4.0);
		double num = Math.Max(result.HoldDuration.TotalSeconds + 3.0, Math.Max((double)Length(o.DisplayText) / 6.5, (double)Length(o.TtsText) / 4.5) + 3.0);
		return new BubblePresentationSchedule(VisibleDuration: TimeSpan.FromSeconds(BubblePresentationTiming.PlanTypingDuration(o.DisplayText).TotalSeconds + num), Delay: TimeSpan.FromSeconds(value), HoldDuration: TimeSpan.FromSeconds(num));
	}

	public static bool IsReady(DateTimeOffset enqueuedAt, DateTimeOffset now, OrdinaryChatOutput o)
	{
		return now - enqueuedAt >= Plan(o).Delay;
	}
}
