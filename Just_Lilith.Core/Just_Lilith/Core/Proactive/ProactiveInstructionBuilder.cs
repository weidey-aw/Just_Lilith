using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Just_Lilith.Core.Llm;

namespace Just_Lilith.Core.Proactive;

public static class ProactiveInstructionBuilder
{
	private static readonly Regex Placeholder = new(@"\{[a-z_]+\}", RegexOptions.CultureInvariant);

	public static string Build(ProactivePrompts prompts, AmbientCue cue, ActiveConversationSnapshot session,
		ConversationTimeContext time, string shape, out int recentCount, bool nativeImage = false)
	{
		string[] recent = session.Conversation.Turns.Where(turn => turn.IsAmbient)
			.Select(turn => Compact(turn.Assistant)).Where(text => text.Length != 0).TakeLast(5).ToArray();
		recentCount = recent.Length;
		string recentClause = recent.Length == 0 ? "" : Replace(prompts.AvoidRepeatClause,
			new Dictionary<string, string> { ["{recent}"] = string.Join("；", recent) });
		var values = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["{now}"] = time.LocalNow,
			["{since_last_chat}"] = time.SinceLastChat,
			["{since_last_proactive}"] = time.SinceLastProactive,
			["{duration}"] = time.LastChat.HasValue ? time.SinceLastChat : "一段时间",
			["{idle}"] = cue.IdleSeconds is { } seconds ? ConversationTimeContext.FormatElapsed(TimeSpan.FromSeconds(seconds)) : "未知",
			["{captured_at}"] = cue.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
			["{shape}"] = shape,
			["{recent_clause}"] = recentClause,
			["{memory}"] = cue.SceneMemory ?? "",
			["{description}"] = cue.ScreenDescription ?? ""
		};
		if (!string.IsNullOrWhiteSpace(cue.Instruction))
		{
			return Replace(cue.Instruction, values);
		}
		if (cue.Source == AmbientCueSource.Screen)
		{
			string template = nativeImage ? prompts.ScreenNativeInstruction : prompts.ScreenCueInstruction;
			string instruction = Replace(template, values);
			if (!template.Contains("{captured_at}", StringComparison.Ordinal))
			{
				instruction = $"画面拍摄于 {values["{captured_at}"]}。\n" + instruction;
			}
			if (recentClause.Length != 0 && !template.Contains("{recent_clause}", StringComparison.Ordinal))
			{
				instruction += "\n" + recentClause;
			}
			return instruction;
		}
		return Replace(prompts.IdleInstruction, values);
	}

	private static string Replace(string template, Dictionary<string, string> values) =>
		Placeholder.Replace(template, match => values.TryGetValue(match.Value, out string? value) ? value : match.Value);

	private static string Compact(string text)
	{
		string line = text.Replace('\r', ' ').Replace('\n', ' ').Trim().TrimEnd('。', '！', '？', '…', '，', '、', '.', ',', '!', '?');
		return line.Length <= 40 ? line : line[..40] + "…";
	}
}
