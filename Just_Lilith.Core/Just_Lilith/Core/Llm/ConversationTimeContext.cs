using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Just_Lilith.Core.Llm;

/// <summary>一次模型请求使用的本地时钟与会话时间。</summary>
public sealed record ConversationTimeContext(DateTimeOffset Now, DateTimeOffset? LastChat, DateTimeOffset? LastProactive, DateTimeOffset? LastTurn)
{
	private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");

	public static ConversationTimeContext From(ConversationSnapshot conversation, DateTimeOffset now)
	{
		ArgumentNullException.ThrowIfNull(conversation);
		DateTimeOffset? lastChat = LastTime(conversation.Turns.Where(turn => !turn.IsAmbient)
			.Select(turn => turn.AssistantOccurredAtUtc >= turn.UserOccurredAtUtc ? turn.AssistantOccurredAtUtc : turn.UserOccurredAtUtc));
		DateTimeOffset? lastProactive = LastTime(conversation.Turns.Where(turn => turn.IsAmbient).Select(turn => turn.AssistantOccurredAtUtc));
		DateTimeOffset? lastTurn = lastChat == null || lastProactive > lastChat ? lastProactive : lastChat;
		return new ConversationTimeContext(now, lastChat, lastProactive, lastTurn);
	}

	private static DateTimeOffset? LastTime(IEnumerable<DateTimeOffset> times) =>
		times.Where(time => time != default).Select(time => (DateTimeOffset?)time).Max();

	public string LocalNow => Now.ToLocalTime().ToString("yyyy-MM-dd HH:mm ddd zzz", Chinese);
	public string SinceLastChat => LastChat is { } chat ? FormatElapsed(Now - chat) : "尚无聊天记录";
	public string SinceLastProactive => LastProactive is { } proactive ? FormatElapsed(Now - proactive) : "尚无主动发言记录";
	public bool HasLongGap => LastTurn is { } last && Now - last >= TimeSpan.FromHours(6);

	public string BuildReminder(bool proactive, bool includeClock = true)
	{
		string text = includeClock ? $"本地现在 {LocalNow}" : "";
		if (proactive && includeClock)
		{
			text += $"。距上次聊天：{SinceLastChat}；距上次主动开口：{SinceLastProactive}";
		}
		DateTimeOffset? gapAnchor = HasLongGap ? LastTurn : LastChat;
		if (gapAnchor is { } last && Now - last >= TimeSpan.FromHours(6))
		{
			if (text.Length > 0) text += "。";
			TimeSpan gap = Now - last;
			string subject = HasLongGap ? "最后一轮对话" : "上次与用户聊天";
			text += gap >= TimeSpan.FromDays(3) ?
				$"距{subject}已过 {FormatElapsed(gap)}。历史事件只作回忆，别说成刚发生；用户没提起就别续接旧话题。" :
				$"距{subject}已过 {FormatElapsed(gap)}。结合现在的情况开口，别默认旧话题仍在进行。";
		}
		if (proactive && HasLongGap) text += "可以先自然地问问近况。";
		if (text.Length > 0) text = text.TrimEnd('。') + "。时间标签指历史发言。";
		return text;
	}

	public static string FormatHistoryTime(DateTimeOffset when, DateTimeOffset now)
	{
		if (when == default) return "";
		var local = when.ToLocalTime();
		int days = (now.ToLocalTime().Date - local.Date).Days;
		string hour = local.ToString("HH:mm", CultureInfo.InvariantCulture);
		return days switch
		{
			0 => $"今天 {hour}",
			1 => $"昨天 {hour}",
			> 1 and < 7 => $"{days} 天前 {hour}",
			_ => local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
		};
	}

	public static string FormatElapsed(TimeSpan elapsed) => elapsed.TotalMinutes switch
	{
		< 1 => "刚刚",
		< 60 => $"{(int)elapsed.TotalMinutes} 分钟",
		< 1440 => $"{(int)elapsed.TotalHours} 小时",
		_ => $"{(int)elapsed.TotalDays} 天"
	};
}
