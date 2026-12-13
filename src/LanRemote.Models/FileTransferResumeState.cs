using System;
using System.Collections.Generic;
using System.Linq;

namespace LanRemote.Models;

public sealed class FileTransferResumeState
{
	public int TotalChunks { get; }

	public byte[] ReceivedBitmap { get; }

	public FileTransferResumeState(int totalChunks, byte[] receivedBitmap)
	{
		ArgumentNullException.ThrowIfNull(receivedBitmap, "receivedBitmap");
		long num = ((long)totalChunks + 7L) / 8;
		if (totalChunks < 0 || receivedBitmap.LongLength != num)
		{
			throw new ArgumentException("续传位图长度与分块数不匹配。", "receivedBitmap");
		}
		if (totalChunks > 0 && (totalChunks & 7) != 0)
		{
			int num2 = (1 << (totalChunks & 7)) - 1;
			if ((receivedBitmap[^1] & ~num2) != 0)
			{
				throw new ArgumentException("续传位图包含超出分块数的标记。", "receivedBitmap");
			}
		}
		TotalChunks = totalChunks;
		ReceivedBitmap = receivedBitmap.ToArray();
	}

	public bool HasChunk(int index)
	{
		if ((uint)index >= (uint)TotalChunks)
		{
			return false;
		}
		return (ReceivedBitmap[index >> 3] & (1 << (index & 7))) != 0;
	}

	public IEnumerable<int> MissingChunks()
	{
		for (int index = 0; index < TotalChunks; index++)
		{
			if (!HasChunk(index))
			{
				yield return index;
			}
		}
	}

	public int ReceivedCount()
	{
		int num = 0;
		for (int i = 0; i < TotalChunks; i++)
		{
			if (HasChunk(i))
			{
				num++;
			}
		}
		return num;
	}
}
