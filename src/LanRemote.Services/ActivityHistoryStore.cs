using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LanRemote.Services;

/// <summary>
/// 本地活动审计事件记录与传输历史存储（仅记录连接、配对、唤醒、同步及文件收发元数据）。
/// </summary>
internal static class ActivityHistoryStore
{
	public sealed record ActivityEventItem(
		DateTime TimestampUtc,
		string Category,
		string PeerName,
		string Summary,
		bool IsWarning = false);

	public sealed record TransferRecordItem(
		DateTime TimestampUtc,
		string Direction,
		string PeerName,
		string FileName,
		long TotalBytes,
		string TargetPath,
		string StatusText,
		bool IsSuccess);

	private const int MaxEvents = 200;
	private const int MaxTransfers = 150;

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true,
		PropertyNameCaseInsensitive = true
	};

	private static readonly object Gate = new object();
	private static string EventsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "activity-history.json");
	private static string TransfersPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "transfer-history.json");

	public static event Action? HistoryUpdated;

	public static void RecordEvent(string category, string peerName, string summary, bool isWarning = false)
	{
		try
		{
			lock (Gate)
			{
				List<ActivityEventItem> items = LoadList<ActivityEventItem>(EventsPath);
				items.Insert(0, new ActivityEventItem(DateTime.UtcNow, category, peerName, summary, isWarning));
				if (items.Count > MaxEvents)
				{
					items.RemoveRange(MaxEvents, items.Count - MaxEvents);
				}
				SaveList(EventsPath, items);
			}
			HistoryUpdated?.Invoke();
		}
		catch
		{
		}
	}

	public static IReadOnlyList<ActivityEventItem> GetRecentEvents(int maxCount = 80)
	{
		lock (Gate)
		{
			return LoadList<ActivityEventItem>(EventsPath).Take(maxCount).ToArray();
		}
	}

	public static void ClearEvents()
	{
		try
		{
			lock (Gate)
			{
				if (File.Exists(EventsPath))
				{
					File.Delete(EventsPath);
				}
			}
			HistoryUpdated?.Invoke();
		}
		catch
		{
		}
	}

	public static void RecordTransfer(string direction, string peerName, string fileName, long totalBytes, string targetPath, string statusText, bool isSuccess)
	{
		try
		{
			lock (Gate)
			{
				List<TransferRecordItem> items = LoadList<TransferRecordItem>(TransfersPath);
				items.Insert(0, new TransferRecordItem(DateTime.UtcNow, direction, peerName, fileName, totalBytes, targetPath, statusText, isSuccess));
				if (items.Count > MaxTransfers)
				{
					items.RemoveRange(MaxTransfers, items.Count - MaxTransfers);
				}
				SaveList(TransfersPath, items);
			}
			HistoryUpdated?.Invoke();
		}
		catch
		{
		}
	}

	public static IReadOnlyList<TransferRecordItem> GetRecentTransfers(int maxCount = 80)
	{
		lock (Gate)
		{
			return LoadList<TransferRecordItem>(TransfersPath).Take(maxCount).ToArray();
		}
	}

	public static void ClearTransfers()
	{
		try
		{
			lock (Gate)
			{
				if (File.Exists(TransfersPath))
				{
					File.Delete(TransfersPath);
				}
			}
			HistoryUpdated?.Invoke();
		}
		catch
		{
		}
	}

	private static List<T> LoadList<T>(string path)
	{
		if (!File.Exists(path))
		{
			return new List<T>();
		}
		try
		{
			string json = File.ReadAllText(path);
			return JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? new List<T>();
		}
		catch
		{
			return new List<T>();
		}
	}

	private static void SaveList<T>(string path, List<T> items)
	{
		string? dir = Path.GetDirectoryName(path);
		if (!string.IsNullOrWhiteSpace(dir))
		{
			Directory.CreateDirectory(dir);
		}
		string json = JsonSerializer.Serialize(items, JsonOptions);
		string tmp = path + ".tmp";
		File.WriteAllText(tmp, json);
		File.Move(tmp, path, overwrite: true);
	}
}
