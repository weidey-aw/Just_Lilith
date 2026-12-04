using System;
using Just_Lilith.Core.Proactive;

namespace Just_Lilith.Unity.Proactive;

internal sealed class ProactiveGenerator
{
	private readonly Random _random;

	public ProactiveGenerator(Random random)
	{
		_random = random ?? throw new ArgumentNullException(nameof(random));
	}

	public AmbientCueSource? PickAutomaticSource(ProactiveSettings settings, bool screenReady)
	{
		bool idleEnabled = IsUsable(settings, AmbientCueSource.IdleChat);
		if (screenReady && IsUsable(settings, AmbientCueSource.Screen) &&
			(!idleEnabled || _random.Next(1000) < settings.Weights.Screen))
		{
			return AmbientCueSource.Screen;
		}
		return idleEnabled ? AmbientCueSource.IdleChat : null;
	}

	public static bool IsUsable(ProactiveSettings settings, AmbientCueSource source) =>
		source is AmbientCueSource.IdleChat or AmbientCueSource.Screen &&
		settings.Sources.IsEnabled(source) && settings.Weights.Of(source) > 0;

	public static AmbientCue CreateCue(ProactiveSettings settings, AmbientCueSource source, DateTimeOffset createdAt,
		int? idleSeconds, string? screenDescription = null)
	{
		int priority = settings.Weights.Of(source);
		return new AmbientCue(source, priority, "", createdAt, createdAt.AddSeconds(settings.StageExpireSeconds), priority)
		{
			IdleSeconds = idleSeconds,
			ScreenDescription = screenDescription
		};
	}
}
