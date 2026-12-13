using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace LanRemote.Services;

/// <summary>
/// 显卡硬件检测器：通过 DXGI 枚举物理 GPU 适配器，自动过滤微软纯软件光栅适配器（WARP）。
/// </summary>
internal static class GpuAdapterDetector
{
	internal sealed record GpuAdapterInfo(
		uint AdapterIndex,
		string Description,
		uint VendorId,
		uint DeviceId,
		ulong DedicatedVideoMemoryBytes,
		bool IsDiscretePreferred);

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	public struct DxgiAdapterDesc1
	{
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string Description;
		public uint VendorId;
		public uint DeviceId;
		public uint SubSysId;
		public uint Revision;
		public nuint DedicatedVideoMemory;
		public nuint DedicatedSystemMemory;
		public nuint SharedSystemMemory;
		public long AdapterLuid;
		public uint Flags;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	public struct DxgiOutputDesc
	{
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string DeviceName;
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
		public int AttachedToDesktop;
		public int Rotation;
		public nint Monitor;
	}

	public const uint DxgiAdapterFlagSoftware = 2u;
	public const int DxgiErrorNotFound = unchecked((int)0x887A0002);

	public static readonly Guid IidIDXGIFactory1 = new Guid("770AAE78-F26F-4DBA-A829-253C83D1B387");
	public static readonly Guid IidIDXGIOutput1 = new Guid("00CDDEA8-939B-4B83-A340-A685226666CC");
	public static readonly Guid IidID3D11Texture2D = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

	[DllImport("dxgi.dll")]
	public static extern int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);

	/// <summary>
	/// 检测本机所有真实硬件显卡（排除 Microsoft Basic Render Driver 等软件适配器）。
	/// </summary>
	public static unsafe IReadOnlyList<GpuAdapterInfo> DetectHardwareAdapters()
	{
		List<GpuAdapterInfo> list = new List<GpuAdapterInfo>();
		Guid iidFactory = IidIDXGIFactory1;
		int hr = CreateDXGIFactory1(ref iidFactory, out nint factoryPtr);
		if (hr != 0 || factoryPtr == IntPtr.Zero)
		{
			return list;
		}
		try
		{
			// IDXGIFactory1::EnumAdapters1 = vtable slot 12 (IUnknown 3 + IDXGIObject 4 + IDXGIFactory 5)
			nint* vtbl = *(nint**)factoryPtr;
			var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)vtbl[12];
			for (uint i = 0; ; i++)
			{
				nint adapterPtr = IntPtr.Zero;
				hr = enumAdapters1(factoryPtr, i, &adapterPtr);
				if (hr == DxgiErrorNotFound || hr != 0 || adapterPtr == IntPtr.Zero)
				{
					break;
				}
				try
				{
					if (TryReadAdapterDesc1(adapterPtr, out DxgiAdapterDesc1 desc) && (desc.Flags & DxgiAdapterFlagSoftware) == 0)
					{
						// 独立显卡通常有专用显存 (>= 64MB) 或 NVIDIA/AMD 厂商标识
						bool isDiscrete = (ulong)desc.DedicatedVideoMemory >= 64UL * 1024 * 1024
							|| desc.VendorId == 0x10DE // NVIDIA
							|| desc.VendorId == 0x1002; // AMD
						list.Add(new GpuAdapterInfo(
							i,
							(desc.Description ?? "GPU").Trim(),
							desc.VendorId,
							desc.DeviceId,
							(ulong)desc.DedicatedVideoMemory,
							isDiscrete));
					}
				}
				finally
				{
					Marshal.Release(adapterPtr);
				}
			}
		}
		catch
		{
		}
		finally
		{
			Marshal.Release(factoryPtr);
		}
		return list;
	}

	/// <summary>
	/// 返回最适合用于描述与渲染加速的硬件显卡（独立显卡优先）。
	/// </summary>
	public static GpuAdapterInfo? DetectPrimaryGpu()
	{
		IReadOnlyList<GpuAdapterInfo> adapters = DetectHardwareAdapters();
		if (adapters.Count == 0)
		{
			return null;
		}
		GpuAdapterInfo? best = null;
		foreach (GpuAdapterInfo a in adapters)
		{
			if (best == null || (a.IsDiscretePreferred && !best.IsDiscretePreferred) || (a.IsDiscretePreferred == best.IsDiscretePreferred && a.DedicatedVideoMemoryBytes > best.DedicatedVideoMemoryBytes))
			{
				best = a;
			}
		}
		return best;
	}

	internal static unsafe bool TryReadAdapterDesc1(nint adapterPtr, out DxgiAdapterDesc1 desc)
	{
		desc = default;
		// IDXGIAdapter1::GetDesc1 = vtable slot 10 (IUnknown 3 + IDXGIObject 4 + IDXGIAdapter 3)
		nint* vtbl = *(nint**)adapterPtr;
		var getDesc1 = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[10];
		int size = Marshal.SizeOf<DxgiAdapterDesc1>();
		nint mem = Marshal.AllocHGlobal(size);
		try
		{
			int hr = getDesc1(adapterPtr, mem);
			if (hr != 0)
			{
				return false;
			}
			desc = Marshal.PtrToStructure<DxgiAdapterDesc1>(mem);
			return true;
		}
		finally
		{
			Marshal.FreeHGlobal(mem);
		}
	}

	internal static unsafe bool TryReadOutputDesc(nint outputPtr, out DxgiOutputDesc desc)
	{
		desc = default;
		// IDXGIOutput::GetDesc = vtable slot 7 (IUnknown 3 + IDXGIObject 4)
		nint* vtbl = *(nint**)outputPtr;
		var getDesc = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[7];
		int size = Marshal.SizeOf<DxgiOutputDesc>();
		nint mem = Marshal.AllocHGlobal(size);
		try
		{
			int hr = getDesc(outputPtr, mem);
			if (hr != 0)
			{
				return false;
			}
			desc = Marshal.PtrToStructure<DxgiOutputDesc>(mem);
			return true;
		}
		finally
		{
			Marshal.FreeHGlobal(mem);
		}
	}
}
