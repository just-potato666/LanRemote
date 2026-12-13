using System;
using System.Diagnostics;
using System.Threading;

namespace LanRemote.Services;

public sealed class ControlLease
{
	private readonly CancellationTokenSource _revocation = new CancellationTokenSource();

	private long _lastHeartbeatTimestamp = Stopwatch.GetTimestamp();

	private int _ended;

	public Guid SessionId { get; }

	public string ControllerDeviceId { get; }

	public string TargetDeviceId { get; }

	public long Epoch { get; }

	public DateTime CreatedAtUtc { get; }

	public CancellationToken Revoked => _revocation.Token;

	public bool IsEnded => Volatile.Read(in _ended) != 0;

	internal ControlLease(string controllerDeviceId, string targetDeviceId, long epoch)
	{
		SessionId = Guid.NewGuid();
		ControllerDeviceId = controllerDeviceId;
		TargetDeviceId = targetDeviceId;
		Epoch = epoch;
		CreatedAtUtc = DateTime.UtcNow;
	}

	internal void MarkHeartbeat()
	{
		Interlocked.Exchange(ref _lastHeartbeatTimestamp, Stopwatch.GetTimestamp());
	}

	internal bool HasHeartbeatExpired(TimeSpan timeout)
	{
		return Stopwatch.GetElapsedTime(Interlocked.Read(in _lastHeartbeatTimestamp)) > timeout;
	}

	internal void End()
	{
		if (Interlocked.Exchange(ref _ended, 1) != 0)
		{
			return;
		}
		try
		{
			_revocation.Cancel();
		}
		catch (AggregateException)
		{
		}
	}
}
