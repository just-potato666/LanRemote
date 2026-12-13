using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Models;

namespace LanRemote.Services;

public static class FileTransferWireCodec
{
	private const int HeaderLength = 52;

	private const int ResumeHeaderLength = 13;

	private static ReadOnlySpan<byte> Magic => "LRFT"u8;

	private static ReadOnlySpan<byte> ResumeMagic => "LRRS"u8;

	public static async Task WriteResumeStateAsync(Stream output, FileTransferResumeState state, CancellationToken cancellationToken = default(CancellationToken))
	{
		ArgumentNullException.ThrowIfNull(output, "output");
		ArgumentNullException.ThrowIfNull(state, "state");
		FileTransferResumeState validatedState = new FileTransferResumeState(state.TotalChunks, state.ReceivedBitmap);
		byte[] array = new byte[13];
		ResumeMagic.CopyTo(array);
		array[4] = 1;
		BinaryPrimitives.WriteInt32LittleEndian(array.AsSpan(5, 4), validatedState.TotalChunks);
		BinaryPrimitives.WriteInt32LittleEndian(array.AsSpan(9, 4), validatedState.ReceivedBitmap.Length);
		await output.WriteAsync(array, cancellationToken);
		await output.WriteAsync(validatedState.ReceivedBitmap, cancellationToken);
	}

	public static async Task<FileTransferResumeState> ReadResumeStateAsync(Stream input, FileTransferManifest manifest, CancellationToken cancellationToken = default(CancellationToken))
	{
		ArgumentNullException.ThrowIfNull(input, "input");
		manifest.Validate();
		byte[] header = new byte[13];
		await input.ReadExactlyAsync(header, cancellationToken);
		int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(5, 4));
		int num = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(9, 4));
		int expectedCount = checked((int)manifest.ChunkCount);
		int num2 = (expectedCount + 7) / 8;
		if (!((ReadOnlySpan<byte>)header.AsSpan(0, 4)).SequenceEqual(ResumeMagic) || header[4] != 1 || count != expectedCount || num != num2)
		{
			throw new InvalidDataException("续传位图与当前传输清单不匹配。");
		}
		byte[] bitmap = new byte[num];
		await input.ReadExactlyAsync(bitmap, cancellationToken);
		if (expectedCount > 0 && (expectedCount & 7) != 0)
		{
			int num3 = (1 << (expectedCount & 7)) - 1;
			if ((bitmap[^1] & ~num3) != 0)
			{
				throw new InvalidDataException("续传位图包含超出清单的分块。");
			}
		}
		return new FileTransferResumeState(count, bitmap);
	}

	public static async Task WriteChunkAsync(Stream output, FileTransferChunk chunk, CancellationToken cancellationToken = default(CancellationToken))
	{
		ArgumentNullException.ThrowIfNull(output, "output");
		ArgumentNullException.ThrowIfNull(chunk, "chunk");
		if (chunk.Payload == null || chunk.Sha256 == null)
		{
			throw new InvalidDataException("文件分块缺少数据或摘要。");
		}
		bool flag = chunk.Index < 0;
		if (!flag)
		{
			int num = chunk.Payload.Length;
			bool flag2 = ((num < 1 || num > 1048576) ? true : false);
			flag = flag2;
		}
		if (flag || chunk.Sha256.Length != 32)
		{
			throw new InvalidDataException("文件分块格式无效。");
		}
		if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(chunk.Payload), chunk.Sha256))
		{
			throw new InvalidDataException("文件分块摘要与数据不匹配。");
		}
		byte[] array = new byte[52];
		Magic.CopyTo(array);
		array[4] = 1;
		array[5] = 1;
		BinaryPrimitives.WriteInt64LittleEndian(array.AsSpan(8, 8), chunk.Index);
		BinaryPrimitives.WriteInt32LittleEndian(array.AsSpan(16, 4), chunk.Payload.Length);
		chunk.Sha256.CopyTo(array.AsSpan(20, 32));
		await output.WriteAsync(array, cancellationToken);
		await output.WriteAsync(chunk.Payload, cancellationToken);
	}

	public static async Task<FileTransferChunk> ReadChunkAsync(Stream input, FileTransferManifest manifest, CancellationToken cancellationToken = default(CancellationToken))
	{
		ArgumentNullException.ThrowIfNull(input, "input");
		manifest.Validate();
		byte[] header = new byte[52];
		await input.ReadExactlyAsync(header, cancellationToken);
		if (!((ReadOnlySpan<byte>)header.AsSpan(0, 4)).SequenceEqual(Magic) || header[4] != 1 || header[5] != 1 || header[6] != 0 || header[7] != 0)
		{
			throw new InvalidDataException("无法识别的文件传输数据帧。");
		}
		long index = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8, 8));
		int num = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16, 4));
		if (index < 0 || index >= manifest.ChunkCount || num != manifest.ExpectedChunkLength(index))
		{
			throw new InvalidDataException("文件分块长度或序号超出清单范围。");
		}
		byte[] payload = new byte[num];
		await input.ReadExactlyAsync(payload, cancellationToken);
		Span<byte> span = header.AsSpan(20, 32);
		if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(payload), span))
		{
			throw new InvalidDataException("文件分块 SHA-256 校验失败。");
		}
		return new FileTransferChunk(index, payload, span.ToArray());
	}
}
