using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using LanRemote.Models;

namespace LanRemote.Services;

/// <summary>
/// 本地剪贴板文件清单采集器与签名工具（支持单文件、多文件及文件夹递归展开）。
/// </summary>
internal static class ClipboardFileCollector
{
	public const int MaxOfferFiles = 2000;

	private static readonly HashSet<string> WindowsReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"CON", "PRN", "AUX", "NUL",
		"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
		"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
	};

	/// <summary>
	/// 收集后的本地文件条目（包含本机绝对路径用于被控端安全读盘）。
	/// </summary>
	internal sealed record CollectedItem(
		int Index,
		string FullPath,
		string RelativePath,
		string TopLevelName,
		long Length,
		DateTime LastWriteTimeUtc);

	/// <summary>
	/// 剪贴板文件收集结果。
	/// </summary>
	internal sealed record CollectionResult(
		string Signature,
		long TotalBytes,
		List<CollectedItem> Items,
		List<RemoteClipboardFileEntry> Entries);

	[DllImport("user32.dll")]
	public static extern uint GetClipboardSequenceNumber();

	/// <summary>
	/// 必须在 STA UI 线程调用：读取当前 Windows 剪贴板中的文件/文件夹列表并展开为可传输清单。
	/// </summary>
	public static CollectionResult? TryCollectFromClipboardOnStaThread()
	{
		try
		{
			if (!Clipboard.ContainsFileDropList())
			{
				return null;
			}
			StringCollection dropList = Clipboard.GetFileDropList();
			if (dropList == null || dropList.Count == 0)
			{
				return null;
			}
			string[] rawPaths = dropList.Cast<string>().ToArray();
			return CollectFromPaths(rawPaths);
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// 将给定文件或文件夹路径列表展开为安全的相对路径清单。
	/// </summary>
	public static CollectionResult? CollectFromPaths(IReadOnlyList<string> rawPaths)
	{
		if (rawPaths == null || rawPaths.Count == 0)
		{
			return null;
		}
		List<CollectedItem> items = new List<CollectedItem>();
		List<RemoteClipboardFileEntry> entries = new List<RemoteClipboardFileEntry>();
		StringBuilder sigBuilder = new StringBuilder();
		long totalBytes = 0L;
		HashSet<string> usedTopNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (string rawPath in rawPaths)
		{
			if (string.IsNullOrWhiteSpace(rawPath))
			{
				continue;
			}
			string fullPath;
			try
			{
				fullPath = Path.GetFullPath(rawPath);
			}
			catch
			{
				continue;
			}

			if (File.Exists(fullPath))
			{
				if (IsReparsePoint(fullPath))
				{
					continue;
				}
				string fileName = Path.GetFileName(fullPath);
				if (!IsSafeSegment(fileName))
				{
					continue;
				}
				string topName = EnsureUniqueTopName(fileName, usedTopNames);
				TryAddFile(fullPath, topName, topName, items, entries, sigBuilder, ref totalBytes);
			}
			else if (Directory.Exists(fullPath))
			{
				if (IsReparsePoint(fullPath))
				{
					continue;
				}
				string dirName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
				if (string.IsNullOrEmpty(dirName) || !IsSafeSegment(dirName))
				{
					continue;
				}
				string topName = EnsureUniqueTopName(dirName, usedTopNames);
				CollectDirectoryRecursive(fullPath, topName, topName, items, entries, sigBuilder, ref totalBytes);
			}

			if (items.Count >= MaxOfferFiles)
			{
				break;
			}
		}

		if (items.Count == 0)
		{
			return null;
		}

		return new CollectionResult(sigBuilder.ToString(), totalBytes, items, entries);
	}

	private static void CollectDirectoryRecursive(
		string currentDirectory,
		string relativePrefix,
		string topLevelName,
		List<CollectedItem> items,
		List<RemoteClipboardFileEntry> entries,
		StringBuilder sigBuilder,
		ref long totalBytes)
	{
		if (items.Count >= MaxOfferFiles)
		{
			return;
		}
		IEnumerable<string> files;
		try
		{
			files = Directory.EnumerateFiles(currentDirectory);
		}
		catch
		{
			return;
		}

		foreach (string file in files)
		{
			if (items.Count >= MaxOfferFiles)
			{
				return;
			}
			if (IsReparsePoint(file))
			{
				continue;
			}
			string name = Path.GetFileName(file);
			if (!IsSafeSegment(name))
			{
				continue;
			}
			string relativePath = Path.Combine(relativePrefix, name);
			if (relativePath.Length > 1000)
			{
				continue;
			}
			TryAddFile(file, relativePath, topLevelName, items, entries, sigBuilder, ref totalBytes);
		}

		IEnumerable<string> subDirs;
		try
		{
			subDirs = Directory.EnumerateDirectories(currentDirectory);
		}
		catch
		{
			return;
		}

		foreach (string subDir in subDirs)
		{
			if (items.Count >= MaxOfferFiles)
			{
				return;
			}
			if (IsReparsePoint(subDir))
			{
				continue;
			}
			string name = Path.GetFileName(subDir);
			if (!IsSafeSegment(name))
			{
				continue;
			}
			string nextPrefix = Path.Combine(relativePrefix, name);
			if (nextPrefix.Length > 950)
			{
				continue;
			}
			CollectDirectoryRecursive(subDir, nextPrefix, topLevelName, items, entries, sigBuilder, ref totalBytes);
		}
	}

	private static void TryAddFile(
		string fullPath,
		string relativePath,
		string topLevelName,
		List<CollectedItem> items,
		List<RemoteClipboardFileEntry> entries,
		StringBuilder sigBuilder,
		ref long totalBytes)
	{
		try
		{
			FileInfo info = new FileInfo(fullPath);
			if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
			{
				return;
			}
			long len = info.Length;
			long maxSingleFileBytes = (long)FileTransferManifest.ReverseChunkSize * FileTransferManifest.MaximumChunks;
			if (len < 0 || len > maxSingleFileBytes)
			{
				return;
			}
			DateTime mtime = info.LastWriteTimeUtc;
			int idx = items.Count;
			items.Add(new CollectedItem(idx, fullPath, relativePath, topLevelName, len, mtime));
			entries.Add(new RemoteClipboardFileEntry(idx, relativePath, topLevelName, len, mtime));
			totalBytes = checked(totalBytes + len);
			sigBuilder.Append(fullPath).Append('|').Append(len).Append('|').Append(mtime.Ticks).Append('\n');
		}
		catch
		{
		}
	}

	private static bool IsReparsePoint(string path)
	{
		try
		{
			return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
		}
		catch
		{
			return true;
		}
	}

	private static bool IsSafeSegment(string segment)
	{
		if (string.IsNullOrEmpty(segment) || segment == "." || segment == ".." || segment.EndsWith(' ') || segment.EndsWith('.') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || segment.Contains(':'))
		{
			return false;
		}
		return !WindowsReservedNames.Contains(Path.GetFileNameWithoutExtension(segment));
	}

	private static string EnsureUniqueTopName(string name, HashSet<string> usedTopNames)
	{
		if (usedTopNames.Add(name))
		{
			return name;
		}
		string stem = Path.GetFileNameWithoutExtension(name);
		string ext = Path.GetExtension(name);
		for (int i = 2; i < 10000; i++)
		{
			string candidate = $"{stem} ({i}){ext}";
			if (usedTopNames.Add(candidate))
			{
				return candidate;
			}
		}
		return Guid.NewGuid().ToString("N");
	}
}
