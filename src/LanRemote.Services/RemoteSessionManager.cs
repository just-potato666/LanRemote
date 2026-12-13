using System;
using System.Threading.Tasks;

namespace LanRemote.Services;

public sealed class RemoteSessionManager : IAsyncDisposable
{
	public ControlLeaseCoordinator Leases { get; } = new ControlLeaseCoordinator();

	public SessionClipboardStore Clipboards { get; } = new SessionClipboardStore();

	public RemoteSessionManager()
	{
		Leases.LeaseEnded += OnLeaseEnded;
	}

	public ControlLease RequestControl(string controllerDeviceId, string targetDeviceId)
	{
		return Leases.Acquire(controllerDeviceId, targetDeviceId);
	}

	public bool PublishClipboard(ControlLease lease, string sourceDeviceId, long sequence, string text)
	{
		if (lease == null || string.IsNullOrWhiteSpace(sourceDeviceId) || (!sourceDeviceId.Equals(lease.ControllerDeviceId, StringComparison.OrdinalIgnoreCase) && !sourceDeviceId.Equals(lease.TargetDeviceId, StringComparison.OrdinalIgnoreCase)))
		{
			return false;
		}
		if (!Leases.IsCurrent(lease.TargetDeviceId, lease.SessionId))
		{
			return false;
		}
		return Clipboards.Publish(lease.SessionId, sourceDeviceId, sequence, text);
	}

	public bool TryReadClipboard(ControlLease lease, out ClipboardSnapshot? snapshot)
	{
		if (Leases.IsCurrent(lease.TargetDeviceId, lease.SessionId))
		{
			return Clipboards.TryRead(lease.SessionId, out snapshot);
		}
		snapshot = null;
		return false;
	}

	public ValueTask DisposeAsync()
	{
		return Leases.DisposeAsync();
	}

	private void OnLeaseEnded(ControlLease lease, ControlLease? replacement, ControlLeaseEndReason reason)
	{
		Clipboards.CloseSession(lease.SessionId);
	}
}
