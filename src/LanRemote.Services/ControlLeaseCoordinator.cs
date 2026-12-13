using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LanRemote.Services;

public sealed class ControlLeaseCoordinator : IAsyncDisposable
{
	private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(10L);

	private readonly object _gate = new object();

	private readonly Dictionary<string, ControlLease> _activeByTarget = new Dictionary<string, ControlLease>(StringComparer.OrdinalIgnoreCase);

	private readonly CancellationTokenSource _stop = new CancellationTokenSource();

	private readonly Task _expiryTask;

	private long _nextEpoch;

	public event Action<ControlLease>? LeaseGranted;

	public event Action<ControlLease, ControlLease?, ControlLeaseEndReason>? LeaseEnded;

	public ControlLeaseCoordinator()
	{
		_expiryTask = ExpiryLoopAsync(_stop.Token);
	}

	public ControlLease Acquire(string controllerDeviceId, string targetDeviceId)
	{
		ValidateDeviceId(controllerDeviceId, "controllerDeviceId");
		ValidateDeviceId(targetDeviceId, "targetDeviceId");
		ControlLease value;
		ControlLease controlLease;
		lock (_gate)
		{
			_activeByTarget.TryGetValue(targetDeviceId, out value);
			controlLease = new ControlLease(controllerDeviceId, targetDeviceId, ++_nextEpoch);
			_activeByTarget[targetDeviceId] = controlLease;
		}
		if (value != null)
		{
			value.End();
			RaiseLeaseEnded(value, controlLease, ControlLeaseEndReason.TakenOver);
		}
		RaiseLeaseGranted(controlLease);
		return controlLease;
	}

	public bool Renew(string targetDeviceId, Guid sessionId)
	{
		lock (_gate)
		{
			if (!_activeByTarget.TryGetValue(targetDeviceId, out ControlLease value) || value.SessionId != sessionId || value.IsEnded)
			{
				return false;
			}
			value.MarkHeartbeat();
			return true;
		}
	}

	public bool IsCurrent(string targetDeviceId, Guid sessionId)
	{
		lock (_gate)
		{
			ControlLease value;
			return _activeByTarget.TryGetValue(targetDeviceId, out value) && value.SessionId == sessionId && !value.IsEnded;
		}
	}

	public bool Release(string targetDeviceId, Guid sessionId, ControlLeaseEndReason reason = ControlLeaseEndReason.Released)
	{
		ControlLease value;
		lock (_gate)
		{
			if (!_activeByTarget.TryGetValue(targetDeviceId, out value) || value.SessionId != sessionId)
			{
				return false;
			}
			_activeByTarget.Remove(targetDeviceId);
		}
		value.End();
		RaiseLeaseEnded(value, null, reason);
		return true;
	}

	public ValueTask DisposeAsync()
	{
		_stop.Cancel();
		return new ValueTask(DisposeCoreAsync());
	}

	private async Task DisposeCoreAsync()
	{
		try
		{
			await _expiryTask;
		}
		catch (OperationCanceledException)
		{
		}
		ControlLease[] array;
		lock (_gate)
		{
			array = _activeByTarget.Values.ToArray();
			_activeByTarget.Clear();
		}
		ControlLease[] array2 = array;
		foreach (ControlLease controlLease in array2)
		{
			controlLease.End();
			RaiseLeaseEnded(controlLease, null, ControlLeaseEndReason.ServiceStopped);
		}
		_stop.Dispose();
	}

	private async Task ExpiryLoopAsync(CancellationToken token)
	{
		using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromSeconds(1L));
		while (await timer.WaitForNextTickAsync(token))
		{
			List<ControlLease> list = new List<ControlLease>();
			lock (_gate)
			{
				KeyValuePair<string, ControlLease>[] array = _activeByTarget.ToArray();
				for (int i = 0; i < array.Length; i++)
				{
					KeyValuePair<string, ControlLease> keyValuePair = array[i];
					if (keyValuePair.Value.HasHeartbeatExpired(HeartbeatTimeout) && _activeByTarget.TryGetValue(keyValuePair.Key, out ControlLease value) && value == keyValuePair.Value)
					{
						_activeByTarget.Remove(keyValuePair.Key);
						list.Add(keyValuePair.Value);
					}
				}
			}
			foreach (ControlLease item in list)
			{
				item.End();
				RaiseLeaseEnded(item, null, ControlLeaseEndReason.HeartbeatTimeout);
			}
		}
	}

	private void RaiseLeaseGranted(ControlLease lease)
	{
		Action<ControlLease> action = LeaseGranted;
		if (action == null)
		{
			return;
		}
		Delegate[] invocationList = action.GetInvocationList();
		for (int i = 0; i < invocationList.Length; i++)
		{
			Action<ControlLease> action2 = (Action<ControlLease>)invocationList[i];
			try
			{
				action2(lease);
			}
			catch
			{
			}
		}
	}

	private void RaiseLeaseEnded(ControlLease lease, ControlLease? replacement, ControlLeaseEndReason reason)
	{
		Action<ControlLease, ControlLease, ControlLeaseEndReason> action = LeaseEnded;
		if (action == null)
		{
			return;
		}
		Delegate[] invocationList = action.GetInvocationList();
		for (int i = 0; i < invocationList.Length; i++)
		{
			Action<ControlLease, ControlLease, ControlLeaseEndReason> action2 = (Action<ControlLease, ControlLease, ControlLeaseEndReason>)invocationList[i];
			try
			{
				action2(lease, replacement, reason);
			}
			catch
			{
			}
		}
	}

	private static void ValidateDeviceId(string deviceId, string parameterName)
	{
		if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 128 || deviceId.Any(char.IsControl))
		{
			throw new ArgumentException("设备 ID 无效。", parameterName);
		}
	}
}
