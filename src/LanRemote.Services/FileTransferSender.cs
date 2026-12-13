using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Models;

namespace LanRemote.Services;

public static class FileTransferSender
{
	public static Task<FileTransferSource> OpenSourceAsync(string sourcePath, string relativePath, string sourceDeviceId, string targetDeviceId, CancellationToken cancellationToken = default(CancellationToken))
	{
		return FileTransferSource.CreateAsync(sourcePath, relativePath, sourceDeviceId, targetDeviceId, cancellationToken);
	}

	public static async Task<FileTransferManifest> CreateManifestAsync(string sourcePath, string relativePath, string sourceDeviceId, string targetDeviceId, CancellationToken cancellationToken = default(CancellationToken))
	{
		string fullPath = Path.GetFullPath(sourcePath);
		FileInfo before = new FileInfo(fullPath);
		if (!before.Exists)
		{
			throw new FileNotFoundException("找不到待发送文件。", fullPath);
		}
		long length = before.Length;
		DateTime lastWriteUtc = before.LastWriteTimeUtc;
		byte[] digest;
		await using (FileStream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.Asynchronous | FileOptions.SequentialScan))
		{
			digest = await SHA256.HashDataAsync(stream, cancellationToken);
		}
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
			ChunkSize = 1048576,
			Sha256Hex = Convert.ToHexString(digest),
			LastWriteTimeUtc = lastWriteUtc
		};
		fileTransferManifest.Validate();
		return fileTransferManifest;
	}

	public static async Task<FileTransferChunk> ReadChunkAsync(string sourcePath, FileTransferManifest manifest, long chunkIndex, CancellationToken cancellationToken = default(CancellationToken))
	{
		manifest.Validate();
		string fullPath = Path.GetFullPath(sourcePath);
		FileInfo fileInfo = new FileInfo(fullPath);
		if (!fileInfo.Exists || fileInfo.Length != manifest.Length || fileInfo.LastWriteTimeUtc != manifest.LastWriteTimeUtc)
		{
			throw new IOException("源文件已更改或无法访问，请重新计算传输清单。");
		}
		byte[] payload = new byte[manifest.ExpectedChunkLength(chunkIndex)];
		long position = checked(chunkIndex * manifest.ChunkSize);
		FileTransferChunk result;
		await using (FileStream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.Asynchronous | FileOptions.RandomAccess))
		{
			stream.Position = position;
			await stream.ReadExactlyAsync(payload, cancellationToken);
			result = new FileTransferChunk(chunkIndex, payload, SHA256.HashData(payload));
		}
		return result;
	}
}
