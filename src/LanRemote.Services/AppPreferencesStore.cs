using System;
using System.IO;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace LanRemote.Services;

/// <summary>
/// 应用用户偏好设置数据模型。
/// </summary>
public sealed record AppPreferences
{
	public string DefaultQualityTag { get; init; } = "1080p";

	public int DefaultFps { get; init; } = 120;

	public bool DefaultAudioEnabled { get; init; } = true;

	public bool DefaultFullscreen { get; init; } = true;

	/// <summary>
	/// 左上角帧率 HUD 模式：0=详细(FPS+画质+延迟+带宽+GPU)，1=极简(FPS+延迟)，2=隐藏。
	/// </summary>
	public int DefaultHudMode { get; init; } = 0;

	/// <summary>
	/// true=长按 Esc 1 秒退出远程控制（单击透传远端，防误关）；false=单击 Esc 直接关闭控制窗口。
	/// </summary>
	public bool HoldEscToExit { get; init; } = true;

	/// <summary>
	/// 是否在每次连接远程桌面时默认启用本机防截图保护。
	/// </summary>
	public bool PreventLocalCaptureByDefault { get; init; } = false;

	/// <summary>
	/// 自定义文件接收保存目录；为空时回退至“我的文档\LanRemoteReceived”。
	/// </summary>
	public string? CustomReceiveDirectory { get; init; }
}

/// <summary>
/// 持久化用户偏好设置与开机自启管理器。
/// </summary>
internal sealed class AppPreferencesStore
{
	private const string AutoStartRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
	private const string AutoStartApprovedRunKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
	private const string AutoStartValueName = "LanRemote";

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true,
		PropertyNameCaseInsensitive = true
	};

	public static AppPreferencesStore Shared { get; } = new AppPreferencesStore();

	private readonly object _gate = new object();
	private readonly string _filePath;
	private AppPreferences _current;

	public event Action<AppPreferences>? PreferencesChanged;

	public static event Action<bool>? AutoStartChanged;

	public AppPreferencesStore()
		: this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote"))
	{
	}

	internal AppPreferencesStore(string directory)
	{
		Directory.CreateDirectory(directory);
		_filePath = Path.Combine(directory, "preferences.json");
		_current = Load();
	}

	public AppPreferences Current
	{
		get
		{
			lock (_gate)
			{
				return _current;
			}
		}
	}

	public void Update(Func<AppPreferences, AppPreferences> updater)
	{
		ArgumentNullException.ThrowIfNull(updater);
		AppPreferences next;
		lock (_gate)
		{
			next = Sanitize(updater(_current));
			Persist(next);
			_current = next;
		}
		PreferencesChanged?.Invoke(next);
	}

	public string GetEffectiveReceiveDirectory()
	{
		string? custom = Current.CustomReceiveDirectory;
		if (!string.IsNullOrWhiteSpace(custom))
		{
			return custom.Trim();
		}
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LanRemoteReceived");
	}

	[SupportedOSPlatform("windows")]
	public static bool IsAutoStartEnabled()
	{
		try
		{
			using RegistryKey? key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, writable: false);
			object? val = key?.GetValue(AutoStartValueName);
			if (val is not string s || string.IsNullOrWhiteSpace(s))
			{
				return false;
			}
			// 检查 Windows 任务管理器启动审批状态（首字节为奇数如 0x03 表示被系统启动管理禁用）
			using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(AutoStartApprovedRunKey, writable: false);
			if (approvedKey?.GetValue(AutoStartValueName) is byte[] bytes && bytes.Length > 0 && (bytes[0] & 1) == 1)
			{
				return false;
			}
			return true;
		}
		catch
		{
			return false;
		}
	}

	[SupportedOSPlatform("windows")]
	public static string? GetAutoStartCommand()
	{
		try
		{
			using RegistryKey? key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, writable: false);
			return key?.GetValue(AutoStartValueName) as string;
		}
		catch
		{
			return null;
		}
	}

	[SupportedOSPlatform("windows")]
	public static void SetAutoStartEnabled(bool enabled, string? executablePath = null)
	{
		string exe = string.IsNullOrWhiteSpace(executablePath)
			? (Environment.ProcessPath ?? string.Empty)
			: executablePath.Trim();
		using RegistryKey key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, writable: true)
			?? Registry.CurrentUser.CreateSubKey(AutoStartRunKey, writable: true)
			?? throw new InvalidOperationException("无法打开当前用户的开机启动注册表键。");
		if (enabled)
		{
			if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
			{
				throw new InvalidOperationException("未找到可执行文件路径，无法设置开机自启。");
			}
			string command = $"\"{exe}\" --minimized";
			key.SetValue(AutoStartValueName, command, RegistryValueKind.String);
			// 若曾在任务管理器里禁用过此项，清理禁用标记或写入启用状态以确保下次开机生效
			try
			{
				using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(AutoStartApprovedRunKey, writable: true);
				if (approvedKey?.GetValue(AutoStartValueName) != null)
				{
					byte[] enabledBytes = new byte[12];
					enabledBytes[0] = 0x02;
					approvedKey.SetValue(AutoStartValueName, enabledBytes, RegistryValueKind.Binary);
				}
			}
			catch
			{
			}
			string? readBack = key.GetValue(AutoStartValueName) as string;
			if (!string.Equals(readBack, command, StringComparison.Ordinal))
			{
				throw new InvalidOperationException("写入开机启动项后回读校验失败，可能被安全软件拦截。");
			}
		}
		else
		{
			key.DeleteValue(AutoStartValueName, throwOnMissingValue: false);
		}
		AutoStartChanged?.Invoke(enabled);
	}

	private AppPreferences Load()
	{
		if (!File.Exists(_filePath))
		{
			return new AppPreferences();
		}
		try
		{
			string json = File.ReadAllText(_filePath);
			AppPreferences? loaded = JsonSerializer.Deserialize<AppPreferences>(json, JsonOptions);
			return Sanitize(loaded ?? new AppPreferences());
		}
		catch
		{
			return new AppPreferences();
		}
	}

	private void Persist(AppPreferences prefs)
	{
		string json = JsonSerializer.Serialize(prefs, JsonOptions);
		string tmp = _filePath + ".tmp";
		File.WriteAllText(tmp, json);
		File.Move(tmp, _filePath, overwrite: true);
	}

	private static AppPreferences Sanitize(AppPreferences prefs)
	{
		string q = prefs.DefaultQualityTag?.ToLowerInvariant() switch
		{
			"2k" => "2k",
			"4k" => "4k",
			_ => "1080p"
		};
		int fps = prefs.DefaultFps switch
		{
			30 or 60 or 90 or 120 => prefs.DefaultFps,
			_ => 120
		};
		int hud = Math.Clamp(prefs.DefaultHudMode, 0, 2);
		string? recv = string.IsNullOrWhiteSpace(prefs.CustomReceiveDirectory) ? null : prefs.CustomReceiveDirectory.Trim();
		return prefs with
		{
			DefaultQualityTag = q,
			DefaultFps = fps,
			DefaultHudMode = hud,
			CustomReceiveDirectory = recv
		};
	}
}
