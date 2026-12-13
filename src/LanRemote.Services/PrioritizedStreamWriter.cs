using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LanRemote.Services;

/// <summary>
/// 优先级流写入门控器：确保高优先级帧（如实时音频）优先于视频帧与文件分块写入 TLS 流，避免队头排队延迟。
/// 优先级数值越小越高：0=音频，1=控制/剪贴板，2=画面帧，3=文件分块。
/// </summary>
internal sealed class PrioritizedStreamWriter : IDisposable
{
	private readonly object _gate = new object();

	private readonly Queue<TaskCompletionSource<bool>>[] _queues;

	private bool _busy;

	private bool _disposed;

	public PrioritizedStreamWriter(int priorityLevels = 4)
	{
		_queues = new Queue<TaskCompletionSource<bool>>[priorityLevels];
		for (int i = 0; i < priorityLevels; i++)
		{
			_queues[i] = new Queue<TaskCompletionSource<bool>>();
		}
	}

	public async Task RunAsync(int priority, Func<CancellationToken, Task> action, CancellationToken cancellationToken)
	{
		await WaitAsync(priority, cancellationToken).ConfigureAwait(false);
		try
		{
			await action(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			Release();
		}
	}

	public Task WaitAsync(int priority, CancellationToken cancellationToken)
	{
		int level = Math.Clamp(priority, 0, _queues.Length - 1);
		cancellationToken.ThrowIfCancellationRequested();
		TaskCompletionSource<bool> waiter;
		lock (_gate)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			if (!_busy)
			{
				_busy = true;
				return Task.CompletedTask;
			}
			waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			_queues[level].Enqueue(waiter);
		}
		if (!cancellationToken.CanBeCanceled)
		{
			return waiter.Task;
		}
		return WaitWithCancellationAsync(waiter, cancellationToken);
	}

	private async Task WaitWithCancellationAsync(TaskCompletionSource<bool> waiter, CancellationToken cancellationToken)
	{
		using CancellationTokenRegistration registration = cancellationToken.Register(() =>
		{
			waiter.TrySetCanceled(cancellationToken);
		});
		await waiter.Task.ConfigureAwait(false);
	}

	public void Release()
	{
		while (true)
		{
			TaskCompletionSource<bool>? next = null;
			lock (_gate)
			{
				if (_disposed)
				{
					_busy = false;
					return;
				}
				for (int i = 0; i < _queues.Length; i++)
				{
					Queue<TaskCompletionSource<bool>> queue = _queues[i];
					while (queue.Count > 0)
					{
						TaskCompletionSource<bool> candidate = queue.Dequeue();
						if (!candidate.Task.IsCompleted)
						{
							next = candidate;
							break;
						}
					}
					if (next != null)
					{
						break;
					}
				}
				if (next == null)
				{
					_busy = false;
					return;
				}
			}
			if (next.TrySetResult(true))
			{
				return;
			}
		}
	}

	public void Dispose()
	{
		lock (_gate)
		{
			if (_disposed)
			{
				return;
			}
			_disposed = true;
			foreach (Queue<TaskCompletionSource<bool>> queue in _queues)
			{
				while (queue.Count > 0)
				{
					queue.Dequeue().TrySetException(new ObjectDisposedException(nameof(PrioritizedStreamWriter)));
				}
			}
		}
	}
}
