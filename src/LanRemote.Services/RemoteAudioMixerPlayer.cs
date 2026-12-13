using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using LanRemote.Models;

namespace LanRemote.Services;

/// <summary>
/// 控制端全局低延迟音频混音播放引擎（WASAPI Shared Mode，支持 Event-Driven 及 Timer 回退）。
/// 支持同时接入多个被控端音源通道，全部低延迟同步混音播放，
/// 并针对每路通道独立做自适应抖动缓冲、短音超时立即冲刷与高水位防积压快追。
/// </summary>
internal sealed class RemoteAudioMixerPlayer : IDisposable
{
	public static RemoteAudioMixerPlayer Shared { get; } = new RemoteAudioMixerPlayer();

	/// <summary>
	/// 单台被控电脑对应的音源通道。
	/// </summary>
	internal sealed class AudioSourceChannel : IDisposable
	{
		private const int RingCapacityMs = 260;
		private const int PrebufferMs = 10;
		private const int FlushIdleMs = 18;
		private const int MaxLagMs = 70;
		private const int TrimTargetMs = 25;

		private readonly RemoteAudioMixerPlayer _owner;
		private readonly object _gate = new object();

		private float[] _ring = Array.Empty<float>();
		private int _capacityFrames;
		private int _readPos;
		private int _writePos;
		private int _availableFrames;
		private int _currentOutputRate;
		private int _lastInputRate;
		private double _resampleSrcPos;
		private float _prevSrcL;
		private float _prevSrcR;
		private bool _hasPrevSrc;
		private long _lastEnqueueTimestamp;
		private bool _driftCompActive;
		private bool _playing;
		private bool _disposed;

		public Guid SessionId { get; }
		public volatile bool IsMuted;

		internal AudioSourceChannel(RemoteAudioMixerPlayer owner, Guid sessionId)
		{
			_owner = owner;
			SessionId = sessionId;
		}

		/// <summary>
		/// 写入来自网络的 16-bit PCM 音频帧（自动适配播放设备采样率并执行防积压水位控制）。
		/// </summary>
		public void EnqueueFrame(RemoteAudioFrame frame)
		{
			if (_disposed || IsMuted)
			{
				return;
			}
			if (frame.IsSilent || frame.PcmBytes == null || frame.PcmBytes.Length < frame.Channels * 2)
			{
				return;
			}
			int outputRate = _owner.CurrentOutputSampleRate;
			if (outputRate < 8000)
			{
				return;
			}

			int inChannels = frame.Channels;
			int inFrames = frame.PcmBytes.Length / (inChannels * 2);
			if (inFrames <= 0)
			{
				return;
			}

			lock (_gate)
			{
				if (_disposed)
				{
					return;
				}
				EnsureRingRate(outputRate);
				if (_lastInputRate != frame.SampleRate)
				{
					_lastInputRate = frame.SampleRate;
					_resampleSrcPos = 0.0;
					_hasPrevSrc = false;
				}

				// 带迟滞区间的连续时钟漂移补偿（36ms 触发，24ms 退出；退出需相位偏差 |pos|<0.05 才切换直通，保证 C0 无缝衔接）
				int highEnterFrames = outputRate * 36 / 1000;
				int lowExitFrames = outputRate * 24 / 1000;
				if (_availableFrames > highEnterFrames)
				{
					_driftCompActive = true;
				}
				else if (_availableFrames < lowExitFrames && Math.Abs(_resampleSrcPos) < 0.05)
				{
					_driftCompActive = false;
				}

				double driftRatio = 1.0;
				if (_driftCompActive && _availableFrames > lowExitFrames)
				{
					double excessMs = (_availableFrames - lowExitFrames) * 1000.0 / outputRate;
					driftRatio = Math.Clamp(1.0 + excessMs * 0.00016, 1.0002, 1.006);
				}

				if (frame.SampleRate == outputRate && !_driftCompActive)
				{
					for (int i = 0; i < inFrames; i++)
					{
						ReadStereoSample(frame.PcmBytes, i, inChannels, out float l, out float r);
						PushRingSampleLocked(l, r);
					}
					ReadStereoSample(frame.PcmBytes, inFrames - 1, inChannels, out _prevSrcL, out _prevSrcR);
					_hasPrevSrc = true;
					_resampleSrcPos = 0.0;
				}
				else
				{
					double step = ((double)frame.SampleRate / outputRate) * driftRatio;
					double count = inFrames;
					while (_resampleSrcPos < count)
					{
						int idx = (int)Math.Floor(_resampleSrcPos);
						double frac = _resampleSrcPos - idx;
						float l0, r0, l1, r1;
						if (idx < 0 && _hasPrevSrc)
						{
							l0 = _prevSrcL;
							r0 = _prevSrcR;
							ReadStereoSample(frame.PcmBytes, 0, inChannels, out l1, out r1);
						}
						else
						{
							int c0 = Math.Clamp(idx, 0, inFrames - 1);
							int c1 = Math.Clamp(c0 + 1, 0, inFrames - 1);
							ReadStereoSample(frame.PcmBytes, c0, inChannels, out l0, out r0);
							ReadStereoSample(frame.PcmBytes, c1, inChannels, out l1, out r1);
						}
						float fracF = (float)frac;
						PushRingSampleLocked(l0 + (l1 - l0) * fracF, r0 + (r1 - r0) * fracF);
						_resampleSrcPos += step;
					}
					_resampleSrcPos -= count;
					ReadStereoSample(frame.PcmBytes, inFrames - 1, inChannels, out _prevSrcL, out _prevSrcR);
					_hasPrevSrc = true;
				}

				_lastEnqueueTimestamp = Stopwatch.GetTimestamp();

				int maxLagFrames = outputRate * MaxLagMs / 1000;
				if (_availableFrames > maxLagFrames)
				{
					int trimTargetFrames = outputRate * TrimTargetMs / 1000;
					int dropFrames = _availableFrames - trimTargetFrames;
					_readPos = (_readPos + dropFrames) % _capacityFrames;
					_availableFrames -= dropFrames;
					int fadeFrames = Math.Min(48, _availableFrames);
					for (int f = 0; f < fadeFrames; f++)
					{
						float gain = (float)f / fadeFrames;
						int pos = ((_readPos + f) % _capacityFrames) * 2;
						_ring[pos] *= gain;
						_ring[pos + 1] *= gain;
					}
				}
			}
		}

		internal void MixInto(float[] mixBuffer, int framesRequested, int outputRate)
		{
			if (IsMuted || _disposed || framesRequested <= 0)
			{
				return;
			}
			lock (_gate)
			{
				if (_disposed || _currentOutputRate != outputRate || _availableFrames == 0)
				{
					_playing = false;
					return;
				}
				if (!_playing)
				{
					int prebufferFrames = Math.Max(1, outputRate * PrebufferMs / 1000);
					bool flushIdleTail = _lastEnqueueTimestamp != 0 && Stopwatch.GetElapsedTime(_lastEnqueueTimestamp).TotalMilliseconds >= FlushIdleMs;
					if (_availableFrames < prebufferFrames && !flushIdleTail)
					{
						return;
					}
					_playing = true;
				}

				int toRead = Math.Min(framesRequested, _availableFrames);
				bool willUnderrun = _availableFrames < framesRequested;
				int fadeStart = willUnderrun && toRead > 16 ? toRead - 16 : toRead;

				for (int i = 0; i < toRead; i++)
				{
					int rIdx = _readPos * 2;
					float gain = i >= fadeStart ? (float)(toRead - i) / (toRead - fadeStart) : 1f;
					mixBuffer[i * 2] += _ring[rIdx] * gain;
					mixBuffer[i * 2 + 1] += _ring[rIdx + 1] * gain;
					_readPos++;
					if (_readPos >= _capacityFrames)
					{
						_readPos = 0;
					}
				}
				_availableFrames -= toRead;
				if (_availableFrames == 0)
				{
					_playing = false;
				}
			}
		}

		public void ClearBuffer()
		{
			lock (_gate)
			{
				_readPos = 0;
				_writePos = 0;
				_availableFrames = 0;
				_playing = false;
				_resampleSrcPos = 0.0;
				_hasPrevSrc = false;
				_lastEnqueueTimestamp = 0L;
			}
		}

		public void Dispose()
		{
			if (_disposed)
			{
				return;
			}
			_disposed = true;
			_owner.UnregisterChannel(this);
		}

		private void EnsureRingRate(int outputRate)
		{
			if (_currentOutputRate == outputRate && _capacityFrames > 0)
			{
				return;
			}
			_currentOutputRate = outputRate;
			_capacityFrames = outputRate * RingCapacityMs / 1000;
			_ring = new float[_capacityFrames * 2];
			_readPos = 0;
			_writePos = 0;
			_availableFrames = 0;
			_playing = false;
		}

		private void PushRingSampleLocked(float l, float r)
		{
			if (_availableFrames >= _capacityFrames)
			{
				_readPos++;
				if (_readPos >= _capacityFrames)
				{
					_readPos = 0;
				}
				_availableFrames--;
			}
			int wIdx = _writePos * 2;
			_ring[wIdx] = l;
			_ring[wIdx + 1] = r;
			_writePos++;
			if (_writePos >= _capacityFrames)
			{
				_writePos = 0;
			}
			_availableFrames++;
		}

		private static void ReadStereoSample(byte[] pcm, int frameIndex, int channels, out float l, out float r)
		{
			int byteOffset = frameIndex * channels * 2;
			l = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(byteOffset, 2)) / 32768f;
			r = channels == 1
				? l
				: BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(byteOffset + 2, 2)) / 32768f;
		}
	}

	private readonly object _channelsGate = new object();

	private readonly List<AudioSourceChannel> _channels = new List<AudioSourceChannel>();

	private CancellationTokenSource? _engineStop;

	private Thread? _renderThread;

	private volatile int _currentOutputSampleRate = 48000;

	private long _lastDiagLogTicks;

	internal int CurrentOutputSampleRate => _currentOutputSampleRate;

	private RemoteAudioMixerPlayer()
	{
	}

	internal static AudioSourceChannel CreateDetachedChannel(Guid sessionId)
	{
		return new AudioSourceChannel(Shared, sessionId);
	}

	public AudioSourceChannel RegisterSource(Guid sessionId)
	{
		AudioSourceChannel channel = new AudioSourceChannel(this, sessionId);
		lock (_channelsGate)
		{
			_channels.Add(channel);
			if (_renderThread == null)
			{
				StartEngineLocked();
			}
		}
		return channel;
	}

	private void UnregisterChannel(AudioSourceChannel channel)
	{
		CancellationTokenSource? stopToWait = null;
		Thread? threadToWait = null;
		lock (_channelsGate)
		{
			_channels.Remove(channel);
			if (_channels.Count == 0 && _renderThread != null)
			{
				stopToWait = _engineStop;
				threadToWait = _renderThread;
				_engineStop = null;
				_renderThread = null;
			}
		}
		if (stopToWait != null)
		{
			stopToWait.Cancel();
			if (threadToWait == null || threadToWait.Join(2000))
			{
				stopToWait.Dispose();
			}
		}
	}

	public void Dispose()
	{
		CancellationTokenSource? stopToWait;
		Thread? threadToWait;
		lock (_channelsGate)
		{
			_channels.Clear();
			stopToWait = _engineStop;
			threadToWait = _renderThread;
			_engineStop = null;
			_renderThread = null;
		}
		if (stopToWait != null)
		{
			stopToWait.Cancel();
			if (threadToWait == null || threadToWait.Join(2000))
			{
				stopToWait.Dispose();
			}
		}
	}

	private void StartEngineLocked()
	{
		CancellationTokenSource cts = new CancellationTokenSource();
		_engineStop = cts;
		_renderThread = new Thread(() => RenderThreadLoop(cts.Token))
		{
			IsBackground = true,
			Name = "LanRemote-WasapiMixer",
			Priority = ThreadPriority.Highest
		};
		_renderThread.SetApartmentState(ApartmentState.MTA);
		_renderThread.Start();
	}

	private void LogDiagnosticRateLimited(Exception ex)
	{
		long now = Environment.TickCount64;
		if (now - _lastDiagLogTicks < 30_000)
		{
			return;
		}
		_lastDiagLogTicks = now;
		PairingDiagnosticLog.Write("wasapi-render", null, ex);
	}

	private void RenderThreadLoop(CancellationToken token)
	{
		uint mmTaskIndex = 0;
		nint mmHandle = CoreAudioInterop.AvSetMmThreadCharacteristicsW("Pro Audio", out mmTaskIndex);
		bool timerSet = CoreAudioInterop.timeBeginPeriod(1) == 0;
		try
		{
			while (!token.IsCancellationRequested)
			{
				try
				{
					RunSingleOutputSession(token);
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested)
				{
					break;
				}
				catch (Exception ex)
				{
					LogDiagnosticRateLimited(ex);
					if (token.WaitHandle.WaitOne(500))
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

	private unsafe void RunSingleOutputSession(CancellationToken token)
	{
		CoreAudioInterop.IMMDeviceEnumerator? enumerator = null;
		CoreAudioInterop.IMMDevice? device = null;
		CoreAudioInterop.IAudioClient? audioClient = null;
		CoreAudioInterop.IAudioRenderClient? renderClient = null;
		nint mixFormatPtr = IntPtr.Zero;
		AutoResetEvent? audioEvent = null;
		bool started = false;

		try
		{
			enumerator = CoreAudioInterop.CreateEnumerator();
			int hr = enumerator.GetDefaultAudioEndpoint(CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.ERole.eConsole, out device);
			if (hr != 0 || device == null)
			{
				hr = enumerator.GetDefaultAudioEndpoint(CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.ERole.eMultimedia, out device);
			}
			if (hr != 0 || device == null)
			{
				token.WaitHandle.WaitOne(800);
				return;
			}

			device.GetId(out string activeDeviceId);
			if (!TryInitializeRenderClient(device, out audioClient, out mixFormatPtr, out CoreAudioInterop.ParsedMixFormat? fmt, out bool isEventDriven, out audioEvent, out uint bufferFrameCount, out int initHr)
				|| audioClient == null || fmt == null)
			{
				if (initHr != 0)
				{
					Marshal.ThrowExceptionForHR(initHr);
				}
				token.WaitHandle.WaitOne(800);
				return;
			}

			_currentOutputSampleRate = fmt.SampleRate;

			Guid iidRender = CoreAudioInterop.IidIAudioRenderClient;
			hr = audioClient.GetService(ref iidRender, out object renderObj);
			if (hr != 0)
			{
				Marshal.ThrowExceptionForHR(hr);
			}
			renderClient = (CoreAudioInterop.IAudioRenderClient)renderObj;

			hr = renderClient.GetBuffer(bufferFrameCount, out nint initPtr);
			if (hr == 0 && initPtr != IntPtr.Zero)
			{
				new Span<byte>((void*)initPtr, checked((int)bufferFrameCount * fmt.BlockAlign)).Clear();
				renderClient.ReleaseBuffer(bufferFrameCount, CoreAudioInterop.AudclntBufferFlagsSilent);
			}

			hr = audioClient.Start();
			if (hr != 0)
			{
				Marshal.ThrowExceptionForHR(hr);
			}
			started = true;

			float[] mixBuffer = new float[checked((int)bufferFrameCount * 2)];
			WaitHandle[]? waitHandles = isEventDriven && audioEvent != null
				? new WaitHandle[] { audioEvent, token.WaitHandle }
				: null;
			long lastDefaultCheckTicks = Environment.TickCount64;

			while (!token.IsCancellationRequested)
			{
				if (waitHandles != null)
				{
					int signaled = WaitHandle.WaitAny(waitHandles, 50);
					if (signaled == 1 || token.IsCancellationRequested)
					{
						break;
					}
				}
				else
				{
					if (token.WaitHandle.WaitOne(5))
					{
						break;
					}
				}

				long now = Environment.TickCount64;
				if (now - lastDefaultCheckTicks >= 1500)
				{
					lastDefaultCheckTicks = now;
					string? currentDefaultId = CoreAudioInterop.TryGetDefaultEndpointId(enumerator, CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.ERole.eConsole)
						?? CoreAudioInterop.TryGetDefaultEndpointId(enumerator, CoreAudioInterop.EDataFlow.eRender, CoreAudioInterop.ERole.eMultimedia);
					if (!string.IsNullOrWhiteSpace(currentDefaultId) && !string.Equals(currentDefaultId, activeDeviceId, StringComparison.OrdinalIgnoreCase))
					{
						break;
					}
				}

				hr = audioClient.GetCurrentPadding(out uint padding);
				if (hr == CoreAudioInterop.AudclntEDeviceInvalidated)
				{
					break;
				}
				if (hr != 0)
				{
					Marshal.ThrowExceptionForHR(hr);
				}

				int framesAvailable = (int)bufferFrameCount - (int)padding;
				if (framesAvailable <= 0)
				{
					continue;
				}

				if (mixBuffer.Length < framesAvailable * 2)
				{
					mixBuffer = new float[framesAvailable * 2];
				}
				Array.Clear(mixBuffer, 0, framesAvailable * 2);

				AudioSourceChannel[] snapshot;
				lock (_channelsGate)
				{
					snapshot = _channels.ToArray();
				}
				foreach (AudioSourceChannel ch in snapshot)
				{
					ch.MixInto(mixBuffer, framesAvailable, fmt.SampleRate);
				}

				hr = renderClient.GetBuffer((uint)framesAvailable, out nint outPtr);
				if (hr == CoreAudioInterop.AudclntEDeviceInvalidated)
				{
					break;
				}
				if (hr != 0)
				{
					Marshal.ThrowExceptionForHR(hr);
				}

				WriteMixedBuffer((byte*)outPtr, mixBuffer, framesAvailable, fmt);
				hr = renderClient.ReleaseBuffer((uint)framesAvailable, 0);
				if (hr == CoreAudioInterop.AudclntEDeviceInvalidated)
				{
					break;
				}
				if (hr != 0)
				{
					Marshal.ThrowExceptionForHR(hr);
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
			audioEvent?.Dispose();
			if (mixFormatPtr != IntPtr.Zero)
			{
				Marshal.FreeCoTaskMem(mixFormatPtr);
			}
			if (renderClient != null)
			{
				Marshal.ReleaseComObject(renderClient);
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
	}

	private static bool TryInitializeRenderClient(
		CoreAudioInterop.IMMDevice device,
		out CoreAudioInterop.IAudioClient? audioClient,
		out nint mixFormatPtr,
		out CoreAudioInterop.ParsedMixFormat? fmt,
		out bool isEventDriven,
		out AutoResetEvent? audioEvent,
		out uint bufferFrameCount,
		out int lastHr)
	{
		// 1) 事件驱动共享模式（优先 0 让驱动选择最优对齐周期，其次 20ms）
		// 2) 若特定蓝牙/虚拟声卡不支持 EventCallback，则自动降级为轮询定时共享模式
		(uint Flags, long Duration, bool EventDriven)[] attempts = new[]
		{
			(CoreAudioInterop.AudclntStreamFlagsEventCallback, 0L, true),
			(CoreAudioInterop.AudclntStreamFlagsEventCallback, 200_000L, true),
			(0u, 400_000L, false)
		};

		audioClient = null;
		mixFormatPtr = IntPtr.Zero;
		fmt = null;
		isEventDriven = false;
		audioEvent = null;
		bufferFrameCount = 0;
		lastHr = 0;

		foreach ((uint flags, long duration, bool eventDriven) in attempts)
		{
			CoreAudioInterop.IAudioClient? candidate = null;
			nint candidateFmt = IntPtr.Zero;
			AutoResetEvent? candidateEvent = null;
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
				hr = candidate.GetMixFormat(out candidateFmt);
				if (hr != 0 || candidateFmt == IntPtr.Zero)
				{
					lastHr = hr;
					Marshal.ReleaseComObject(candidate);
					return false;
				}
				CoreAudioInterop.ParsedMixFormat parsed = CoreAudioInterop.ParseMixFormat(candidateFmt);
				hr = candidate.Initialize(CoreAudioInterop.AudioClientShareMode.Shared, flags, duration, 0, candidateFmt, IntPtr.Zero);
				if (hr == 0)
				{
					if (eventDriven)
					{
						candidateEvent = new AutoResetEvent(false);
						hr = candidate.SetEventHandle(candidateEvent.SafeWaitHandle.DangerousGetHandle());
					}
					if (hr == 0)
					{
						hr = candidate.GetBufferSize(out uint frames);
						if (hr == 0 && frames > 0)
						{
							audioClient = candidate;
							mixFormatPtr = candidateFmt;
							fmt = parsed;
							isEventDriven = eventDriven;
							audioEvent = candidateEvent;
							bufferFrameCount = frames;
							lastHr = 0;
							return true;
						}
					}
				}
				lastHr = hr;
			}
			catch
			{
			}

			candidateEvent?.Dispose();
			if (candidateFmt != IntPtr.Zero)
			{
				Marshal.FreeCoTaskMem(candidateFmt);
			}
			if (candidate != null)
			{
				Marshal.ReleaseComObject(candidate);
			}
		}

		return false;
	}

	internal static unsafe void WriteMixedBuffer(byte* dest, float[] mixBuffer, int frames, CoreAudioInterop.ParsedMixFormat fmt)
	{
		int channels = fmt.Channels;
		int stride = fmt.BlockAlign;

		if (fmt.IsFloat && fmt.BitsPerSample == 32)
		{
			for (int i = 0; i < frames; i++)
			{
				float l = SoftClip(mixBuffer[i * 2]);
				float r = SoftClip(mixBuffer[i * 2 + 1]);
				float* row = (float*)(dest + i * stride);
				if (channels == 1)
				{
					row[0] = (l + r) * 0.5f;
				}
				else
				{
					row[0] = l;
					row[1] = r;
					for (int c = 2; c < channels; c++)
					{
						row[c] = 0f;
					}
				}
			}
		}
		else if (!fmt.IsFloat && fmt.BitsPerSample == 16)
		{
			for (int i = 0; i < frames; i++)
			{
				float l = SoftClip(mixBuffer[i * 2]);
				float r = SoftClip(mixBuffer[i * 2 + 1]);
				short* row = (short*)(dest + i * stride);
				if (channels == 1)
				{
					row[0] = (short)Math.Round((l + r) * 0.5f * 32767f);
				}
				else
				{
					row[0] = (short)Math.Round(l * 32767f);
					row[1] = (short)Math.Round(r * 32767f);
					for (int c = 2; c < channels; c++)
					{
						row[c] = 0;
					}
				}
			}
		}
		else if (!fmt.IsFloat && fmt.BitsPerSample == 24)
		{
			for (int i = 0; i < frames; i++)
			{
				float l = SoftClip(mixBuffer[i * 2]);
				float r = SoftClip(mixBuffer[i * 2 + 1]);
				byte* row = dest + i * stride;
				if (channels == 1)
				{
					WriteInt24LittleEndian(row, (l + r) * 0.5f);
				}
				else
				{
					WriteInt24LittleEndian(row, l);
					WriteInt24LittleEndian(row + 3, r);
					for (int c = 2; c < channels; c++)
					{
						byte* p = row + c * 3;
						p[0] = 0;
						p[1] = 0;
						p[2] = 0;
					}
				}
			}
		}
		else if (!fmt.IsFloat && fmt.BitsPerSample == 32)
		{
			for (int i = 0; i < frames; i++)
			{
				float l = SoftClip(mixBuffer[i * 2]);
				float r = SoftClip(mixBuffer[i * 2 + 1]);
				int* row = (int*)(dest + i * stride);
				if (channels == 1)
				{
					row[0] = FloatToInt32((l + r) * 0.5f);
				}
				else
				{
					row[0] = FloatToInt32(l);
					row[1] = FloatToInt32(r);
					for (int c = 2; c < channels; c++)
					{
						row[c] = 0;
					}
				}
			}
		}
		else
		{
			new Span<byte>(dest, frames * stride).Clear();
		}
	}

	private static unsafe void WriteInt24LittleEndian(byte* p, float value)
	{
		int scaled = (int)Math.Round(Math.Clamp(value, -1f, 1f) * 8388607.0);
		p[0] = (byte)(scaled & 0xFF);
		p[1] = (byte)((scaled >> 8) & 0xFF);
		p[2] = (byte)((scaled >> 16) & 0xFF);
	}

	private static int FloatToInt32(float value)
	{
		return (int)Math.Round(Math.Clamp(value, -1f, 1f) * 2147483647.0);
	}

	/// <summary>
	/// 平滑软限幅：单路正常音量（<= 0.85）完全线性不失真，多路电脑同时响亮发声时防止破音削波。
	/// </summary>
	internal static float SoftClip(float sample)
	{
		const float knee = 0.85f;
		const float headroom = 0.15f;
		if (sample > knee)
		{
			return knee + headroom * MathF.Tanh((sample - knee) / headroom);
		}
		if (sample < -knee)
		{
			return -knee + headroom * MathF.Tanh((sample + knee) / headroom);
		}
		return sample;
	}
}
