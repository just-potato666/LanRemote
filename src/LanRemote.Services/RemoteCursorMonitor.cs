using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LanRemote.Services;

/// <summary>
/// 轻量级系统光标形状探测器（零像素传输开销，仅比对标准系统光标句柄并回传简短名称）。
/// </summary>
internal static class RemoteCursorMonitor
{
	[StructLayout(LayoutKind.Sequential)]
	private struct PointNative
	{
		public int X;
		public int Y;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct CursorInfo
	{
		public int CbSize;
		public int Flags;
		public nint HCursor;
		public PointNative PtScreenPos;
	}

	private const int CursorShowing = 0x00000001;

	private static readonly (nint Handle, string Name)[] StandardCursors = LoadStandardCursorMap();

	[DllImport("user32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetCursorInfo(ref CursorInfo pci);

	[DllImport("user32.dll")]
	private static extern nint LoadCursorW(nint hInstance, nint lpCursorName);

	private static (nint Handle, string Name)[] LoadStandardCursorMap()
	{
		(int Id, string Name)[] defs = new[]
		{
			(32512, "arrow"),
			(32513, "ibeam"),
			(32514, "wait"),
			(32515, "cross"),
			(32649, "hand"),
			(32642, "sizenwse"),
			(32643, "sizenesw"),
			(32644, "sizewe"),
			(32645, "sizens"),
			(32646, "sizeall"),
			(32648, "no"),
			(32650, "appstarting")
		};
		List<(nint, string)> list = new List<(nint, string)>(defs.Length);
		foreach ((int id, string name) in defs)
		{
			try
			{
				nint handle = LoadCursorW(IntPtr.Zero, new IntPtr(id));
				if (handle != IntPtr.Zero)
				{
					list.Add((handle, name));
				}
			}
			catch
			{
			}
		}
		return list.ToArray();
	}

	/// <summary>
	/// 采样当前远程桌面鼠标光标的语义形状名；未知自定义图标统一回退为 "arrow"。
	/// </summary>
	public static string SampleCurrentShapeName()
	{
		try
		{
			CursorInfo info = new CursorInfo
			{
				CbSize = Marshal.SizeOf<CursorInfo>()
			};
			if (!GetCursorInfo(ref info) || (info.Flags & CursorShowing) == 0 || info.HCursor == IntPtr.Zero)
			{
				return "arrow";
			}
			foreach ((nint handle, string name) in StandardCursors)
			{
				if (info.HCursor == handle)
				{
					return name;
				}
			}
		}
		catch
		{
		}
		return "arrow";
	}
}
