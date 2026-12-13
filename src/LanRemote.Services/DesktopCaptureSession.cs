using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Forms;
using LanRemote.Models;

namespace LanRemote.Services;

/// <summary>
/// 高性能桌面采集会话：
/// 1. 自动识别硬件 GPU，优先使用 DXGI Desktop Duplication (D3D11) 显存直采 + 脏矩形增量编码 + WIC 高速 JPEG；
/// 2. 当 DXGI 暂不可用（如安全桌面/锁屏/RDP会话）时自动无缝降级到复用缓冲区 + SIMD 局部差异检测 + WIC 编码，并在恢复后自动切回 DXGI。
/// </summary>
internal sealed unsafe class DesktopCaptureSession : IDisposable
{
	internal readonly record struct CaptureOutput(RemoteVideoFrame? FullFrame, RemoteVideoPatchFrame? PatchFrame);

	private static readonly TimeSpan KeepAliveFrameInterval = TimeSpan.FromSeconds(8L);
	private static readonly TimeSpan DxgiRetryInterval = TimeSpan.FromSeconds(8L);

	private readonly RemoteScreenInfo _screen;
	private readonly WicJpegEncoder _wicEncoder = new WicJpegEncoder();

	private DxgiDesktopDuplicator? _dxgi;
	private long _lastDxgiRetryTimestamp;

	private Bitmap? _gdiBitmap;
	private byte[]? _previousFrameBytes;
	private int _previousWidth;
	private int _previousHeight;
	private int _lastScaledOutW;
	private int _lastScaledOutH;
	private long _lastFrameSentTimestamp;

	private int _quality = 92;
	private double _scale = 1.0;
	private double _userScaleCap = 1.0;
	private int _baseQuality = 92;
	private int _minQuality = 78;
	private int _userMaxWidth = 1920;
	private int _userMaxHeight = 1080;
	private int _slowWriteCount;
	private int _fastWriteCount;
	private bool _disposed;

	public bool IsBlack { get; private set; }
	public bool HasHardwareGpu { get; }
	public string? HardwareGpuName { get; }
	public bool IsUsingDxgiGpu => _dxgi != null;
	public double LastWriteMilliseconds { get; private set; }

	/// <summary>
	/// 更新控制端选择的目标分辨率上限与画质基准，并在缩放比变化时重置软件基线。
	/// </summary>
	public bool UpdateUserProfile(int maxWidth, int maxHeight, int preferredQuality)
	{
		int clampedW = Math.Clamp(maxWidth, 640, 7680);
		int clampedH = Math.Clamp(maxHeight, 480, 4320);
		int clampedQ = Math.Clamp(preferredQuality, 75, 96);
		double newCap = Math.Min(1.0, Math.Min((double)clampedW / Math.Max(1, _screen.Width), (double)clampedH / Math.Max(1, _screen.Height)));

		bool changed = _userMaxWidth != clampedW || _userMaxHeight != clampedH || Math.Abs(_userScaleCap - newCap) > 0.001 || _baseQuality != clampedQ;
		_userMaxWidth = clampedW;
		_userMaxHeight = clampedH;
		_userScaleCap = newCap;
		_baseQuality = clampedQ;
		_minQuality = Math.Clamp(clampedQ - 14, 72, 90);
		_quality = clampedQ;
		_scale = newCap;
		_slowWriteCount = 0;
		_fastWriteCount = 0;
		if (changed)
		{
			_previousWidth = 0;
			_previousHeight = 0;
		}
		return changed;
	}

	public DesktopCaptureSession(RemoteScreenInfo screen)
	{
		_screen = screen;
		UpdateUserProfile(1920, 1080, 92);
		GpuAdapterDetector.GpuAdapterInfo? primaryGpu = GpuAdapterDetector.DetectPrimaryGpu();
		if (primaryGpu != null)
		{
			HasHardwareGpu = true;
			HardwareGpuName = primaryGpu.Description;
		}
		TryInitDxgi();
	}

	private void TryInitDxgi()
	{
		if (!HasHardwareGpu || _dxgi != null)
		{
			return;
		}
		_lastDxgiRetryTimestamp = Stopwatch.GetTimestamp();
		if (DxgiDesktopDuplicator.TryCreateForMonitor(_screen.DeviceName, out DxgiDesktopDuplicator? dupl, out string? _))
		{
			_dxgi = dupl;
			// 切入 DXGI 时重置软件基线，确保切出时能立刻对齐全屏
			_previousWidth = 0;
			_previousHeight = 0;
		}
	}

	public CaptureOutput CaptureAdaptive(long sequence, long capturedAtUtcTicks, bool allowPatchFrame, bool forceFullRebuild = false, int acquireTimeoutMs = 8)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		if (forceFullRebuild)
		{
			_lastFrameSentTimestamp = 0L;
			_previousWidth = 0;
			_previousHeight = 0;
			_lastScaledOutW = 0;
			_lastScaledOutH = 0;
		}

		if (_dxgi != null)
		{
			long now = Stopwatch.GetTimestamp();
			bool forceFull = forceFullRebuild || _lastFrameSentTimestamp == 0L;
			var outcome = _dxgi.CaptureNext(
				sequence,
				capturedAtUtcTicks,
				_quality,
				_scale,
				forceFullFrame: forceFull,
				allowPatchFrame: allowPatchFrame,
				acquireTimeoutMs: acquireTimeoutMs,
				out RemoteVideoFrame? fullFrame,
				out RemoteVideoPatchFrame? patchFrame);

			if (outcome == DxgiDesktopDuplicator.CaptureOutcome.NoChange)
			{
				IsBlack = false;
				// 首次连接若目标桌面完全静止，DXGI 可能返回 NoChange；此时降级抓一张初始全屏帧避免控制端长时间黑屏等待
				if (_lastFrameSentTimestamp == 0L)
				{
					return CaptureGdiFastSimd(sequence, capturedAtUtcTicks, allowPatchFrame: false);
				}
				return default;
			}
			if (outcome == DxgiDesktopDuplicator.CaptureOutcome.FullFrame && fullFrame != null)
			{
				IsBlack = false;
				_lastFrameSentTimestamp = now;
				return new CaptureOutput(fullFrame, null);
			}
			if (outcome == DxgiDesktopDuplicator.CaptureOutcome.PatchFrame && patchFrame != null)
			{
				IsBlack = false;
				_lastFrameSentTimestamp = now;
				return new CaptureOutput(null, patchFrame);
			}

			// AccessLost 或不可用：释放并尝试重建或降级回 GDI+SIMD
			_dxgi.Dispose();
			_dxgi = null;
			_lastDxgiRetryTimestamp = now;
		}
		else if (HasHardwareGpu && Stopwatch.GetElapsedTime(_lastDxgiRetryTimestamp) >= DxgiRetryInterval)
		{
			TryInitDxgi();
			if (_dxgi != null)
			{
				var outcome = _dxgi.CaptureNext(
					sequence,
					capturedAtUtcTicks,
					_quality,
					_scale,
					forceFullFrame: true,
					allowPatchFrame: false,
					acquireTimeoutMs: 16,
					out RemoteVideoFrame? fullFrame,
					out _);
				if (outcome == DxgiDesktopDuplicator.CaptureOutcome.FullFrame && fullFrame != null)
				{
					IsBlack = false;
					_lastFrameSentTimestamp = Stopwatch.GetTimestamp();
					return new CaptureOutput(fullFrame, null);
				}
			}
		}

		return CaptureGdiFastSimd(sequence, capturedAtUtcTicks, allowPatchFrame);
	}

	public RemoteVideoFrame? Capture(long sequence, long capturedAtUtcTicks)
	{
		return CaptureAdaptive(sequence, capturedAtUtcTicks, allowPatchFrame: false).FullFrame;
	}

	private CaptureOutput CaptureGdiFastSimd(long sequence, long capturedAtUtcTicks, bool allowPatchFrame)
	{
		Rectangle bounds = (Screen.AllScreens.FirstOrDefault((Screen item) => item.DeviceName.Equals(_screen.DeviceName, StringComparison.OrdinalIgnoreCase))
			?? Screen.PrimaryScreen
			?? throw new InvalidOperationException("远程显示器已断开。")).Bounds;
		int width = bounds.Width;
		int height = bounds.Height;
		if (width < 1 || width > 16384 || height < 1 || height > 16384)
		{
			throw new InvalidOperationException("远程显示器分辨率超出支持范围。");
		}

		if (_gdiBitmap == null || _gdiBitmap.Width != width || _gdiBitmap.Height != height)
		{
			_gdiBitmap?.Dispose();
			_gdiBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
			_previousWidth = 0;
			_previousHeight = 0;
		}

		using (Graphics graphics = Graphics.FromImage(_gdiBitmap))
		{
			graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
		}

		Rectangle rect = new Rectangle(0, 0, width, height);
		BitmapData bmpData = _gdiBitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
		try
		{
			IsBlack = CheckIsBlack(bmpData, width, height);
			int rowBytes = width * 4;
			int totalBytes = checked(rowBytes * height);
			long now = Stopwatch.GetTimestamp();
			bool keepAliveDue = _lastFrameSentTimestamp == 0L || Stopwatch.GetElapsedTime(_lastFrameSentTimestamp, now) >= KeepAliveFrameInterval;
			bool sizeChanged = _previousWidth != width || _previousHeight != height || _previousFrameBytes == null || _previousFrameBytes.Length != totalBytes;

			if (sizeChanged)
			{
				_previousFrameBytes = new byte[totalBytes];
				CopyPixelsToBuffer(bmpData, _previousFrameBytes, rowBytes, height);
				byte[] jpeg = _wicEncoder.EncodeScaledRegion(bmpData.Scan0, bmpData.Stride, width, height, _scale, _quality, out int outW, out int outH);
				_previousWidth = width;
				_previousHeight = height;
				_lastScaledOutW = outW;
				_lastScaledOutH = outH;
				_lastFrameSentTimestamp = now;
				return new CaptureOutput(new RemoteVideoFrame(sequence, capturedAtUtcTicks, outW, outH, jpeg), null);
			}

			// SIMD 快速对比按 64px 条带检测变化矩形
			List<Rectangle>? dirtyBands = DetectDirtyBandsSimd(bmpData, _previousFrameBytes!, width, height, rowBytes);
			if (dirtyBands == null || dirtyBands.Count == 0)
			{
				if (!keepAliveDue)
				{
					return default;
				}
				byte[] jpeg = _wicEncoder.EncodeScaledRegion(bmpData.Scan0, bmpData.Stride, width, height, _scale, _quality, out int outW, out int outH);
				_lastScaledOutW = outW;
				_lastScaledOutH = outH;
				_lastFrameSentTimestamp = now;
				return new CaptureOutput(new RemoteVideoFrame(sequence, capturedAtUtcTicks, outW, outH, jpeg), null);
			}

			// 将变化的行更新进基线缓冲
			UpdateBaselineBands(bmpData, _previousFrameBytes!, dirtyBands, rowBytes);

			long dirtyArea = 0;
			foreach (Rectangle r in dirtyBands)
			{
				dirtyArea += (long)r.Width * r.Height;
			}

			if (!allowPatchFrame)
			{
				byte[] jpeg = _wicEncoder.EncodeScaledRegion(bmpData.Scan0, bmpData.Stride, width, height, _scale, _quality, out int outW, out int outH);
				_lastScaledOutW = outW;
				_lastScaledOutH = outH;
				_lastFrameSentTimestamp = now;
				return new CaptureOutput(new RemoteVideoFrame(sequence, capturedAtUtcTicks, outW, outH, jpeg), null);
			}

			if (_scale < 0.999)
			{
				int expectedOutW = Math.Max(320, (int)Math.Round(width * _scale));
				int expectedOutH = Math.Max(240, (int)Math.Round(height * _scale));
				if (_lastScaledOutW != expectedOutW || _lastScaledOutH != expectedOutH)
				{
					byte[] jpeg = _wicEncoder.EncodeScaledRegion(bmpData.Scan0, bmpData.Stride, width, height, _scale, _quality, out int outW, out int outH);
					_lastScaledOutW = outW;
					_lastScaledOutH = outH;
					_lastFrameSentTimestamp = now;
					return new CaptureOutput(new RemoteVideoFrame(sequence, capturedAtUtcTicks, outW, outH, jpeg), null);
				}
				List<VideoPatchRect> scaledStrips = _wicEncoder.EncodeScaledStripsParallel(bmpData.Scan0, bmpData.Stride, width, height, _scale, _quality, out int sOutW, out int sOutH);
				_lastScaledOutW = sOutW;
				_lastScaledOutH = sOutH;
				_lastFrameSentTimestamp = now;
				return new CaptureOutput(null, new RemoteVideoPatchFrame(sequence, capturedAtUtcTicks, sOutW, sOutH, scaledStrips));
			}

			if (_lastScaledOutW != width || _lastScaledOutH != height)
			{
				byte[] jpeg = _wicEncoder.EncodeScaledRegion(bmpData.Scan0, bmpData.Stride, width, height, 1.0, _quality, out int outW, out int outH);
				_lastScaledOutW = outW;
				_lastScaledOutH = outH;
				_lastFrameSentTimestamp = now;
				return new CaptureOutput(new RemoteVideoFrame(sequence, capturedAtUtcTicks, outW, outH, jpeg), null);
			}

			// 大面积变动时用 4 核分带并行编码，避免卡死全屏帧率
			if (dirtyBands.Count > 10 || dirtyArea > (long)width * height * 65 / 100)
			{
				List<VideoPatchRect> stripPatches = _wicEncoder.EncodeFullScreenStripsParallel(bmpData.Scan0, bmpData.Stride, width, height, _quality);
				_lastFrameSentTimestamp = now;
				return new CaptureOutput(null, new RemoteVideoPatchFrame(sequence, capturedAtUtcTicks, width, height, stripPatches));
			}

			List<(int X, int Y, int Width, int Height)> patchRegions = new List<(int, int, int, int)>(dirtyBands.Count);
			foreach (Rectangle r in dirtyBands)
			{
				patchRegions.Add((r.X, r.Y, r.Width, r.Height));
			}
			List<VideoPatchRect> patches = _wicEncoder.EncodeRegionsBatch(bmpData.Scan0, bmpData.Stride, patchRegions, _quality);
			_lastFrameSentTimestamp = now;
			return new CaptureOutput(null, new RemoteVideoPatchFrame(sequence, capturedAtUtcTicks, width, height, patches));
		}
		finally
		{
			_gdiBitmap.UnlockBits(bmpData);
		}
	}

	public void ReportWriteDuration(TimeSpan duration, double targetFrameIntervalMs = 16.666666666666668)
	{
		LastWriteMilliseconds = duration.TotalMilliseconds;
		// 根据当前选定帧率预算动态微调画质，尽量通过控制单帧体积来守住 60~120 FPS 流畅度
		double slowThresholdMs = Math.Clamp(targetFrameIntervalMs * 1.25, 10.5, 36.0);
		double fastThresholdMs = Math.Clamp(targetFrameIntervalMs * 0.65, 5.0, 14.0);
		if (duration.TotalMilliseconds > slowThresholdMs)
		{
			_slowWriteCount++;
			_fastWriteCount = 0;
			if (_slowWriteCount >= 3)
			{
				if (_quality > _minQuality)
				{
					_quality = Math.Max(_minQuality, _quality - 4);
				}
				else if (_scale > Math.Min(_userScaleCap, Math.Min(1920.0 / Math.Max(1, _screen.Width), 1080.0 / Math.Max(1, _screen.Height))) + 0.01)
				{
					// 仅当当前分辨率高于 1080p 且持续严重拥塞时才温和向 1080p 退让
					double floor1080 = Math.Min(_userScaleCap, Math.Min(1920.0 / Math.Max(1, _screen.Width), 1080.0 / Math.Max(1, _screen.Height)));
					_scale = Math.Max(floor1080, _scale - 0.12);
				}
				_slowWriteCount = 0;
			}
		}
		else if (duration.TotalMilliseconds < fastThresholdMs)
		{
			_fastWriteCount++;
			_slowWriteCount = 0;
			if (_fastWriteCount >= 20)
			{
				if (_scale < _userScaleCap - 0.001)
				{
					_scale = Math.Min(_userScaleCap, _scale + 0.15);
				}
				else if (_quality < _baseQuality)
				{
					_quality = Math.Min(_baseQuality, _quality + 2);
				}
				_fastWriteCount = 0;
			}
		}
		else
		{
			_slowWriteCount = 0;
			_fastWriteCount = 0;
		}
	}

	private static bool CheckIsBlack(BitmapData data, int width, int height)
	{
		for (int i = 0; i < 9; i++)
		{
			uint* ptr = (uint*)IntPtr.Add(data.Scan0, (height - 1) * i / 8 * data.Stride);
			for (int j = 0; j < 13; j++)
			{
				if ((ptr[(width - 1) * j / 12] & 0xFFFFFFu) != 0)
				{
					return false;
				}
			}
		}
		return true;
	}

	private static void CopyPixelsToBuffer(BitmapData data, byte[] dest, int rowBytes, int height)
	{
		if (data.Stride == rowBytes)
		{
			Marshal.Copy(data.Scan0, dest, 0, rowBytes * height);
			return;
		}
		for (int y = 0; y < height; y++)
		{
			Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), dest, y * rowBytes, rowBytes);
		}
	}

	private static List<Rectangle>? DetectDirtyBandsSimd(BitmapData current, byte[] prev, int width, int height, int rowBytes)
	{
		const int bandHeight = 64;
		List<Rectangle>? bands = null;

		for (int bandY = 0; bandY < height; bandY += bandHeight)
		{
			int bandEndY = Math.Min(height, bandY + bandHeight);
			int minX = width;
			int maxX = -1;
			int firstY = bandEndY;
			int lastY = -1;

			for (int y = bandY; y < bandEndY; y++)
			{
				ReadOnlySpan<byte> curRow = new ReadOnlySpan<byte>((void*)IntPtr.Add(current.Scan0, y * current.Stride), rowBytes);
				ReadOnlySpan<byte> prevRow = prev.AsSpan(y * rowBytes, rowBytes);
				if (curRow.SequenceEqual(prevRow))
				{
					continue;
				}
				if (y < firstY) firstY = y;
				lastY = y;

				int diffFirst = curRow.CommonPrefixLength(prevRow);
				int curMinPixelX = diffFirst / 4;
				if (curMinPixelX < minX) minX = curMinPixelX;

				// 从右向左扫找到最右变化像素（步进 4 字节）
				int px = width - 1;
				uint* curU = (uint*)IntPtr.Add(current.Scan0, y * current.Stride);
				fixed (byte* pBase = prev)
				{
					uint* prevU = (uint*)(pBase + y * rowBytes);
					while (px > curMinPixelX && curU[px] == prevU[px])
					{
						px--;
					}
				}
				if (px + 1 > maxX) maxX = px + 1;
			}

			if (lastY >= firstY && maxX > minX)
			{
				// 对齐到 8 像素边界以利于 JPEG MCU 编码效率
				int alignedX = Math.Max(0, (minX / 8) * 8);
				int alignedRight = Math.Min(width, ((maxX + 7) / 8) * 8);
				int alignedY = Math.Max(0, (firstY / 8) * 8);
				int alignedBottom = Math.Min(height, ((lastY + 1 + 7) / 8) * 8);
				Rectangle rect = new Rectangle(alignedX, alignedY, alignedRight - alignedX, alignedBottom - alignedY);
				bands ??= new List<Rectangle>(8);
				if (bands.Count > 0)
				{
					Rectangle last = bands[^1];
					if (rect.Top <= last.Bottom + 8 && Math.Abs(rect.Left - last.Left) <= 64 && Math.Abs(rect.Right - last.Right) <= 64)
					{
						bands[^1] = Rectangle.Union(last, rect);
						continue;
					}
				}
				bands.Add(rect);
			}
		}

		return bands;
	}

	private static void UpdateBaselineBands(BitmapData current, byte[] prev, List<Rectangle> bands, int rowBytes)
	{
		foreach (Rectangle r in bands)
		{
			int byteOffsetX = r.X * 4;
			int copyBytes = r.Width * 4;
			for (int y = r.Top; y < r.Bottom; y++)
			{
				Marshal.Copy(IntPtr.Add(current.Scan0, y * current.Stride + byteOffsetX), prev, y * rowBytes + byteOffsetX, copyBytes);
			}
		}
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		_dxgi?.Dispose();
		_dxgi = null;
		_gdiBitmap?.Dispose();
		_gdiBitmap = null;
		_wicEncoder.Dispose();
		if (_previousFrameBytes != null)
		{
			CryptographicOperations.ZeroMemory(_previousFrameBytes);
			_previousFrameBytes = null;
		}
	}
}
