using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LanRemote.Services;

public sealed class SessionClipboardStore
{
	private sealed class SessionState
	{
		public Dictionary<string, long> LastSequenceBySource { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

		public ClipboardSnapshot? Current { get; set; }
	}

	public const int MaximumUtf8Bytes = 1048576;

	private readonly object _gate = new object();

	private readonly Dictionary<Guid, SessionState> _sessions = new Dictionary<Guid, SessionState>();

	public bool Publish(Guid sessionId, string sourceDeviceId, long sequence, string text)
	{
		if (sessionId == Guid.Empty || string.IsNullOrWhiteSpace(sourceDeviceId) || sourceDeviceId.Length > 128 || sourceDeviceId.Any(char.IsControl) || sequence < 1 || text == null)
		{
			return false;
		}
		if (Encoding.UTF8.GetByteCount(text) > 1048576)
		{
			throw new ArgumentException("剪贴板文本超过 1 MiB 限制。", "text");
		}
		lock (_gate)
		{
			if (!_sessions.TryGetValue(sessionId, out SessionState value))
			{
				value = new SessionState();
				_sessions.Add(sessionId, value);
			}
			if (value.LastSequenceBySource.TryGetValue(sourceDeviceId, out var value2) && sequence <= value2)
			{
				return false;
			}
			value.LastSequenceBySource[sourceDeviceId] = sequence;
			value.Current = new ClipboardSnapshot(sessionId, sourceDeviceId, sequence, text, DateTime.UtcNow);
			return true;
		}
	}

	public bool TryRead(Guid sessionId, out ClipboardSnapshot? snapshot)
	{
		lock (_gate)
		{
			if (_sessions.TryGetValue(sessionId, out SessionState value) && (object)value.Current != null)
			{
				snapshot = value.Current;
				return true;
			}
		}
		snapshot = null;
		return false;
	}

	public void CloseSession(Guid sessionId)
	{
		lock (_gate)
		{
			_sessions.Remove(sessionId);
		}
	}
}
