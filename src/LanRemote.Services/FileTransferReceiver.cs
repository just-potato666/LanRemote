using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Models;
using Microsoft.Win32.SafeHandles;

namespace LanRemote.Services;

public sealed class FileTransferReceiver : IAsyncDisposable
{
	private sealed record CompletedTransferReceipt(FileTransferManifest Manifest, string DestinationPath, DateTime CompletedAtUtc);

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true
	};

	private const int CheckpointChunkCount = 8;

	private const long CheckpointByteCount = 8388608L;

	private readonly FileTransferManifest _manifest;

	private readonly string _receiveRoot;

	private readonly string _partialPath;

	private readonly string _bitmapPath;

	private readonly string _hashesPath;

	private readonly string _manifestPath;

	private readonly string _completionReceiptPath;

	private readonly SemaphoreSlim _chunkGate = new SemaphoreSlim(1, 1);

	private readonly object _stateGate = new object();

	private readonly byte[] _receivedBitmap;

	private FileStream? _partial;

	private FileStream? _bitmapFile;

	private FileStream? _hashesFile;

	private int _receivedCount;

	private int _dirtyChunks;

	private long _dirtyBytes;

	private bool _completed;

	private bool _disposed;

	public FileTransferManifest Manifest => _manifest;

	internal string ReceiveRoot => _receiveRoot;

	public long ReceivedBytes { get; private set; }

	public long TotalBytes => _manifest.Length;

	private FileTransferReceiver(FileTransferManifest manifest, string receiveRoot, string partialPath, string bitmapPath, string hashesPath, string manifestPath, string completionReceiptPath, FileStream partial, FileStream bitmapFile, FileStream hashesFile, byte[] receivedBitmap)
	{
		_manifest = manifest;
		_receiveRoot = receiveRoot;
		_partialPath = partialPath;
		_bitmapPath = bitmapPath;
		_hashesPath = hashesPath;
		_manifestPath = manifestPath;
		_completionReceiptPath = completionReceiptPath;
		_partial = partial;
		_bitmapFile = bitmapFile;
		_hashesFile = hashesFile;
		_receivedBitmap = receivedBitmap;
	}

	public static async Task<FileTransferReceiver> OpenAsync(string receiveRoot, FileTransferManifest manifest, CancellationToken cancellationToken = default(CancellationToken))
	{
		manifest.Validate();
		string root = Path.GetFullPath(receiveRoot);
		Directory.CreateDirectory(root);
		string text = Path.Combine(root, ".lanremote-partials");
		if (Directory.Exists(text))
		{
			if ((File.GetAttributes(text) & FileAttributes.ReparsePoint) != 0)
			{
				throw new IOException("接收目录中的续传目录不能是重解析点。");
			}
		}
		else
		{
			Directory.CreateDirectory(text);
			try
			{
				File.SetAttributes(text, File.GetAttributes(text) | FileAttributes.Hidden);
			}
			catch (UnauthorizedAccessException)
			{
			}
		}
		string text2 = manifest.TransferId.ToString("N");
		string partialPath = Path.Combine(text, text2 + ".partial");
		string bitmapPath = Path.Combine(text, text2 + ".bitmap");
		string hashesPath = Path.Combine(text, text2 + ".hashes");
		string manifestPath = Path.Combine(text, text2 + ".json");
		string completionReceiptPath = Path.Combine(text, text2 + ".complete.json");
		if (File.Exists(manifestPath))
		{
			RejectReparseFile(manifestPath);
			FileTransferManifest saved;
			await using (FileStream manifestStream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous))
			{
				saved = await JsonSerializer.DeserializeAsync<FileTransferManifest>((Stream)manifestStream, JsonOptions, cancellationToken);
			}
			if ((object)saved == null || saved != manifest)
			{
				throw new InvalidDataException("续传清单与当前文件不一致；请用新的传输 ID 重新发送。");
			}
		}
		else
		{
			if (File.Exists(partialPath) || File.Exists(bitmapPath) || File.Exists(hashesPath))
			{
				throw new InvalidDataException("发现没有清单保护的残留续传文件，拒绝复用。");
			}
			await SaveManifestAsync(manifestPath, manifest, cancellationToken);
		}
		FileStream partial = null;
		FileStream bitmapFile = null;
		FileStream hashesFile = null;
		try
		{
			RejectReparseFileIfExists(partialPath);
			RejectReparseFileIfExists(bitmapPath);
			RejectReparseFileIfExists(hashesPath);
			partial = new FileStream(partialPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1048576, FileOptions.Asynchronous | FileOptions.RandomAccess);
			bitmapFile = new FileStream(bitmapPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
			hashesFile = new FileStream(hashesPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
			partial.SetLength(manifest.Length);
			long num = ((long)checked((int)manifest.ChunkCount) + 7L) / 8;
			checked
			{
				long length = manifest.ChunkCount * 32;
				bitmapFile.SetLength(num);
				hashesFile.SetLength(length);
				byte[] bitmap = new byte[(int)num];
				if (bitmap.Length != 0)
				{
					await ReadAtExactlyAsync(bitmapFile.SafeFileHandle, bitmap, 0L, cancellationToken);
				}
				FileTransferReceiver receiver = new FileTransferReceiver(manifest, root, partialPath, bitmapPath, hashesPath, manifestPath, completionReceiptPath, partial, bitmapFile, hashesFile, bitmap);
				partial = null;
				bitmapFile = null;
				hashesFile = null;
				await receiver.RevalidateResumeBitmapAsync(cancellationToken);
				return receiver;
			}
		}
		catch
		{
			if (partial != null)
			{
				await partial.DisposeAsync();
			}
			if (bitmapFile != null)
			{
				await bitmapFile.DisposeAsync();
			}
			if (hashesFile != null)
			{
				await hashesFile.DisposeAsync();
			}
			throw;
		}
	}

	public static async Task<string?> FindCompletedDestinationAsync(string receiveRoot, FileTransferManifest manifest, CancellationToken cancellationToken = default(CancellationToken))
	{
		manifest.Validate();
		string root = Path.GetFullPath(receiveRoot);
		string text = Path.Combine(root, ".lanremote-partials");
		if (!Directory.Exists(text))
		{
			return null;
		}
		if ((File.GetAttributes(text) & FileAttributes.ReparsePoint) != 0)
		{
			throw new IOException("接收目录中的续传目录不能是重解析点。");
		}
		string receiptPath = Path.Combine(text, manifest.TransferId.ToString("N") + ".complete.json");
		if (!File.Exists(receiptPath))
		{
			return null;
		}
		RejectReparseFile(receiptPath);
		CompletedTransferReceipt receipt;
		try
		{
			await using FileStream stream = new FileStream(receiptPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
			receipt = await JsonSerializer.DeserializeAsync<CompletedTransferReceipt>((Stream)stream, JsonOptions, cancellationToken);
		}
		catch (JsonException)
		{
			TryDelete(receiptPath);
			return null;
		}
		if ((object)receipt?.Manifest == null)
		{
			TryDelete(receiptPath);
			return null;
		}
		if (receipt.Manifest != manifest)
		{
			throw new InvalidDataException("已完成的传输 ID 已绑定到另一个文件。");
		}
		if (string.IsNullOrWhiteSpace(receipt.DestinationPath))
		{
			TryDelete(receiptPath);
			return null;
		}
		string destination = Path.GetFullPath(receipt.DestinationPath);
		string relativePath = Path.GetRelativePath(root, destination);
		if (Path.IsPathRooted(relativePath) || relativePath == ".." || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
		{
			throw new InvalidDataException("已完成文件的记录路径超出接收目录。");
		}
		if (!File.Exists(destination))
		{
			TryDelete(receiptPath);
			return null;
		}
		RejectReparseFile(destination);
		bool matches = false;
		await using (FileStream stream = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.Asynchronous | FileOptions.SequentialScan))
		{
			if (stream.Length == manifest.Length)
			{
				byte[] array = await SHA256.HashDataAsync(stream, cancellationToken);
				byte[] array2 = Convert.FromHexString(manifest.Sha256Hex);
				matches = CryptographicOperations.FixedTimeEquals(array, array2);
			}
		}
		if (!matches)
		{
			TryDelete(receiptPath);
			return null;
		}
		return destination;
	}

	public FileTransferResumeState GetResumeState()
	{
		lock (_stateGate)
		{
			return new FileTransferResumeState(checked((int)_manifest.ChunkCount), _receivedBitmap);
		}
	}

	public async Task<bool> ReceiveChunkAsync(FileTransferChunk chunk, CancellationToken cancellationToken = default(CancellationToken))
	{
		ArgumentNullException.ThrowIfNull(chunk, "chunk");
		await _chunkGate.WaitAsync(cancellationToken);
		try
		{
			ThrowIfUnavailable();
			if (chunk.Payload == null || chunk.Sha256 == null)
			{
				throw new InvalidDataException("文件分块缺少数据或摘要。");
			}
			if (chunk.Index < 0 || chunk.Index >= _manifest.ChunkCount)
			{
				throw new InvalidDataException("分块序号超出传输清单范围。");
			}
			if (chunk.Payload.Length != _manifest.ExpectedChunkLength(chunk.Index) || chunk.Sha256.Length != 32)
			{
				throw new InvalidDataException("分块长度或摘要长度无效。");
			}
			byte[] actualHash = SHA256.HashData(chunk.Payload);
			if (!CryptographicOperations.FixedTimeEquals(actualHash, chunk.Sha256))
			{
				throw new InvalidDataException("分块 SHA-256 校验失败。");
			}
			int index;
			int bitmapByteOffset;
			checked
			{
				index = (int)chunk.Index;
				long hashOffset = chunk.Index * 32;
				if (IsMarked(index))
				{
					byte[] previousHash = new byte[32];
					await ReadAtExactlyAsync(_hashesFile.SafeFileHandle, previousHash, hashOffset, cancellationToken);
					if (!CryptographicOperations.FixedTimeEquals(previousHash, actualHash))
					{
						throw new InvalidDataException("重复分块与已保存内容不一致，已拒绝覆盖。");
					}
					return false;
				}
				long fileOffset = chunk.Index * _manifest.ChunkSize;
				await RandomAccess.WriteAsync(_partial.SafeFileHandle, chunk.Payload, fileOffset, cancellationToken);
				await RandomAccess.WriteAsync(_hashesFile.SafeFileHandle, actualHash, hashOffset, cancellationToken);
				bitmapByteOffset = index >> 3;
			}
			byte updatedBitmapByte = (byte)(_receivedBitmap[bitmapByteOffset] | (1 << (index & 7)));
			await RandomAccess.WriteAsync(_bitmapFile.SafeFileHandle, new byte[1] { updatedBitmapByte }, bitmapByteOffset, cancellationToken);
			lock (_stateGate)
			{
				_receivedBitmap[bitmapByteOffset] = updatedBitmapByte;
				_receivedCount++;
			}
			ReceivedBytes += chunk.Payload.Length;
			_dirtyChunks++;
			_dirtyBytes += chunk.Payload.Length;
			if (_dirtyChunks >= 8 || _dirtyBytes >= 8388608)
			{
				await FlushCheckpointAsync(cancellationToken);
			}
			return true;
		}
		finally
		{
			_chunkGate.Release();
		}
	}

	public Task<string> CompleteAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
		return CompleteAsync(cleanupReceipt: false, cancellationToken);
	}

	/// <summary>
	/// 校验并落盘完整文件，可选在完成后清理临时收据与空续传目录。
	/// </summary>
	public async Task<string> CompleteAsync(bool cleanupReceipt, CancellationToken cancellationToken = default(CancellationToken))
	{
		await _chunkGate.WaitAsync(cancellationToken);
		try
		{
			ThrowIfUnavailable();
			if (_receivedCount != _manifest.ChunkCount)
			{
				throw new InvalidOperationException("仍有分块未接收，不能完成文件。");
			}
			await FlushCheckpointAsync(cancellationToken, force: true);
			_partial.Position = 0L;
			byte[] array = await SHA256.HashDataAsync(_partial, cancellationToken);
			if (!CryptographicOperations.FixedTimeEquals(right: Convert.FromHexString(_manifest.Sha256Hex), left: array))
			{
				lock (_stateGate)
				{
					Array.Clear(_receivedBitmap);
					_receivedCount = 0;
					ReceivedBytes = 0L;
				}
				if (_receivedBitmap.Length != 0)
				{
					await RandomAccess.WriteAsync(_bitmapFile.SafeFileHandle, _receivedBitmap, 0L, cancellationToken);
				}
				await FlushCheckpointAsync(cancellationToken, force: true);
				throw new InvalidDataException("完整文件 SHA-256 不匹配，已清空完成标记，可重新传输分块。");
			}
			string destination = ResolveDestinationPath(_receiveRoot, _manifest.RelativePath);
			EnsureParentDirectories(_receiveRoot, Path.GetDirectoryName(destination));
			await CloseStreamsAsync();
			try
			{
				while (true)
				{
					try
					{
						File.Move(_partialPath, destination, overwrite: false);
					}
					catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
					{
						destination = NextCollisionPath(destination);
						continue;
					}
					break;
				}
			}
			catch
			{
				if (File.Exists(_partialPath))
				{
					ReopenStreams();
				}
				throw;
			}
			_completed = true;
			if (!cleanupReceipt)
			{
				await SaveCompletionReceiptAsync(_completionReceiptPath, _manifest, destination, CancellationToken.None);
			}
			DeleteResumeFiles();
			if (cleanupReceipt)
			{
				TryDeleteEmptyPartialsDirectory();
			}
			return destination;
		}
		finally
		{
			_chunkGate.Release();
		}
	}

	private void TryDeleteEmptyPartialsDirectory()
	{
		try
		{
			string partialsDir = Path.GetDirectoryName(_partialPath)!;
			if (Directory.Exists(partialsDir) && !Directory.EnumerateFileSystemEntries(partialsDir).Any())
			{
				Directory.Delete(partialsDir, recursive: false);
			}
		}
		catch
		{
		}
	}

	public async ValueTask DisposeAsync()
	{
		await _chunkGate.WaitAsync();
		try
		{
			if (!_disposed)
			{
				if (!_completed && _partial != null)
				{
					await FlushCheckpointAsync(CancellationToken.None, force: true);
				}
				await CloseStreamsAsync();
				_disposed = true;
			}
		}
		finally
		{
			_chunkGate.Release();
		}
	}

	private async Task RevalidateResumeBitmapAsync(CancellationToken cancellationToken)
	{
		bool repaired = false;
		int chunkCount = checked((int)_manifest.ChunkCount);
		if (chunkCount > 0 && (chunkCount & 7) != 0)
		{
			int num = _receivedBitmap.Length - 1;
			byte b = (byte)((1 << (chunkCount & 7)) - 1);
			if ((_receivedBitmap[num] & ~b) != 0)
			{
				_receivedBitmap[num] &= b;
				repaired = true;
			}
		}
		for (int index = 0; index < chunkCount; index++)
		{
			if (IsMarked(index))
			{
				int length = _manifest.ExpectedChunkLength(index);
				byte[] bytes = new byte[length];
				long offset = (long)index * (long)_manifest.ChunkSize;
				long hashOffset = (long)index * 32L;
				bool readOk = await ReadAtExactlyAsync(_partial.SafeFileHandle, bytes, offset, cancellationToken, allowShortRead: true);
				byte[] savedHash = new byte[32];
				if ((readOk & await ReadAtExactlyAsync(_hashesFile.SafeFileHandle, savedHash, hashOffset, cancellationToken, allowShortRead: true)) && CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), savedHash))
				{
					_receivedCount++;
					ReceivedBytes += length;
				}
				else
				{
					ClearMarked(index);
					repaired = true;
				}
			}
		}
		if (repaired)
		{
			await RandomAccess.WriteAsync(_bitmapFile.SafeFileHandle, _receivedBitmap, 0L, cancellationToken);
		}
		await FlushCheckpointAsync(cancellationToken, force: true);
	}

	private async Task FlushCheckpointAsync(CancellationToken cancellationToken, bool force = false)
	{
		if (_partial != null && _bitmapFile != null && _hashesFile != null && (force || _dirtyChunks != 0))
		{
			await _partial.FlushAsync(cancellationToken);
			await _hashesFile.FlushAsync(cancellationToken);
			await _bitmapFile.FlushAsync(cancellationToken);
			_partial.Flush(flushToDisk: true);
			_hashesFile.Flush(flushToDisk: true);
			_bitmapFile.Flush(flushToDisk: true);
			_dirtyChunks = 0;
			_dirtyBytes = 0L;
		}
	}

	private bool IsMarked(int index)
	{
		lock (_stateGate)
		{
			return (_receivedBitmap[index >> 3] & (1 << (index & 7))) != 0;
		}
	}

	private void ClearMarked(int index)
	{
		int num = index >> 3;
		byte b = (byte)(~(1 << (index & 7)));
		lock (_stateGate)
		{
			_receivedBitmap[num] &= b;
		}
	}

	private async Task CloseStreamsAsync()
	{
		if (_partial != null)
		{
			await _partial.DisposeAsync();
			_partial = null;
		}
		if (_bitmapFile != null)
		{
			await _bitmapFile.DisposeAsync();
			_bitmapFile = null;
		}
		if (_hashesFile != null)
		{
			await _hashesFile.DisposeAsync();
			_hashesFile = null;
		}
	}

	private void ReopenStreams()
	{
		FileStream fileStream = null;
		FileStream fileStream2 = null;
		FileStream fileStream3 = null;
		try
		{
			fileStream = new FileStream(_partialPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1048576, FileOptions.Asynchronous | FileOptions.RandomAccess);
			fileStream2 = new FileStream(_bitmapPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
			fileStream3 = new FileStream(_hashesPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
			_partial = fileStream;
			_bitmapFile = fileStream2;
			_hashesFile = fileStream3;
			fileStream = null;
			fileStream2 = null;
			fileStream3 = null;
		}
		finally
		{
			fileStream?.Dispose();
			fileStream2?.Dispose();
			fileStream3?.Dispose();
		}
	}

	private void ThrowIfUnavailable()
	{
		if (_disposed)
		{
			throw new ObjectDisposedException("FileTransferReceiver");
		}
		if (_completed)
		{
			throw new InvalidOperationException("传输已完成。");
		}
	}

	private void DeleteResumeFiles()
	{
		TryDelete(_manifestPath);
		TryDelete(_bitmapPath);
		TryDelete(_hashesPath);
	}

	private static async Task SaveManifestAsync(string path, FileTransferManifest manifest, CancellationToken cancellationToken)
	{
		string temporary = path + ".tmp";
		await using (FileStream stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
		{
			await JsonSerializer.SerializeAsync((Stream)stream, manifest, JsonOptions, cancellationToken);
			await stream.FlushAsync(cancellationToken);
			stream.Flush(flushToDisk: true);
		}
		File.Move(temporary, path, overwrite: false);
	}

	private static async Task SaveCompletionReceiptAsync(string path, FileTransferManifest manifest, string destination, CancellationToken cancellationToken)
	{
		string temporary = path + ".tmp";
		RejectReparseFileIfExists(temporary);
		await using (FileStream stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough | FileOptions.Asynchronous))
		{
			await JsonSerializer.SerializeAsync((Stream)stream, new CompletedTransferReceipt(manifest, destination, DateTime.UtcNow), JsonOptions, cancellationToken);
			await stream.FlushAsync(cancellationToken);
			stream.Flush(flushToDisk: true);
		}
		File.Move(temporary, path, overwrite: true);
	}

	private static async Task<bool> ReadAtExactlyAsync(SafeFileHandle handle, Memory<byte> destination, long offset, CancellationToken cancellationToken, bool allowShortRead = false)
	{
		int num;
		for (int totalRead = 0; totalRead < destination.Length; totalRead += num)
		{
			num = await RandomAccess.ReadAsync(handle, destination.Slice(totalRead), offset + totalRead, cancellationToken);
			if (num == 0)
			{
				if (!allowShortRead)
				{
					throw new EndOfStreamException("续传数据意外结束。");
				}
				return false;
			}
		}
		return true;
	}

	private static string ResolveDestinationPath(string root, string relativePath)
	{
		string text = relativePath.Replace('/', '\\');
		string[] source = text.Split('\\');
		if (source.Any((string segment) =>
		{
			bool flag = segment.Length == 0;
			if (!flag)
			{
				bool flag2 = ((segment == "." || segment == "..") ? true : false);
				flag = flag2;
			}
			return flag || segment.EndsWith(' ') || segment.EndsWith('.') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || segment.Contains(':');
		}))
		{
			throw new InvalidDataException("目标文件名包含无效或越界路径。");
		}
		HashSet<string> reservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6",
			"COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7",
			"LPT8", "LPT9"
		};
		if (source.Any((string segment) => reservedNames.Contains(Path.GetFileNameWithoutExtension(segment))))
		{
			throw new InvalidDataException("目标文件名使用了 Windows 保留名称。");
		}
		string fullPath = Path.GetFullPath(Path.Combine(root, text));
		string relativePath2 = Path.GetRelativePath(root, fullPath);
		if (Path.IsPathRooted(relativePath2) || relativePath2 == ".." || relativePath2.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
		{
			throw new InvalidDataException("目标路径超出接收目录。");
		}
		return fullPath;
	}

	private static void EnsureParentDirectories(string root, string destinationDirectory)
	{
		string relativePath = Path.GetRelativePath(root, destinationDirectory);
		if (relativePath == ".")
		{
			return;
		}
		string text = root;
		InlineArray2<char> buffer = default;
		buffer[0] = Path.DirectorySeparatorChar;
		buffer[1] = Path.AltDirectorySeparatorChar;
		string[] array = relativePath.Split(buffer);
		foreach (string path in array)
		{
			text = Path.Combine(text, path);
			if (Directory.Exists(text))
			{
				if ((File.GetAttributes(text) & FileAttributes.ReparsePoint) != 0)
				{
					throw new IOException("目标路径包含重解析点，已拒绝写入。");
				}
			}
			else
			{
				Directory.CreateDirectory(text);
			}
		}
	}

	private static string NextCollisionPath(string path)
	{
		string directoryName = Path.GetDirectoryName(path);
		string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(path);
		string extension = Path.GetExtension(path);
		for (int i = 2; i < 100000; i++)
		{
			string text = Path.Combine(directoryName, $"{fileNameWithoutExtension} ({i}){extension}");
			if (!File.Exists(text) && !Directory.Exists(text))
			{
				return text;
			}
		}
		throw new IOException("目标目录中同名文件过多，无法生成不冲突的文件名。");
	}

	private static void TryDelete(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
		}
		catch
		{
		}
	}

	private static void RejectReparseFileIfExists(string path)
	{
		if (File.Exists(path))
		{
			RejectReparseFile(path);
		}
	}

	private static void RejectReparseFile(string path)
	{
		if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
		{
			throw new IOException("续传文件不能是重解析点。");
		}
	}
}
