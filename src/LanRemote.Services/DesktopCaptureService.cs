using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using LanRemote.Models;

namespace LanRemote.Services;

internal static class DesktopCaptureService
{
	private const int EnumCurrentSettings = -1;

	public const string AllScreensDeviceName = "__ALL__";

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct DevModeW
	{
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string dmDeviceName;
		public ushort dmSpecVersion;
		public ushort dmDriverVersion;
		public ushort dmSize;
		public ushort dmDriverExtra;
		public uint dmFields;
		public int dmPositionX;
		public int dmPositionY;
		public uint dmDisplayOrientation;
		public uint dmDisplayFixedOutput;
		public short dmColor;
		public short dmDuplex;
		public short dmYResolution;
		public short dmTTOption;
		public short dmCollate;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string dmFormName;
		public ushort dmLogPixels;
		public uint dmBitsPerPel;
		public uint dmPelsWidth;
		public uint dmPelsHeight;
		public uint dmDisplayFlags;
		public uint dmDisplayFrequency;
		public uint dmICMMethod;
		public uint dmICMIntent;
		public uint dmMediaType;
		public uint dmDitherType;
		public uint dmReserved1;
		public uint dmReserved2;
		public uint dmPanningWidth;
		public uint dmPanningHeight;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DevModeW devMode);

	public static RemoteScreenInfo GetPrimaryScreenInfo()
	{
		return ToInfo(Screen.PrimaryScreen ?? Screen.AllScreens.FirstOrDefault() ?? throw new InvalidOperationException("当前桌面没有可用显示器。"), 1);
	}

	/// <summary>
	/// 枚举全部物理显示器，并在多屏环境下附带“全部显示器拼接”逻辑视图选项。
	/// </summary>
	public static IReadOnlyList<RemoteScreenInfo> GetAllScreenInfos()
	{
		Screen[] all = Screen.AllScreens;
		if (all == null || all.Length == 0)
		{
			return new[] { GetPrimaryScreenInfo() };
		}

		List<RemoteScreenInfo> list = new List<RemoteScreenInfo>(all.Length + 1);
		int index = 1;
		int maxHz = 60;
		foreach (Screen screen in all)
		{
			RemoteScreenInfo info = ToInfo(screen, index++);
			if (info.RefreshHz > maxHz)
			{
				maxHz = info.RefreshHz;
			}
			list.Add(info);
		}
		if (all.Length > 1)
		{
			Rectangle vs = SystemInformation.VirtualScreen;
			list.Add(new RemoteScreenInfo(AllScreensDeviceName, $"全部显示器 ({all.Length} 屏拼接)", vs.X, vs.Y, vs.Width, vs.Height, maxHz, IsPrimary: false));
		}
		return list;
	}

	/// <summary>
	/// 按设备名查找目标显示器信息（找不到时回退到主显示器）。
	/// </summary>
	public static RemoteScreenInfo ResolveScreenInfo(string? deviceName)
	{
		IReadOnlyList<RemoteScreenInfo> screens = GetAllScreenInfos();
		if (!string.IsNullOrWhiteSpace(deviceName))
		{
			RemoteScreenInfo? matched = screens.FirstOrDefault(s => string.Equals(s.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
			if (matched != null)
			{
				return matched;
			}
		}
		return screens.FirstOrDefault(s => s.IsPrimary) ?? screens[0];
	}

	public static DesktopCaptureSession CreateSession(RemoteScreenInfo screen)
	{
		return new DesktopCaptureSession(screen);
	}

	public static int QueryDisplayRefreshHz(string? deviceName)
	{
		try
		{
			DevModeW mode = new DevModeW
			{
				dmSize = (ushort)Marshal.SizeOf<DevModeW>()
			};
			if (EnumDisplaySettingsW(deviceName, EnumCurrentSettings, ref mode) && mode.dmDisplayFrequency >= 24 && mode.dmDisplayFrequency <= 500)
			{
				return (int)mode.dmDisplayFrequency;
			}
		}
		catch
		{
		}
		return 0;
	}

	public static RemoteScreenInfo ToInfo(Screen screen, int index = 1)
	{
		Rectangle bounds = screen.Bounds;
		int refreshHz = QueryDisplayRefreshHz(screen.DeviceName);
		string label = screen.Primary ? $"显示器 {index} (主屏)" : $"显示器 {index}";
		return new RemoteScreenInfo(screen.DeviceName, label, bounds.X, bounds.Y, bounds.Width, bounds.Height, refreshHz, screen.Primary);
	}
}
