using System;
using System.Runtime.InteropServices;

namespace LanRemote.Services;

/// <summary>
/// Windows Core Audio (WASAPI) COM 互操作声明与音频格式解析工具。
/// </summary>
internal static class CoreAudioInterop
{
	public enum EDataFlow
	{
		eRender = 0,
		eCapture = 1,
		eAll = 2
	}

	public enum ERole
	{
		eConsole = 0,
		eMultimedia = 1,
		eCommunications = 2
	}

	public enum AudioClientShareMode
	{
		Shared = 0,
		Exclusive = 1
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct WaveFormatEx
	{
		public ushort FormatTag;
		public ushort Channels;
		public uint SamplesPerSec;
		public uint AvgBytesPerSec;
		public ushort BlockAlign;
		public ushort BitsPerSample;
		public ushort CbSize;
	}

	public const uint ClsCtxAll = 23u;
	public const uint DeviceStateActive = 0x00000001u;
	public const uint AudclntStreamFlagsLoopback = 0x00020000u;
	public const uint AudclntStreamFlagsEventCallback = 0x00040000u;
	public const uint AudclntBufferFlagsSilent = 0x00000002u;
	public const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
	public const int AudclntEBufferSizeNotAligned = unchecked((int)0x88890019);

	public const ushort WaveFormatPcm = 1;
	public const ushort WaveFormatIeeeFloat = 3;
	public const ushort WaveFormatExtensible = 0xFFFE;

	public static readonly Guid ClsidMmDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
	public static readonly Guid IidIAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
	public static readonly Guid IidIAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
	public static readonly Guid IidIAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
	public static readonly Guid IidIAudioMeterInformation = new Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064");

	public static readonly Guid KsDataFormatSubtypePcm = new Guid("00000001-0000-0010-8000-00AA00389B71");
	public static readonly Guid KsDataFormatSubtypeIeeeFloat = new Guid("00000003-0000-0010-8000-00AA00389B71");

	[ComImport]
	[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IMMDeviceEnumerator
	{
		[PreserveSig]
		int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);

		[PreserveSig]
		int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);

		[PreserveSig]
		int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

		[PreserveSig]
		int RegisterEndpointNotificationCallback(nint pClient);

		[PreserveSig]
		int UnregisterEndpointNotificationCallback(nint pClient);
	}

	[ComImport]
	[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IMMDeviceCollection
	{
		[PreserveSig]
		int GetCount(out uint pcDevices);

		[PreserveSig]
		int Item(uint nDevice, out IMMDevice ppDevice);
	}

	[ComImport]
	[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IMMDevice
	{
		[PreserveSig]
		int Activate([In] ref Guid iid, uint dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

		[PreserveSig]
		int OpenPropertyStore(uint stgmAccess, out nint ppProperties);

		[PreserveSig]
		int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

		[PreserveSig]
		int GetState(out uint pdwState);
	}

	[ComImport]
	[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IAudioClient
	{
		[PreserveSig]
		int Initialize(AudioClientShareMode shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, nint pFormat, nint audioSessionGuid);

		[PreserveSig]
		int GetBufferSize(out uint pNumBufferFrames);

		[PreserveSig]
		int GetStreamLatency(out long phnsLatency);

		[PreserveSig]
		int GetCurrentPadding(out uint pNumPaddingFrames);

		[PreserveSig]
		int IsFormatSupported(AudioClientShareMode shareMode, nint pFormat, out nint ppClosestMatch);

		[PreserveSig]
		int GetMixFormat(out nint ppDeviceFormat);

		[PreserveSig]
		int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

		[PreserveSig]
		int Start();

		[PreserveSig]
		int Stop();

		[PreserveSig]
		int Reset();

		[PreserveSig]
		int SetEventHandle(nint eventHandle);

		[PreserveSig]
		int GetService([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
	}

	[ComImport]
	[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IAudioCaptureClient
	{
		[PreserveSig]
		int GetBuffer(out nint ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);

		[PreserveSig]
		int ReleaseBuffer(uint numFramesRead);

		[PreserveSig]
		int GetNextPacketSize(out uint pNumFramesInNextPacket);
	}

	[ComImport]
	[Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IAudioRenderClient
	{
		[PreserveSig]
		int GetBuffer(uint numFramesRequested, out nint ppData);

		[PreserveSig]
		int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
	}

	[ComImport]
	[Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IAudioMeterInformation
	{
		[PreserveSig]
		int GetPeakValue(out float pfPeak);

		[PreserveSig]
		int GetMeteringChannelCount(out uint pnChannelCount);

		[PreserveSig]
		int GetChannelsPeakValues(uint u32ChannelCount, nint afPeakValues);

		[PreserveSig]
		int QueryHardwareSupport(out uint pdwHardwareSupportMask);
	}

	public sealed record ParsedMixFormat(
		int SampleRate,
		int Channels,
		int BitsPerSample,
		int BlockAlign,
		bool IsFloat,
		int ValidBitsPerSample = 0);

	public static IMMDeviceEnumerator CreateEnumerator()
	{
		Type? type = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
		if (type == null)
		{
			throw new PlatformNotSupportedException("无法初始化 Windows 音频设备枚举器。");
		}
		return (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
	}

	public static ParsedMixFormat ParseMixFormat(nint waveFormatPtr)
	{
		WaveFormatEx wf = Marshal.PtrToStructure<WaveFormatEx>(waveFormatPtr);
		bool isFloat = wf.FormatTag == WaveFormatIeeeFloat;
		int validBits = wf.BitsPerSample;
		if (wf.FormatTag == WaveFormatExtensible && wf.CbSize >= 22)
		{
			ushort wValidBits = (ushort)Marshal.ReadInt16(waveFormatPtr, 18);
			if (wValidBits > 0 && wValidBits <= wf.BitsPerSample)
			{
				validBits = wValidBits;
			}
			Guid subFormat = Marshal.PtrToStructure<Guid>(IntPtr.Add(waveFormatPtr, 24));
			isFloat = subFormat == KsDataFormatSubtypeIeeeFloat;
		}
		return new ParsedMixFormat(
			(int)wf.SamplesPerSec,
			wf.Channels,
			wf.BitsPerSample,
			wf.BlockAlign,
			isFloat,
			validBits);
	}

	/// <summary>
	/// 查询音频渲染端点当前的实时输出峰值（用于多输出设备场景下自动追踪正在发声的设备）。
	/// </summary>
	public static float TryGetDevicePeakValue(IMMDevice device)
	{
		try
		{
			Guid iidMeter = IidIAudioMeterInformation;
			if (device.Activate(ref iidMeter, ClsCtxAll, IntPtr.Zero, out object meterObj) == 0 && meterObj is IAudioMeterInformation meter)
			{
				try
				{
					if (meter.GetPeakValue(out float peak) == 0)
					{
						return peak;
					}
				}
				finally
				{
					Marshal.ReleaseComObject(meter);
				}
			}
		}
		catch
		{
		}
		return 0f;
	}

	/// <summary>
	/// 安全获取指定角色的默认音频端点 ID（失败返回 null）。
	/// </summary>
	public static string? TryGetDefaultEndpointId(IMMDeviceEnumerator enumerator, EDataFlow flow, ERole role)
	{
		try
		{
			if (enumerator.GetDefaultAudioEndpoint(flow, role, out IMMDevice? dev) == 0 && dev != null)
			{
				try
				{
					if (dev.GetId(out string id) == 0)
					{
						return id;
					}
				}
				finally
				{
					Marshal.ReleaseComObject(dev);
				}
			}
		}
		catch
		{
		}
		return null;
	}

	/// <summary>
	/// 将任意 1/2/多声道原始帧混缩为立体声左右浮点样本（5.1/7.1 自动保留中置和环绕声道，防止人声丢失）。
	/// </summary>
	public static unsafe void DownmixToStereo(float* row, int channels, out float left, out float right)
	{
		if (channels <= 1)
		{
			left = row[0];
			right = row[0];
			return;
		}
		float l = row[0];
		float r = row[1];
		if (channels >= 3)
		{
			// 标准声道顺序：0=FL, 1=FR, 2=FC, 3=LFE, 4=BL/SL, 5=BR/SR, 6=SL, 7=SR
			float center = row[2] * 0.70710677f;
			l += center;
			r += center;
			if (channels >= 6)
			{
				l += row[4] * 0.5f;
				r += row[5] * 0.5f;
			}
			if (channels >= 8)
			{
				l += row[6] * 0.5f;
				r += row[7] * 0.5f;
			}
		}
		left = l;
		right = r;
	}

	[DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	public static extern nint AvSetMmThreadCharacteristicsW(string taskName, out uint taskIndex);

	[DllImport("avrt.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool AvRevertMmThreadCharacteristics(nint avrtHandle);

	[DllImport("winmm.dll")]
	public static extern uint timeBeginPeriod(uint uPeriod);

	[DllImport("winmm.dll")]
	public static extern uint timeEndPeriod(uint uPeriod);
}
