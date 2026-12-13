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
			return val is string s && !string.IsNullOrWhiteSpace(s);
		}
		catch
		{
			return false;
		}
	}

	[SupportedOSPlatform("windows")]
	public static void SetAutoStartEnabled(bool enabled, string? executablePath = null)
	{
		string exe = string.IsNullOrWhiteSpace(executablePath)
			? (Environment.ProcessPath ?? string.Empty)
			: executablePath.Trim();
		using RegistryKey key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, writable: true)
			?? Registry.CurrentUser.CreateSubKey(AutoStartRunKey, writable: true);
		if (enabled)
		{
			if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
			{
				throw new InvalidOperationException("未找到可执行文件路径，无法设置开机自启。");
			}
			key.SetValue(AutoStartValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
		}
		else
		{
			key.DeleteValue(AutoStartValueName, throwOnMissingValue: false);
		}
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
