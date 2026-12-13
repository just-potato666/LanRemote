using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Models;

namespace LanRemote.Services;

public sealed class FileTransferSource : IAsyncDisposable
{
	private readonly FileStream _stream;

	public FileTransferManifest Manifest { get; }

	private FileTransferSource(FileStream stream, FileTransferManifest manifest)
	{
		_stream = stream;
		Manifest = manifest;
	}

	public static Task<FileTransferSource> CreateAsync(string sourcePath, string relativePath, string sourceDeviceId, string targetDeviceId, CancellationToken cancellationToken = default(CancellationToken), int chunkSize = FileTransferManifest.FixedChunkSize)
	{
		if (chunkSize != FileTransferManifest.FixedChunkSize && chunkSize != FileTransferManifest.ReverseChunkSize)
		{
			throw new ArgumentOutOfRangeException(nameof(chunkSize), "不支持的文件分块大小。");
		}
		return CreateCoreAsync(sourcePath, relativePath, sourceDeviceId, targetDeviceId, chunkSize, cancellationToken);
	}

	private static async Task<FileTransferSource> CreateCoreAsync(string sourcePath, string relativePath, string sourceDeviceId, string targetDeviceId, int chunkSize, CancellationToken cancellationToken)
	{
		string fullPath = Path.GetFullPath(sourcePath);
		FileInfo before = new FileInfo(fullPath);
		if (!before.Exists)
		{
			throw new FileNotFoundException("找不到待发送文件。", fullPath);
		}
		long length = before.Length;
		DateTime lastWriteUtc = before.LastWriteTimeUtc;
		FileStream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.Asynchronous | FileOptions.RandomAccess);
		try
		{
			byte[] inArray = await SHA256.HashDataAsync(stream, cancellationToken);
			before.Refresh();
			if (before.Length != length || before.LastWriteTimeUtc != lastWriteUtc)
			{
				throw new IOException("文件在计算摘要期间发生了变化，请重新发起传输。");
			}
			FileTransferManifest fileTransferManifest = new FileTransferManifest
			{
				TransferId = Guid.NewGuid(),
				SourceDeviceId = sourceDeviceId,
				TargetDeviceId = targetDeviceId,
				RelativePath = relativePath,
				Length = length,
				ChunkSize = chunkSize,
				Sha256Hex = Convert.ToHexString(inArray),
				LastWriteTimeUtc = lastWriteUtc
			};
			fileTransferManifest.Validate();
			return new FileTransferSource(stream, fileTransferManifest);
		}
		catch
		{
			await stream.DisposeAsync();
			throw;
		}
	}

	public static async Task<FileTransferSource> ResumeAsync(string sourcePath, FileTransferManifest manifest, CancellationToken cancellationToken = default(CancellationToken))
	{
		manifest.Validate();
		string fullPath = Path.GetFullPath(sourcePath);
		FileInfo fileInfo = new FileInfo(fullPath);
		if (!fileInfo.Exists || fileInfo.Length != manifest.Length || fileInfo.LastWriteTimeUtc != manifest.LastWriteTimeUtc)
		{
			throw new IOException("续传源文件已更改或无法访问。");
		}
		FileStream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.Asynchronous | FileOptions.RandomAccess);
		try
		{
			if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(stream, cancellationToken), Convert.FromHexString(manifest.Sha256Hex)))
			{
				throw new IOException("续传源文件内容已变化，必须作为新文件重新发送。");
			}
			return new FileTransferSource(stream, manifest);
		}
		catch
		{
			await stream.DisposeAsync();
			throw;
		}
	}

	public async Task<FileTransferChunk> ReadChunkAsync(long chunkIndex, CancellationToken cancellationToken = default(CancellationToken))
	{
		byte[] payload = new byte[Manifest.ExpectedChunkLength(chunkIndex)];
		long offset = checked(chunkIndex * Manifest.ChunkSize);
		int num;
		for (int bytesRead = 0; bytesRead < payload.Length; bytesRead += num)
		{
			num = await RandomAccess.ReadAsync(_stream.SafeFileHandle, payload.AsMemory(bytesRead), offset + bytesRead, cancellationToken);
			if (num == 0)
			{
				throw new EndOfStreamException("源文件在读取期间提前结束。");
			}
		}
		return new FileTransferChunk(chunkIndex, payload, SHA256.HashData(payload));
	}

	public ValueTask DisposeAsync()
	{
		return _stream.DisposeAsync();
	}
}
