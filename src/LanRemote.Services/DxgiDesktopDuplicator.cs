using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using LanRemote.Models;

namespace LanRemote.Services;

/// <summary>
/// 基于 DXGI Desktop Duplication (D3D11) 与 WIC 原生 JPEG 编码的 GPU 硬件加速桌面采集器。
/// 自动匹配承载目标显示器输出的物理显卡，支持脏矩形局部更新与零拷贝显存映射编码。
/// </summary>
internal sealed unsafe class DxgiDesktopDuplicator : IDisposable
{
	internal enum CaptureOutcome
	{
		NoChange,
		FullFrame,
		PatchFrame,
		AccessLost,
		Unavailable
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11Texture2dDesc
	{
		public uint Width;
		public uint Height;
		public uint MipLevels;
		public uint ArraySize;
		public uint Format;
		public uint SampleCount;
		public uint SampleQuality;
		public uint Usage;
		public uint BindFlags;
		public uint CpuAccessFlags;
		public uint MiscFlags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11Box
	{
		public uint Left;
		public uint Top;
		public uint Front;
		public uint Right;
		public uint Bottom;
		public uint Back;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct D3D11MappedSubresource
	{
		public nint pData;
		public uint RowPitch;
		public uint DepthPitch;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DxgiRational
	{
		public uint Numerator;
		public uint Denominator;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DxgiModeDesc
	{
		public uint Width;
		public uint Height;
		public DxgiRational RefreshRate;
		public uint Format;
		public uint ScanlineOrdering;
		public uint Scaling;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DxgiSampleDesc
	{
		public uint Count;
		public uint Quality;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DxgiOutduplDesc
	{
		public DxgiModeDesc ModeDesc;
		public uint Rotation;
		public int DesktopImageInSystemMemory;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DxgiOutduplFrameInfo
	{
		public long LastPresentTime;
		public long LastMouseUpdateTime;
		public uint AccumulatedFrames;
		public int RectsCoalesced;
		public int ProtectedContentMaskedOut;
		public int PointerPositionX;
		public int PointerPositionY;
		public int PointerPositionVisible;
		public uint TotalMetadataBufferSize;
		public uint PointerShapeBufferSize;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct WinRect
	{
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DxgiOutduplMoveRect
	{
		public int SrcX;
		public int SrcY;
		public WinRect DestinationRect;
	}

	private const uint D3d11CreateDeviceBgraSupport = 0x20u;
	private const uint DxgiFormatB8G8R8A8Unorm = 87u;
	private const uint D3d11UsageStaging = 3u;
	private const uint D3d11CpuAccessRead = 0x20000u;
	private const int D3d11MapRead = 1;

	private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
	private const int DxgiErrorAccessLost = unchecked((int)0x887A0026);
	private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

	private nint _d3dDevice;
	private nint _d3dContext;
	private nint _duplication;
	private nint _stagingTexture;
	private readonly WicJpegEncoder _wicEncoder;
	private byte[] _metadataBuffer = new byte[16384];
	private bool _hasSentFullFrame;
	private int _lastScaledOutW;
	private int _lastScaledOutH;
	private bool _disposed;

	public int Width { get; }
	public int Height { get; }
	public string AdapterDescription { get; }
	public static string? LastDiagnostic { get; private set; }

	private DxgiDesktopDuplicator(nint d3dDevice, nint d3dContext, nint duplication, nint stagingTexture, WicJpegEncoder wicEncoder, int width, int height, string adapterDescription)
	{
		_d3dDevice = d3dDevice;
		_d3dContext = d3dContext;
		_duplication = duplication;
		_stagingTexture = stagingTexture;
		_wicEncoder = wicEncoder;
		Width = width;
		Height = height;
		AdapterDescription = adapterDescription;
	}

	/// <summary>
	/// 检测显卡并尝试为指定显示器初始化 DXGI Desktop Duplication。
	/// </summary>
	public static bool TryCreateForMonitor(string? monitorDeviceName, out DxgiDesktopDuplicator? duplicator, out string? gpuDescription)
	{
		duplicator = null;
		gpuDescription = null;

		Guid iidFactory = GpuAdapterDetector.IidIDXGIFactory1;
		if (GpuAdapterDetector.CreateDXGIFactory1(ref iidFactory, out nint factoryPtr) != 0 || factoryPtr == IntPtr.Zero)
		{
			return false;
		}

		List<string> trace = new List<string>();
		try
		{
			nint* factoryVtbl = *(nint**)factoryPtr;
			var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)factoryVtbl[12];

			for (uint adapterIdx = 0; ; adapterIdx++)
			{
				nint adapterPtr = IntPtr.Zero;
				int hr = enumAdapters1(factoryPtr, adapterIdx, &adapterPtr);
				if (hr == DxgiErrorNotFound || hr != 0 || adapterPtr == IntPtr.Zero)
				{
					break;
				}
				try
				{
					if (!GpuAdapterDetector.TryReadAdapterDesc1(adapterPtr, out GpuAdapterDetector.DxgiAdapterDesc1 adapterDesc))
					{
						continue;
					}
					if ((adapterDesc.Flags & GpuAdapterDetector.DxgiAdapterFlagSoftware) != 0)
					{
						continue;
					}

					// IDXGIAdapter::EnumOutputs = slot 7 (IUnknown 3 + IDXGIObject 4)
					nint* adapterVtbl = *(nint**)adapterPtr;
					var enumOutputs = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)adapterVtbl[7];

					for (uint outIdx = 0; ; outIdx++)
					{
						nint outputPtr = IntPtr.Zero;
						hr = enumOutputs(adapterPtr, outIdx, &outputPtr);
						if (hr == DxgiErrorNotFound || hr != 0 || outputPtr == IntPtr.Zero)
						{
							if (outIdx == 0) trace.Add($"A{adapterIdx}:NoOut");
							break;
						}
						try
						{
							if (!GpuAdapterDetector.TryReadOutputDesc(outputPtr, out GpuAdapterDetector.DxgiOutputDesc outDesc) || outDesc.AttachedToDesktop == 0)
							{
								trace.Add($"A{adapterIdx}O{outIdx}:Att={outDesc.AttachedToDesktop}");
								continue;
							}
							bool nameMatch = string.IsNullOrWhiteSpace(monitorDeviceName)
								|| string.Equals(outDesc.DeviceName?.Trim(), monitorDeviceName.Trim(), StringComparison.OrdinalIgnoreCase);
							if (!nameMatch)
							{
								continue;
							}

							string descText = (adapterDesc.Description ?? "GPU").Trim();
							if (TryCreateOnAdapterAndOutput(adapterPtr, outputPtr, descText, out duplicator, out string? failStep))
							{
								gpuDescription = descText;
								return true;
							}
							trace.Add($"A{adapterIdx}O{outIdx}({outDesc.DeviceName}):{failStep}");
						}
						finally
						{
							Marshal.Release(outputPtr);
						}
					}
				}
				finally
				{
					Marshal.Release(adapterPtr);
				}
			}
		}
		catch (Exception ex)
		{
			trace.Add(ex.Message);
		}
		finally
		{
			LastDiagnostic = string.Join(" | ", trace);
			Marshal.Release(factoryPtr);
		}
		return false;
	}

	private static bool TryCreateOnAdapterAndOutput(nint adapterPtr, nint outputPtr, string adapterDesc, out DxgiDesktopDuplicator? duplicator, out string? failStep)
	{
		failStep = null;
		duplicator = null;
		nint d3dDevice = IntPtr.Zero;
		nint d3dContext = IntPtr.Zero;
		nint output1 = IntPtr.Zero;
		nint duplication = IntPtr.Zero;
		nint staging = IntPtr.Zero;
		WicJpegEncoder? wicEncoder = null;

		try
		{
			int[] featureLevels = { 0xB100 /* 11_1 */, 0xB000 /* 11_0 */, 0xA100 /* 10_1 */, 0xA000 /* 10_0 */ };
			int hr;
			fixed (int* pLevels = featureLevels)
			{
				hr = D3D11CreateDevice(
					adapterPtr,
					0, // D3D_DRIVER_TYPE_UNKNOWN (传入非空 adapter 时必须为 0)
					IntPtr.Zero,
					D3d11CreateDeviceBgraSupport,
					pLevels,
					featureLevels.Length,
					7, // D3D11_SDK_VERSION
					out d3dDevice,
					out _,
					out d3dContext);
			}
			if (hr != 0 || d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero)
			{
				failStep = $"D3D11CreateDevice=0x{hr:X8}";
				return false;
			}

			Guid iidOutput1 = GpuAdapterDetector.IidIDXGIOutput1;
			hr = Marshal.QueryInterface(outputPtr, ref iidOutput1, out output1);
			if (hr != 0 || output1 == IntPtr.Zero)
			{
				failStep = $"QI_Output1=0x{hr:X8}";
				return false;
			}

			// IDXGIOutput1::DuplicateOutput = slot 22 (IUnknown 3 + IDXGIObject 4 + IDXGIOutput 12 + IDXGIOutput1 第4个(index 3))
			nint* out1Vtbl = *(nint**)output1;
			var duplicateOutput = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)out1Vtbl[22];
			hr = duplicateOutput(output1, d3dDevice, &duplication);
			if (hr != 0 || duplication == IntPtr.Zero)
			{
				failStep = $"DuplicateOutput=0x{hr:X8}";
				return false;
			}

			// IDXGIOutputDuplication::GetDesc = slot 7 (IUnknown 3 + IDXGIObject 4)
			DxgiOutduplDesc duplDesc = default;
			nint* duplVtbl = *(nint**)duplication;
			var getDuplDesc = (delegate* unmanaged[Stdcall]<nint, DxgiOutduplDesc*, void>)duplVtbl[7];
			getDuplDesc(duplication, &duplDesc);

			int width = (int)duplDesc.ModeDesc.Width;
			int height = (int)duplDesc.ModeDesc.Height;
			if (width < 1 || height < 1 || width > 16384 || height > 16384)
			{
				failStep = $"BadSize={width}x{height}";
				return false;
			}

			D3D11Texture2dDesc texDesc = new D3D11Texture2dDesc
			{
				Width = (uint)width,
				Height = (uint)height,
				MipLevels = 1,
				ArraySize = 1,
				Format = DxgiFormatB8G8R8A8Unorm,
				SampleCount = 1,
				SampleQuality = 0,
				Usage = D3d11UsageStaging,
				BindFlags = 0,
				CpuAccessFlags = D3d11CpuAccessRead,
				MiscFlags = 0
			};

			// ID3D11Device::CreateTexture2D = slot 5
			nint* devVtbl = *(nint**)d3dDevice;
			var createTex2D = (delegate* unmanaged[Stdcall]<nint, D3D11Texture2dDesc*, nint, nint*, int>)devVtbl[5];
			hr = createTex2D(d3dDevice, &texDesc, IntPtr.Zero, &staging);
			if (hr != 0 || staging == IntPtr.Zero)
			{
				failStep = $"CreateTexture2D=0x{hr:X8}";
				return false;
			}

			wicEncoder = new WicJpegEncoder();
			duplicator = new DxgiDesktopDuplicator(d3dDevice, d3dContext, duplication, staging, wicEncoder, width, height, adapterDesc);
			d3dDevice = IntPtr.Zero;
			d3dContext = IntPtr.Zero;
			duplication = IntPtr.Zero;
			staging = IntPtr.Zero;
			wicEncoder = null;
			return true;
		}
		finally
		{
			if (output1 != IntPtr.Zero) Marshal.Release(output1);
			wicEncoder?.Dispose();
			if (staging != IntPtr.Zero) Marshal.Release(staging);
			if (duplication != IntPtr.Zero) Marshal.Release(duplication);
			if (d3dContext != IntPtr.Zero) Marshal.Release(d3dContext);
			if (d3dDevice != IntPtr.Zero) Marshal.Release(d3dDevice);
		}
	}

	public CaptureOutcome CaptureNext(
		long sequence,
		long capturedAtUtcTicks,
		int quality,
		double scale,
		bool forceFullFrame,
		bool allowPatchFrame,
		int acquireTimeoutMs,
		out RemoteVideoFrame? fullFrame,
		out RemoteVideoPatchFrame? patchFrame)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		fullFrame = null;
		patchFrame = null;

		nint* duplVtbl = *(nint**)_duplication;
		// IDXGIOutputDuplication::AcquireNextFrame = slot 8
		var acquireNextFrame = (delegate* unmanaged[Stdcall]<nint, uint, DxgiOutduplFrameInfo*, nint*, int>)duplVtbl[8];
		// IDXGIOutputDuplication::ReleaseFrame = slot 14
		var releaseFrame = (delegate* unmanaged[Stdcall]<nint, int>)duplVtbl[14];

		uint timeoutMs = (!_hasSentFullFrame || forceFullFrame)
			? 16u
			: (uint)Math.Clamp(acquireTimeoutMs, 0, 32);
		DxgiOutduplFrameInfo frameInfo = default;
		nint desktopResource = IntPtr.Zero;
		int hr = acquireNextFrame(_duplication, timeoutMs, &frameInfo, &desktopResource);

		if (hr == DxgiErrorWaitTimeout)
		{
			return CaptureOutcome.NoChange;
		}
		if (hr == DxgiErrorAccessLost)
		{
			return CaptureOutcome.AccessLost;
		}
		if (hr != 0 || desktopResource == IntPtr.Zero)
		{
			return CaptureOutcome.Unavailable;
		}

		bool frameReleased = false;
		nint desktopTex = IntPtr.Zero;
		try
		{
			if (!forceFullFrame && _hasSentFullFrame && frameInfo.AccumulatedFrames == 0)
			{
				return CaptureOutcome.NoChange;
			}

			Guid iidTex2D = GpuAdapterDetector.IidID3D11Texture2D;
			hr = Marshal.QueryInterface(desktopResource, ref iidTex2D, out desktopTex);
			if (hr != 0 || desktopTex == IntPtr.Zero)
			{
				return CaptureOutcome.Unavailable;
			}

			bool isScaled = scale < 0.999;
			int targetOutW = isScaled ? Math.Max(320, (int)Math.Round(Width * scale)) : Width;
			int targetOutH = isScaled ? Math.Max(240, (int)Math.Round(Height * scale)) : Height;
			bool outputResolutionChanged = _hasSentFullFrame && (_lastScaledOutW != targetOutW || _lastScaledOutH != targetOutH);
			bool mustSendSingleFullFrame = forceFullFrame || !_hasSentFullFrame || !allowPatchFrame || outputResolutionChanged;
			bool useParallelFullScreenStrips = false;
			List<WinRect>? dirtyRects = null;
			if (!mustSendSingleFullFrame)
			{
				if (isScaled)
				{
					// 缩放模式在保证每帧先有同分辨率全帧基线后，支持 4 核分带并行缩放编码
					useParallelFullScreenStrips = true;
				}
				else
				{
					dirtyRects = ReadMergedDirtyRects(duplVtbl, frameInfo.TotalMetadataBufferSize);
					if (dirtyRects == null || dirtyRects.Count == 0)
					{
						if (frameInfo.AccumulatedFrames == 0)
						{
							return CaptureOutcome.NoChange;
						}
						useParallelFullScreenStrips = true;
					}
					else
					{
						long dirtyArea = 0;
						foreach (WinRect r in dirtyRects)
						{
							dirtyArea += (long)(r.Right - r.Left) * (r.Bottom - r.Top);
						}
						if (dirtyArea > (long)Width * Height * 68 / 100 || dirtyRects.Count > 16)
						{
							useParallelFullScreenStrips = true;
						}
					}
				}
			}

			nint* ctxVtbl = *(nint**)_d3dContext;
			// ID3D11DeviceContext::Map = slot 14, Unmap = slot 15
			var mapResource = (delegate* unmanaged[Stdcall]<nint, nint, uint, int, uint, D3D11MappedSubresource*, int>)ctxVtbl[14];
			var unmapResource = (delegate* unmanaged[Stdcall]<nint, nint, uint, void>)ctxVtbl[15];

			if (mustSendSingleFullFrame || useParallelFullScreenStrips)
			{
				// ID3D11DeviceContext::CopyResource = slot 47
				var copyResource = (delegate* unmanaged[Stdcall]<nint, nint, nint, void>)ctxVtbl[47];
				copyResource(_d3dContext, _stagingTexture, desktopTex);
				// 拷贝进私有 Staging 纹理后立即释放桌面纹理与 DXGI 帧锁，避免编码期间阻塞下一帧 DWM 合成
				Marshal.Release(desktopTex);
				desktopTex = IntPtr.Zero;
				Marshal.Release(desktopResource);
				desktopResource = IntPtr.Zero;
				releaseFrame(_duplication);
				frameReleased = true;

				D3D11MappedSubresource mapped = default;
				hr = mapResource(_d3dContext, _stagingTexture, 0, D3d11MapRead, 0, &mapped);
				if (hr != 0 || mapped.pData == IntPtr.Zero)
				{
					return CaptureOutcome.Unavailable;
				}
				try
				{
					if (useParallelFullScreenStrips)
					{
						if (isScaled)
						{
							List<VideoPatchRect> scaledStrips = _wicEncoder.EncodeScaledStripsParallel(mapped.pData, (int)mapped.RowPitch, Width, Height, scale, quality, out int sOutW, out int sOutH);
							_lastScaledOutW = sOutW;
							_lastScaledOutH = sOutH;
							patchFrame = new RemoteVideoPatchFrame(sequence, capturedAtUtcTicks, sOutW, sOutH, scaledStrips);
							return CaptureOutcome.PatchFrame;
						}
						List<VideoPatchRect> stripPatches = _wicEncoder.EncodeFullScreenStripsParallel(mapped.pData, (int)mapped.RowPitch, Width, Height, quality);
						_lastScaledOutW = Width;
						_lastScaledOutH = Height;
						patchFrame = new RemoteVideoPatchFrame(sequence, capturedAtUtcTicks, Width, Height, stripPatches);
						return CaptureOutcome.PatchFrame;
					}
					byte[] jpeg = _wicEncoder.EncodeScaledRegion(mapped.pData, (int)mapped.RowPitch, Width, Height, scale, quality, out int outW, out int outH);
					_hasSentFullFrame = true;
					_lastScaledOutW = outW;
					_lastScaledOutH = outH;
					fullFrame = new RemoteVideoFrame(sequence, capturedAtUtcTicks, outW, outH, jpeg);
					return CaptureOutcome.FullFrame;
				}
				finally
				{
					unmapResource(_d3dContext, _stagingTexture, 0);
				}
			}
			else
			{
				List<(int X, int Y, int Width, int Height)> validRects = new List<(int, int, int, int)>(dirtyRects!.Count);
				foreach (WinRect r in dirtyRects!)
				{
					int rw = r.Right - r.Left;
					int rh = r.Bottom - r.Top;
					if (rw > 0 && rh > 0)
					{
						validRects.Add((r.Left, r.Top, rw, rh));
					}
				}
				if (validRects.Count == 0)
				{
					return CaptureOutcome.NoChange;
				}

				// ID3D11DeviceContext::CopySubresourceRegion = slot 46
				var copySubresourceRegion = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)ctxVtbl[46];
				foreach ((int rx, int ry, int rw, int rh) in validRects)
				{
					D3D11Box box = new D3D11Box
					{
						Left = (uint)rx,
						Top = (uint)ry,
						Front = 0,
						Right = (uint)(rx + rw),
						Bottom = (uint)(ry + rh),
						Back = 1
					};
					copySubresourceRegion(_d3dContext, _stagingTexture, 0, (uint)rx, (uint)ry, 0, desktopTex, 0, &box);
				}

				Marshal.Release(desktopTex);
				desktopTex = IntPtr.Zero;
				Marshal.Release(desktopResource);
				desktopResource = IntPtr.Zero;
				releaseFrame(_duplication);
				frameReleased = true;

				D3D11MappedSubresource mapped = default;
				hr = mapResource(_d3dContext, _stagingTexture, 0, D3d11MapRead, 0, &mapped);
				if (hr != 0 || mapped.pData == IntPtr.Zero)
				{
					return CaptureOutcome.Unavailable;
				}
				try
				{
					List<VideoPatchRect> patches = _wicEncoder.EncodeRegionsBatch(mapped.pData, (int)mapped.RowPitch, validRects, quality);
					patchFrame = new RemoteVideoPatchFrame(sequence, capturedAtUtcTicks, Width, Height, patches);
					return CaptureOutcome.PatchFrame;
				}
				finally
				{
					unmapResource(_d3dContext, _stagingTexture, 0);
				}
			}
		}
		finally
		{
			if (desktopTex != IntPtr.Zero)
			{
				Marshal.Release(desktopTex);
			}
			if (desktopResource != IntPtr.Zero)
			{
				Marshal.Release(desktopResource);
			}
			if (!frameReleased)
			{
				releaseFrame(_duplication);
			}
		}
	}

	private List<WinRect>? ReadMergedDirtyRects(nint* duplVtbl, uint totalMetadataBytes)
	{
		if (totalMetadataBytes == 0)
		{
			return null;
		}
		if (_metadataBuffer.Length < totalMetadataBytes)
		{
			_metadataBuffer = new byte[Math.Max((int)totalMetadataBytes, _metadataBuffer.Length * 2)];
		}

		// IDXGIOutputDuplication::GetFrameDirtyRects = slot 9
		// IDXGIOutputDuplication::GetFrameMoveRects = slot 10
		var getDirtyRects = (delegate* unmanaged[Stdcall]<nint, uint, nint, uint*, int>)duplVtbl[9];
		var getMoveRects = (delegate* unmanaged[Stdcall]<nint, uint, nint, uint*, int>)duplVtbl[10];

		List<WinRect> rects = new List<WinRect>(16);
		fixed (byte* pBuf = _metadataBuffer)
		{
			uint moveBytesReq = 0;
			int hrMove = getMoveRects(_duplication, (uint)_metadataBuffer.Length, (nint)pBuf, &moveBytesReq);
			if (hrMove == 0 && moveBytesReq > 0)
			{
				int moveCount = (int)(moveBytesReq / sizeof(DxgiOutduplMoveRect));
				DxgiOutduplMoveRect* moves = (DxgiOutduplMoveRect*)pBuf;
				for (int i = 0; i < moveCount; i++)
				{
					AddClampedRect(rects, moves[i].DestinationRect);
				}
			}

			uint dirtyBytesReq = 0;
			int hrDirty = getDirtyRects(_duplication, (uint)_metadataBuffer.Length, (nint)pBuf, &dirtyBytesReq);
			if (hrDirty == 0 && dirtyBytesReq > 0)
			{
				int dirtyCount = (int)(dirtyBytesReq / sizeof(WinRect));
				WinRect* dirty = (WinRect*)pBuf;
				for (int i = 0; i < dirtyCount; i++)
				{
					AddClampedRect(rects, dirty[i]);
				}
			}
		}

		return MergeOverlappingRects(rects);
	}

	private void AddClampedRect(List<WinRect> list, WinRect rect)
	{
		int l = Math.Clamp(rect.Left, 0, Width);
		int t = Math.Clamp(rect.Top, 0, Height);
		int r = Math.Clamp(rect.Right, 0, Width);
		int b = Math.Clamp(rect.Bottom, 0, Height);
		if (r > l && b > t)
		{
			list.Add(new WinRect { Left = l, Top = t, Right = r, Bottom = b });
		}
	}

	private static List<WinRect> MergeOverlappingRects(List<WinRect> input)
	{
		if (input.Count <= 1)
		{
			return input;
		}
		List<WinRect> result = new List<WinRect>(input.Count);
		foreach (WinRect rect in input)
		{
			WinRect current = rect;
			bool merged = true;
			while (merged)
			{
				merged = false;
				for (int i = 0; i < result.Count; i++)
				{
					WinRect existing = result[i];
					if (IntersectsOrClose(current, existing))
					{
						current = new WinRect
						{
							Left = Math.Min(current.Left, existing.Left),
							Top = Math.Min(current.Top, existing.Top),
							Right = Math.Max(current.Right, existing.Right),
							Bottom = Math.Max(current.Bottom, existing.Bottom)
						};
						result.RemoveAt(i);
						merged = true;
						break;
					}
				}
			}
			result.Add(current);
		}
		return result;
	}

	private static bool IntersectsOrClose(WinRect a, WinRect b)
	{
		const int pad = 16;
		return a.Left <= b.Right + pad && a.Right + pad >= b.Left && a.Top <= b.Bottom + pad && a.Bottom + pad >= b.Top;
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		_wicEncoder.Dispose();
		if (_stagingTexture != IntPtr.Zero) { Marshal.Release(_stagingTexture); _stagingTexture = IntPtr.Zero; }
		if (_duplication != IntPtr.Zero) { Marshal.Release(_duplication); _duplication = IntPtr.Zero; }
		if (_d3dContext != IntPtr.Zero) { Marshal.Release(_d3dContext); _d3dContext = IntPtr.Zero; }
		if (_d3dDevice != IntPtr.Zero) { Marshal.Release(_d3dDevice); _d3dDevice = IntPtr.Zero; }
	}

	[DllImport("d3d11.dll")]
	private static extern int D3D11CreateDevice(
		nint pAdapter,
		int driverType,
		nint software,
		uint flags,
		int* pFeatureLevels,
		int featureLevels,
		uint sdkVersion,
		out nint ppDevice,
		out int pFeatureLevel,
		out nint ppImmediateContext);
}
