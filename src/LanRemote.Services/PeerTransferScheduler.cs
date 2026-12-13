using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LanRemote.Services;

public sealed class PeerTransferScheduler : IDisposable
{
	private readonly ConcurrentDictionary<string, SemaphoreSlim> _peerSlots = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

	private readonly SemaphoreSlim _globalSlots;

	public PeerTransferScheduler(int maximumConcurrentPeers = 3)
	{
		if ((maximumConcurrentPeers < 1 || maximumConcurrentPeers > 16) ? true : false)
		{
			throw new ArgumentOutOfRangeException("maximumConcurrentPeers");
		}
		_globalSlots = new SemaphoreSlim(maximumConcurrentPeers, maximumConcurrentPeers);
	}

	public async ValueTask<TransferQueueLease> AcquireAsync(string peerDeviceId, CancellationToken cancellationToken = default(CancellationToken))
	{
		if (string.IsNullOrWhiteSpace(peerDeviceId) || peerDeviceId.Length > 128 || peerDeviceId.Any(char.IsControl))
		{
			throw new ArgumentException("目标设备 ID 无效。", "peerDeviceId");
		}
		SemaphoreSlim peerSlot = _peerSlots.GetOrAdd(peerDeviceId, (string _) => new SemaphoreSlim(1, 1));
		await peerSlot.WaitAsync(cancellationToken);
		try
		{
			await _globalSlots.WaitAsync(cancellationToken);
			return new TransferQueueLease(peerSlot, _globalSlots);
		}
		catch
		{
			peerSlot.Release();
			throw;
		}
	}

	public void Dispose()
	{
		foreach (SemaphoreSlim value in _peerSlots.Values)
		{
			value.Dispose();
		}
		_globalSlots.Dispose();
	}
}
