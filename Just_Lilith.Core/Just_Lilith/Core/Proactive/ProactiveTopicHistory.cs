using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Just_Lilith.Core.Proactive;

/// <summary>记住当前会话最近两次用过的闲聊方向。</summary>
public sealed class ProactiveTopicHistory
{
	private sealed record State(string SessionId, string[] Shapes);
	private readonly string _path;
	private State? _state;

	public ProactiveTopicHistory(string workspacePath)
	{
		_path = Path.Combine(workspacePath, "proactive-topics.json");
		try
		{
			if (File.Exists(_path)) _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path));
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
		{
		}
	}

	public string Pick(string sessionId, IReadOnlyList<string> shapes)
	{
		if (shapes.Count == 0) return "";
		string[] recent = Read(sessionId);
		string[] available = shapes.Where(shape => !recent.Contains(shape, StringComparer.Ordinal)).ToArray();
		return available.Length > 0 ? available[Random.Shared.Next(available.Length)] : shapes[Random.Shared.Next(shapes.Count)];
	}

	public void Record(string sessionId, string shape)
	{
		if (shape.Length == 0) return;
		_state = new State(sessionId, Read(sessionId).Append(shape).TakeLast(2).ToArray());
		string temporary = _path + ".pending-" + Guid.NewGuid().ToString("N");
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
			File.WriteAllText(temporary, JsonSerializer.Serialize(_state));
			File.Move(temporary, _path, overwrite: true);
		}
		finally
		{
			if (File.Exists(temporary)) File.Delete(temporary);
		}
	}

	private string[] Read(string sessionId) => _state?.SessionId == sessionId ? _state.Shapes ?? Array.Empty<string>() : Array.Empty<string>();
}
