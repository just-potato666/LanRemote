using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using LanRemote.Models;

namespace LanRemote.Services;

/// <summary>
/// 被控端 WASAPI Loopback 低延迟系统音频采集器。
/// 采集默认或正在发声的活跃输出设备系统声音，实时下混重采样并量化为 48kHz 立体声 16-bit PCM（每帧 10ms / 1920 字节），
/// 内置静音抑制（DTX）、多输出设备发声追踪切换以及硬件缓冲周期兼容回退。
/// </summary>
internal sealed class WasapiLoopbackCapture : IDisposable
{
	public const int OutputSampleRate = 48000;

	public const int OutputChannels = 2;

	public const int OutputBitsPerSample = 16;

	public const int FrameSamplesPerChannel = 480; // 10ms @ 48kHz

	private const int FramePcmBytes = FrameSamplesPerChannel * OutputChannels * 2;

	private const float ActiveEndpointPeakThreshold = 0.0005f;

	private readonly Action<RemoteAudioFrame> _onFrame;

	private readonly Action<string?>? _onStatusChanged;

	private readonly CancellationTokenSource _stop = new CancellationTokenSource();

	private readonly Thread _thread;

	private long _sequence;

	private bool _disposed;

	private string? _lastReportedStatus;

	private long _lastDiagLogTicks;

	public WasapiLoopbackCapture(Action<RemoteAudioFrame> onFrame, Action<string?>? onStatusChanged = null)
	{
		_onFrame = onFrame ?? throw new ArgumentNullException(nameof(onFrame));
		_onStatusChanged = onStatusChanged;
		_thread = new Thread(CaptureThreadLoop)
		{
			IsBackground = true,
			Name = "LanRemote-WasapiLoopback",
			Priority = ThreadPriority.AboveNormal
		};
		_thread.SetApartmentState(ApartmentState.MTA);
		_thread.Start();
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		_stop.Cancel();
		if (_thread.Join(2000))
		{
			_stop.Dispose();
		}
	}

	private void ReportStatus(string? status)
	{
		if (string.Equals(_lastReportedStatus, status, StringComparison.Ordinal))
		{
			return;
		}
		_lastReportedStatus = status;
		try
		{
			_onStatusChanged?.Invoke(status);
		}
		catch
		{
		}
	}

	private void LogDiagnosticRateLimited(Exception ex)
	{
		long now = Environment.TickCount64;
		if (now - _lastDiagLogTicks < 30_000)
		{
			return;
		}
		_lastDiagLogTicks = now;
		PairingDiagnosticLog.Write("wasapi-loopback", null, ex);
	}

	private void CaptureThreadLoop()
	{
		uint mmTaskIndex = 0;
		nint mmHandle = CoreAudioInterop.AvSetMmThreadCharacteristicsW("Pro Audio", out mmTaskIndex);
		bool timerSet = CoreAudioInterop.timeBeginPeriod(1) == 0;
		string? preferredEndpointId = null;
		try
		{
			while (!_stop.IsCancellationRequested)
			{
				try
				{
					preferredEndpointId = RunSingleDeviceSession(preferredEndpointId, _stop.Token);
				}
				catch (OperationCanceledException) when (_stop.IsCancellationRequested)
				{
					break;
				}
				catch (Exception ex)
				{
					LogDiagnosticRateLimited(ex);
					ReportStatus("远程声音采集初始化异常，正在自动重试。");
					preferredEndpointId = null;
					if (_stop.Token.WaitHandle.WaitOne(500))
					{
						break;
					}
				}
			}
		}
		finally
		{
			if (timerSet)
			{
				CoreAudioInterop.timeEndPeriod(1);
			}
			if (mmHandle != IntPtr.Zero)
			{
				CoreAudioInterop.AvRevertMmThreadCharacteristics(mmHandle);
			}
		}
	}

	private unsafe string? RunSingleDeviceSession(string? preferredEndpointId, CancellationToken token)
	{
		CoreAudioInterop.IMMDeviceEnumerator? enumerator = null;
		CoreAudioInterop.IMMDevice? device = null;
		CoreAudioInterop.IAudioClient? audioClient = null;
		CoreAudioInterop.IAudioCaptureClient? captureClient = null;
		nint mixFormatPtr = IntPtr.Zero;
		bool started = false;
		string? nextPreferredEndpointId = null;

		try
		{
			enumerator = CoreAudioInterop.CreateEnumerator();
			string? consoleDefaultId = CoreAudioInterop.TryGetDefaultEndpointId(enumerator, CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.ERole.eConsole);
			string? activeEndpointId = SelectTargetEndpoint(enumerator, preferredEndpointId, out device);
			if (device == null || string.IsNullOrWhiteSpace(activeEndpointId))
			{
				ReportStatus("目标电脑当前没有可用的音频输出设备。");
				EmitSilentHeartbeatIfDue();
				token.WaitHandle.WaitOne(800);
				return null;
			}

			if (!TryInitializeLoopbackClient(device, out audioClient, out mixFormatPtr, out CoreAudioInterop.ParsedMixFormat? fmt, out int initHr) || audioClient == null || fmt == null)
			{
				if (initHr != 0)
				{
					Marshal.ThrowExceptionForHR(initHr);
				}
				token.WaitHandle.WaitOne(800);
				return null;
			}

			Guid iidCapture = CoreAudioInterop.IidIAudioCaptureClient;
			int hr = audioClient.GetService(ref iidCapture, out object captureObj);
			if (hr != 0)
			{
				Marshal.ThrowExceptionForHR(hr);
			}
			captureClient = (CoreAudioInterop.IAudioCaptureClient)captureObj;

			hr = audioClient.Start();
			if (hr != 0)
			{
				Marshal.ThrowExceptionForHR(hr);
			}
			started = true;
			ReportStatus(null);

			byte[] outFrameBuffer = new byte[FramePcmBytes];
			int outSamplePos = 0;
			double srcRatio = (double)fmt.SampleRate / OutputSampleRate;
			double srcPos = 0.0;
			float prevL = 0f;
			float prevR = 0f;
			bool hasPrev = false;

			int silentRunFrames = 0;
			long lastSilentNotifyTicks = Environment.TickCount64;
			long lastNonSilentTicks = Environment.TickCount64;
			long lastPacketReceivedTicks = Environment.TickCount64;
			long lastEndpointProbeTicks = Environment.TickCount64;
			float[] scratchStereo = Array.Empty<float>();

			while (!token.IsCancellationRequested)
			{
				hr = captureClient.GetNextPacketSize(out uint nextPacketFrames);
				if (hr == CoreAudioInterop.AudclntEDeviceInvalidated)
				{
					break;
				}
				if (hr != 0)
				{
					Marshal.ThrowExceptionForHR(hr);
				}

				if (nextPacketFrames == 0)
				{
					long now = Environment.TickCount64;
					if (outSamplePos > 0 && now - lastPacketReceivedTicks >= 25)
					{
						Array.Clear(outFrameBuffer, outSamplePos * 4, FramePcmBytes - outSamplePos * 4);
						outSamplePos = 0;
						FlushPcmFrame(outFrameBuffer, ref silentRunFrames, ref lastSilentNotifyTicks, ref lastNonSilentTicks);
					}
					if (now - lastSilentNotifyTicks >= 500)
					{
						lastSilentNotifyTicks = now;
						EmitFrame(isSilent: true, Array.Empty<byte>());
					}
					// 若当前采集设备持续无声超过 450ms，检查默认设备是否改变或是否有其它活跃输出设备正在发声
					if (now - lastNonSilentTicks >= 450 && now - lastEndpointProbeTicks >= 450)
					{
						lastEndpointProbeTicks = now;
						string? switchTarget = ProbeBetterActiveEndpoint(enumerator, activeEndpointId, ref consoleDefaultId);
						if (!string.IsNullOrWhiteSpace(switchTarget) && !string.Equals(switchTarget, activeEndpointId, StringComparison.OrdinalIgnoreCase))
						{
							nextPreferredEndpointId = switchTarget;
							break;
						}
					}
					if (token.WaitHandle.WaitOne(5))
					{
						break;
					}
					continue;
				}

				while (nextPacketFrames > 0 && !token.IsCancellationRequested)
				{
					hr = captureClient.GetBuffer(out nint dataPtr, out uint framesAvailable, out uint flags, out _, out _);
					if (hr == CoreAudioInterop.AudclntEDeviceInvalidated)
					{
						return nextPreferredEndpointId;
					}
					if (hr != 0)
					{
						Marshal.ThrowExceptionForHR(hr);
					}

					try
					{
						if (framesAvailable > 0)
						{
							lastPacketReceivedTicks = Environment.TickCount64;
							bool isFlagSilent = (flags & CoreAudioInterop.AudclntBufferFlagsSilent) != 0;
							if (isFlagSilent)
							{
								int expectedOut = (int)Math.Round(framesAvailable / srcRatio);
								EmitSilentZeroSamples(expectedOut, outFrameBuffer, ref outSamplePos, ref silentRunFrames, ref lastSilentNotifyTicks, ref lastNonSilentTicks);
								hasPrev = false;
							}
							else
							{
								int needed = checked((int)framesAvailable * 2);
								if (scratchStereo.Length < needed)
								{
									scratchStereo = new float[needed];
								}
								ExtractStereoFloat((byte*)dataPtr, (int)framesAvailable, fmt, scratchStereo);

								if (fmt.SampleRate == OutputSampleRate)
								{
									for (int i = 0; i < (int)framesAvailable; i++)
									{
										float l = scratchStereo[i * 2];
										float r = scratchStereo[i * 2 + 1];
										PushOutputStereoSample(l, r, outFrameBuffer, ref outSamplePos, ref silentRunFrames, ref lastSilentNotifyTicks, ref lastNonSilentTicks);
									}
									prevL = scratchStereo[((int)framesAvailable - 1) * 2];
									prevR = scratchStereo[((int)framesAvailable - 1) * 2 + 1];
									hasPrev = true;
								}
								else
								{
									double count = framesAvailable;
									while (srcPos < count)
									{
										int idx = (int)srcPos;
										double frac = srcPos - idx;
										float l0, r0, l1, r1;
										if (idx < 0 && hasPrev)
										{
											l0 = prevL;
											r0 = prevR;
											l1 = scratchStereo[0];
											r1 = scratchStereo[1];
											frac = 1.0 + srcPos;
										}
										else
										{
											int c0 = Math.Clamp(idx, 0, (int)framesAvailable - 1);
											int c1 = Math.Clamp(c0 + 1, 0, (int)framesAvailable - 1);
											l0 = scratchStereo[c0 * 2];
											r0 = scratchStereo[c0 * 2 + 1];
											l1 = scratchStereo[c1 * 2];
											r1 = scratchStereo[c1 * 2 + 1];
										}
										float l = (float)(l0 + (l1 - l0) * frac);
										float r = (float)(r0 + (r1 - r0) * frac);
										PushOutputStereoSample(l, r, outFrameBuffer, ref outSamplePos, ref silentRunFrames, ref lastSilentNotifyTicks, ref lastNonSilentTicks);
										srcPos += srcRatio;
									}
									srcPos -= count;
									prevL = scratchStereo[((int)framesAvailable - 1) * 2];
									prevR = scratchStereo[((int)framesAvailable - 1) * 2 + 1];
									hasPrev = true;
								}
							}
						}
					}
					finally
					{
						captureClient.ReleaseBuffer(framesAvailable);
					}

					hr = captureClient.GetNextPacketSize(out nextPacketFrames);
					if (hr == CoreAudioInterop.AudclntEDeviceInvalidated)
					{
						return nextPreferredEndpointId;
					}
					if (hr != 0)
					{
						Marshal.ThrowExceptionForHR(hr);
					}
				}
			}
		}
		finally
		{
			if (started && audioClient != null)
			{
				try
				{
					audioClient.Stop();
				}
				catch
				{
				}
			}
			if (mixFormatPtr != IntPtr.Zero)
			{
				Marshal.FreeCoTaskMem(mixFormatPtr);
			}
			if (captureClient != null)
			{
				Marshal.ReleaseComObject(captureClient);
			}
			if (audioClient != null)
			{
				Marshal.ReleaseComObject(audioClient);
			}
			if (device != null)
			{
				Marshal.ReleaseComObject(device);
			}
			if (enumerator != null)
			{
				Marshal.ReleaseComObject(enumerator);
			}
		}
		return nextPreferredEndpointId;
	}

	private void EmitSilentHeartbeatIfDue()
	{
		EmitFrame(isSilent: true, Array.Empty<byte>());
	}

	private static bool TryInitializeLoopbackClient(
		CoreAudioInterop.IMMDevice device,
		out CoreAudioInterop.IAudioClient? audioClient,
		out nint mixFormatPtr,
		out CoreAudioInterop.ParsedMixFormat? fmt,
		out int lastHr)
	{
		// 部分声卡/虚拟驱动在 Shared Loopback 模式下会拒绝非零 bufferDuration，若 20ms 失败则重建 IAudioClient 并以 0 重试
		long[] candidateDurations = new long[] { 200_000L, 0L };
		audioClient = null;
		mixFormatPtr = IntPtr.Zero;
		fmt = null;
		lastHr = 0;

		foreach (long duration in candidateDurations)
		{
			CoreAudioInterop.IAudioClient? candidate = null;
			nint candidateFmtPtr = IntPtr.Zero;
			try
			{
				Guid iidClient = CoreAudioInterop.IidIAudioClient;
				int hr = device.Activate(ref iidClient, CoreAudioInterop.ClsCtxAll, IntPtr.Zero, out object clientObj);
				if (hr != 0)
				{
					lastHr = hr;
					return false;
				}
				candidate = (CoreAudioInterop.IAudioClient)clientObj;
				hr = candidate.GetMixFormat(out candidateFmtPtr);
				if (hr != 0 || candidateFmtPtr == IntPtr.Zero)
				{
					lastHr = hr;
					Marshal.ReleaseComObject(candidate);
					return false;
				}
				CoreAudioInterop.ParsedMixFormat parsed = CoreAudioInterop.ParseMixFormat(candidateFmtPtr);
				if (parsed.SampleRate < 8000 || parsed.Channels < 1)
				{
					Marshal.FreeCoTaskMem(candidateFmtPtr);
					Marshal.ReleaseComObject(candidate);
					return false;
				}

				hr = candidate.Initialize(
					CoreAudioInterop.AudioClientShareMode.Shared,
					CoreAudioInterop.AudclntStreamFlagsLoopback,
					duration,
					0,
					candidateFmtPtr,
					IntPtr.Zero);
				if (hr == 0)
				{
					audioClient = candidate;
					mixFormatPtr = candidateFmtPtr;
					fmt = parsed;
					lastHr = 0;
					return true;
				}
				lastHr = hr;
			}
			catch
			{
			}

			if (candidateFmtPtr != IntPtr.Zero)
			{
				Marshal.FreeCoTaskMem(candidateFmtPtr);
			}
			if (candidate != null)
			{
				Marshal.ReleaseComObject(candidate);
			}
		}

		return false;
	}

	private static string? SelectTargetEndpoint(
		CoreAudioInterop.IMMDeviceEnumerator enumerator,
		string? preferredEndpointId,
		out CoreAudioInterop.IMMDevice? selectedDevice)
	{
		selectedDevice = null;
		string? consoleId = CoreAudioInterop.TryGetDefaultEndpointId(enumerator, CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.ERole.eConsole);
		string? multimediaId = CoreAudioInterop.TryGetDefaultEndpointId(enumerator, CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.ERole.eMultimedia);

		List<(string Id, float Peak)> activeEndpoints = EnumerateActiveRenderEndpoints(enumerator);
		if (activeEndpoints.Count == 0)
		{
			if (!string.IsNullOrWhiteSpace(consoleId) && enumerator.GetDevice(consoleId, out CoreAudioInterop.IMMDevice? fallbackDev) == 0 && fallbackDev != null)
			{
				selectedDevice = fallbackDev;
				return consoleId;
			}
			return null;
		}

		// 若指定了上次探测到正在发声的端点且仍活跃，直接优先使用
		if (!string.IsNullOrWhiteSpace(preferredEndpointId))
		{
			foreach ((string Id, float Peak) item in activeEndpoints)
			{
				if (string.Equals(item.Id, preferredEndpointId, StringComparison.OrdinalIgnoreCase))
				{
					if (enumerator.GetDevice(item.Id, out CoreAudioInterop.IMMDevice? dev) == 0 && dev != null)
					{
						selectedDevice = dev;
						return item.Id;
					}
				}
			}
		}

		// 若某个活跃输出设备当前有声音（优先默认设备，其次其他正在播放声音的声卡/耳机/HDMI）
		string? audibleFallbackId = null;
		float bestPeak = ActiveEndpointPeakThreshold;
		foreach ((string Id, float Peak) item in activeEndpoints)
		{
			if (item.Peak > ActiveEndpointPeakThreshold)
			{
				if (string.Equals(item.Id, consoleId, StringComparison.OrdinalIgnoreCase) || string.Equals(item.Id, multimediaId, StringComparison.OrdinalIgnoreCase))
				{
					audibleFallbackId = item.Id;
					break;
				}
				if (item.Peak > bestPeak)
				{
					bestPeak = item.Peak;
					audibleFallbackId = item.Id;
				}
			}
		}

		string chosenId = audibleFallbackId
			?? FindExistingId(activeEndpoints, consoleId)
			?? FindExistingId(activeEndpoints, multimediaId)
			?? activeEndpoints[0].Id;

		if (enumerator.GetDevice(chosenId, out CoreAudioInterop.IMMDevice? chosenDev) == 0 && chosenDev != null)
		{
			selectedDevice = chosenDev;
			return chosenId;
		}
		return null;
	}

	private static string? ProbeBetterActiveEndpoint(
		CoreAudioInterop.IMMDeviceEnumerator enumerator,
		string currentEndpointId,
		ref string? previousConsoleDefaultId)
	{
		string? newConsoleId = CoreAudioInterop.TryGetDefaultEndpointId(enumerator, CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.ERole.eConsole);
		if (!string.IsNullOrWhiteSpace(newConsoleId) && !string.Equals(newConsoleId, previousConsoleDefaultId, StringComparison.OrdinalIgnoreCase))
		{
			previousConsoleDefaultId = newConsoleId;
			if (!string.Equals(newConsoleId, currentEndpointId, StringComparison.OrdinalIgnoreCase))
			{
				return newConsoleId;
			}
		}

		List<(string Id, float Peak)> activeEndpoints = EnumerateActiveRenderEndpoints(enumerator);
		string? bestId = null;
		float bestPeak = ActiveEndpointPeakThreshold;
		foreach ((string Id, float Peak) item in activeEndpoints)
		{
			if (!string.Equals(item.Id, currentEndpointId, StringComparison.OrdinalIgnoreCase) && item.Peak > bestPeak)
			{
				bestPeak = item.Peak;
				bestId = item.Id;
			}
		}
		return bestId;
	}

	private static string? FindExistingId(List<(string Id, float Peak)> list, string? candidate)
	{
		if (string.IsNullOrWhiteSpace(candidate))
		{
			return null;
		}
		foreach ((string Id, float Peak) item in list)
		{
			if (string.Equals(item.Id, candidate, StringComparison.OrdinalIgnoreCase))
			{
				return item.Id;
			}
		}
		return null;
	}

	private static List<(string Id, float Peak)> EnumerateActiveRenderEndpoints(CoreAudioInterop.IMMDeviceEnumerator enumerator)
	{
		var results = new List<(string Id, float Peak)>();
		try
		{
			if (enumerator.EnumAudioEndpoints(CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.DeviceStateActive, out CoreAudioInterop.IMMDeviceCollection? collection) != 0 || collection == null)
			{
				return results;
			}
			try
			{
				if (collection.GetCount(out uint count) != 0)
				{
					return results;
				}
				for (uint i = 0; i < count; i++)
				{
					if (collection.Item(i, out CoreAudioInterop.IMMDevice? dev) != 0 || dev == null)
					{
						continue;
					}
					try
					{
						if (dev.GetId(out string id) == 0 && !string.IsNullOrWhiteSpace(id))
						{
							float peak = CoreAudioInterop.TryGetDevicePeakValue(dev);
							results.Add((id, peak));
						}
					}
					finally
					{
						Marshal.ReleaseComObject(dev);
					}
				}
			}
			finally
			{
				Marshal.ReleaseComObject(collection);
			}
		}
		catch
		{
		}
		return results;
	}

	private void PushOutputStereoSample(float l, float r, byte[] outFrameBuffer, ref int outSamplePos, ref int silentRunFrames, ref long lastSilentNotifyTicks, ref long lastNonSilentTicks)
	{
		short sl = FloatToInt16(l);
		short sr = FloatToInt16(r);
		int byteIndex = outSamplePos * 4;
		BinaryPrimitives.WriteInt16LittleEndian(outFrameBuffer.AsSpan(byteIndex, 2), sl);
		BinaryPrimitives.WriteInt16LittleEndian(outFrameBuffer.AsSpan(byteIndex + 2, 2), sr);
		outSamplePos++;
		if (outSamplePos >= FrameSamplesPerChannel)
		{
			outSamplePos = 0;
			FlushPcmFrame(outFrameBuffer, ref silentRunFrames, ref lastSilentNotifyTicks, ref lastNonSilentTicks);
		}
	}

	private void EmitSilentZeroSamples(int count, byte[] outFrameBuffer, ref int outSamplePos, ref int silentRunFrames, ref long lastSilentNotifyTicks, ref long lastNonSilentTicks)
	{
		for (int i = 0; i < count; i++)
		{
			int byteIndex = outSamplePos * 4;
			outFrameBuffer[byteIndex] = 0;
			outFrameBuffer[byteIndex + 1] = 0;
			outFrameBuffer[byteIndex + 2] = 0;
			outFrameBuffer[byteIndex + 3] = 0;
			outSamplePos++;
			if (outSamplePos >= FrameSamplesPerChannel)
			{
				outSamplePos = 0;
				FlushPcmFrame(outFrameBuffer, ref silentRunFrames, ref lastSilentNotifyTicks, ref lastNonSilentTicks);
			}
		}
	}

	private void FlushPcmFrame(byte[] outFrameBuffer, ref int silentRunFrames, ref long lastSilentNotifyTicks, ref long lastNonSilentTicks)
	{
		bool isSilent = IsBufferSilent(outFrameBuffer);
		if (isSilent)
		{
			silentRunFrames++;
			if (silentRunFrames > 5)
			{
				if (Environment.TickCount64 - lastSilentNotifyTicks >= 500)
				{
					lastSilentNotifyTicks = Environment.TickCount64;
					EmitFrame(isSilent: true, Array.Empty<byte>());
				}
				return;
			}
		}
		else
		{
			silentRunFrames = 0;
			lastNonSilentTicks = Environment.TickCount64;
		}
		lastSilentNotifyTicks = Environment.TickCount64;
		byte[] copy = new byte[FramePcmBytes];
		Buffer.BlockCopy(outFrameBuffer, 0, copy, 0, FramePcmBytes);
		EmitFrame(isSilent: false, copy);
	}

	private void EmitFrame(bool isSilent, byte[] pcmBytes)
	{
		long seq = Interlocked.Increment(ref _sequence);
		try
		{
			_onFrame(new RemoteAudioFrame(seq, DateTime.UtcNow.Ticks, OutputSampleRate, OutputChannels, OutputBitsPerSample, isSilent, pcmBytes));
		}
		catch
		{
		}
	}

	private static bool IsBufferSilent(byte[] pcmBytes)
	{
		for (int i = 0; i < pcmBytes.Length; i += 2)
		{
			short s = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.AsSpan(i, 2));
			if (s > 2 || s < -2)
			{
				return false;
			}
		}
		return true;
	}

	private static unsafe void ExtractStereoFloat(byte* data, int frames, CoreAudioInterop.ParsedMixFormat fmt, float[] dest)
	{
		int ch = fmt.Channels;
		int stride = fmt.BlockAlign;
		if (ch <= 0 || stride <= 0)
		{
			Array.Clear(dest, 0, frames * 2);
			return;
		}

		int usedChannels = Math.Min(ch, 16);
		float* downmixScratch = stackalloc float[16];

		if (fmt.IsFloat && fmt.BitsPerSample == 32)
		{
			for (int i = 0; i < frames; i++)
			{
				float* row = (float*)(data + i * stride);
				if (ch <= 2)
				{
					dest[i * 2] = row[0];
					dest[i * 2 + 1] = ch == 1 ? row[0] : row[1];
				}
				else
				{
					CoreAudioInterop.DownmixToStereo(row, ch, out dest[i * 2], out dest[i * 2 + 1]);
				}
			}
		}
		else if (!fmt.IsFloat && fmt.BitsPerSample == 16)
		{
			for (int i = 0; i < frames; i++)
			{
				short* row = (short*)(data + i * stride);
				if (ch <= 2)
				{
					float v0 = row[0] / 32768f;
					dest[i * 2] = v0;
					dest[i * 2 + 1] = ch == 1 ? v0 : (row[1] / 32768f);
				}
				else
				{
					for (int c = 0; c < usedChannels; c++)
					{
						downmixScratch[c] = row[c] / 32768f;
					}
					CoreAudioInterop.DownmixToStereo(downmixScratch, usedChannels, out dest[i * 2], out dest[i * 2 + 1]);
				}
			}
		}
		else if (!fmt.IsFloat && fmt.BitsPerSample == 24)
		{
			for (int i = 0; i < frames; i++)
			{
				byte* row = data + i * stride;
				if (ch <= 2)
				{
					float v0 = ReadInt24AsFloat(row);
					dest[i * 2] = v0;
					dest[i * 2 + 1] = ch == 1 ? v0 : ReadInt24AsFloat(row + 3);
				}
				else
				{
					for (int c = 0; c < usedChannels; c++)
					{
						downmixScratch[c] = ReadInt24AsFloat(row + c * 3);
					}
					CoreAudioInterop.DownmixToStereo(downmixScratch, usedChannels, out dest[i * 2], out dest[i * 2 + 1]);
				}
			}
		}
		else if (!fmt.IsFloat && fmt.BitsPerSample == 32)
		{
			for (int i = 0; i < frames; i++)
			{
				int* row = (int*)(data + i * stride);
				if (ch <= 2)
				{
					float v0 = (float)(row[0] / 2147483648.0);
					dest[i * 2] = v0;
					dest[i * 2 + 1] = ch == 1 ? v0 : (float)(row[1] / 2147483648.0);
				}
				else
				{
					for (int c = 0; c < usedChannels; c++)
					{
						downmixScratch[c] = (float)(row[c] / 2147483648.0);
					}
					CoreAudioInterop.DownmixToStereo(downmixScratch, usedChannels, out dest[i * 2], out dest[i * 2 + 1]);
				}
			}
		}
		else
		{
			Array.Clear(dest, 0, frames * 2);
		}
	}

	private static unsafe float ReadInt24AsFloat(byte* p)
	{
		int sample = (p[0] << 8) | (p[1] << 16) | (p[2] << 24);
		return (float)(sample / 2147483648.0);
	}

	private static short FloatToInt16(float value)
	{
		float clamped = Math.Clamp(value, -1f, 1f);
		return (short)Math.Round(clamped * 32767f);
	}
}
