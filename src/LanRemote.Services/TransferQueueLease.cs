using System;
using System.Threading;
using System.Threading.Tasks;

namespace LanRemote.Services;

public sealed class TransferQueueLease : IAsyncDisposable, IDisposable
{
	private SemaphoreSlim? _peerSlot;

	private SemaphoreSlim? _globalSlot;

	internal TransferQueueLease(SemaphoreSlim peerSlot, SemaphoreSlim globalSlot)
	{
		_peerSlot = peerSlot;
		_globalSlot = globalSlot;
	}

	public void Dispose()
	{
		Interlocked.Exchange(ref _globalSlot, null)?.Release();
		Interlocked.Exchange(ref _peerSlot, null)?.Release();
	}

	public ValueTask DisposeAsync()
	{
		Dispose();
		return ValueTask.CompletedTask;
	}
}
