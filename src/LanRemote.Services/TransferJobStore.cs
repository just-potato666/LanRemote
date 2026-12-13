using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LanRemote.Models;

namespace LanRemote.Services;

internal sealed class TransferJobStore
{
	private sealed record TransferJobEntry(string SourcePath, string TargetDeviceId, FileTransferManifest Manifest, DateTime UpdatedAtUtc);

	private static readonly Lazy<TransferJobStore> SharedStore = new Lazy<TransferJobStore>(() => new TransferJobStore());

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = false,
		MaxDepth = 12
	};

	private readonly object _gate = new object();

	private readonly string _path;

	private Dictionary<string, TransferJobEntry> _entries;

	public static TransferJobStore Shared => SharedStore.Value;

	private TransferJobStore()
	{
		string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote");
		Directory.CreateDirectory(text);
		_path = Path.Combine(text, "transfer-jobs.dpapi");
		_entries = Load();
	}

	public FileTransferManifest? Find(string sourcePath, string targetDeviceId)
	{
		string fullPath = Path.GetFullPath(sourcePath);
		string key = MakeKey(fullPath, targetDeviceId);
		lock (_gate)
		{
			if (!_entries.TryGetValue(key, out TransferJobEntry value))
			{
				return null;
			}
			if (!value.SourcePath.Equals(fullPath, StringComparison.OrdinalIgnoreCase) || !value.TargetDeviceId.Equals(targetDeviceId, StringComparison.OrdinalIgnoreCase) || DateTime.UtcNow - value.UpdatedAtUtc > TimeSpan.FromDays(30))
			{
				Dictionary<string, TransferJobEntry> dictionary = new Dictionary<string, TransferJobEntry>(_entries, StringComparer.Ordinal);
				dictionary.Remove(key);
				PersistAndReplace(dictionary);
				return null;
			}
			value.Manifest.Validate();
			return value.Manifest;
		}
	}

	public void Save(string sourcePath, string targetDeviceId, FileTransferManifest manifest)
	{
		string fullPath = Path.GetFullPath(sourcePath);
		manifest.Validate();
		if (!manifest.TargetDeviceId.Equals(targetDeviceId, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidDataException("传输任务目标设备不匹配。");
		}
		lock (_gate)
		{
			Dictionary<string, TransferJobEntry> dictionary = new Dictionary<string, TransferJobEntry>(_entries, StringComparer.Ordinal) { [MakeKey(fullPath, targetDeviceId)] = new TransferJobEntry(fullPath, targetDeviceId, manifest, DateTime.UtcNow) };
			string[] array = (from pair in dictionary
				where DateTime.UtcNow - pair.Value.UpdatedAtUtc > TimeSpan.FromDays(30)
				select pair.Key).ToArray();
			foreach (string key2 in array)
			{
				dictionary.Remove(key2);
			}
			array = (from pair in dictionary.OrderBy((KeyValuePair<string, TransferJobEntry> pair) => pair.Value.UpdatedAtUtc).Take(Math.Max(0, dictionary.Count - 128))
				select pair.Key).ToArray();
			foreach (string key3 in array)
			{
				dictionary.Remove(key3);
			}
			PersistAndReplace(dictionary);
		}
	}

	public void Remove(string sourcePath, string targetDeviceId)
	{
		string key = MakeKey(Path.GetFullPath(sourcePath), targetDeviceId);
		lock (_gate)
		{
			if (_entries.ContainsKey(key))
			{
				Dictionary<string, TransferJobEntry> dictionary = new Dictionary<string, TransferJobEntry>(_entries, StringComparer.Ordinal);
				dictionary.Remove(key);
				PersistAndReplace(dictionary);
			}
		}
	}

	private Dictionary<string, TransferJobEntry> Load()
	{
		if (!File.Exists(_path))
		{
			return new Dictionary<string, TransferJobEntry>(StringComparer.Ordinal);
		}
		byte[] array = File.ReadAllBytes(_path);
		byte[] array2 = DpapiProtector.Unprotect(array);
		CryptographicOperations.ZeroMemory(array);
		try
		{
			List<TransferJobEntry>? obj = JsonSerializer.Deserialize<List<TransferJobEntry>>(array2, JsonOptions) ?? new List<TransferJobEntry>();
			Dictionary<string, TransferJobEntry> dictionary = new Dictionary<string, TransferJobEntry>(StringComparer.Ordinal);
			foreach (TransferJobEntry item in obj)
			{
				if ((object)item.Manifest == null || string.IsNullOrWhiteSpace(item.SourcePath) || string.IsNullOrWhiteSpace(item.TargetDeviceId))
				{
					throw new InvalidDataException("本机文件传输续传记录格式无效。");
				}
				item.Manifest.Validate();
				dictionary[MakeKey(Path.GetFullPath(item.SourcePath), item.TargetDeviceId)] = item;
			}
			return dictionary;
		}
		catch (JsonException innerException)
		{
			throw new InvalidDataException("本机文件传输续传记录已损坏。", innerException);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array2);
		}
	}

	private void PersistAndReplace(Dictionary<string, TransferJobEntry> replacement)
	{
		byte[] array = JsonSerializer.SerializeToUtf8Bytes(replacement.Values, JsonOptions);
		byte[] array2 = DpapiProtector.Protect(array);
		CryptographicOperations.ZeroMemory(array);
		try
		{
			string text = _path + ".tmp";
			using (FileStream fileStream = new FileStream(text, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
			{
				fileStream.Write(array2);
				fileStream.Flush(flushToDisk: true);
			}
			File.Move(text, _path, overwrite: true);
			_entries = replacement;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array2);
		}
	}

	private static string MakeKey(string sourcePath, string targetDeviceId)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(targetDeviceId.ToLowerInvariant() + "\0" + sourcePath.ToUpperInvariant());
		try
		{
			return Convert.ToHexString(SHA256.HashData(bytes));
		}
		finally
		{
			CryptographicOperations.ZeroMemory(bytes);
		}
	}
}
