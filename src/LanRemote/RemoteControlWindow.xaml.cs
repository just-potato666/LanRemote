using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using LanRemote.Models;
using LanRemote.Services;
using Microsoft.Win32;

namespace LanRemote;

public partial class RemoteControlWindow : Window, IComponentConnector
{
	private const uint WdaNone = 0u;

	private const uint WdaMonitor = 1u;

	private const uint WdaExcludeFromCapture = 17u;

	private const int WhKeyboardLl = 13;

	private const int WmKeyDown = 0x0100;

	private const int WmKeyUp = 0x0101;

	private const int WmSysKeyDown = 0x0104;

	private const int WmSysKeyUp = 0x0105;

	private const uint LlkhfInjected = 0x10u;

	private const uint LlkhfAltDown = 0x20u;

	private const int VkTab = 0x09;

	private const int VkEscape = 0x1B;

	private const int VkLWin = 0x5B;

	private const int VkRWin = 0x5C;

	private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

	[StructLayout(LayoutKind.Sequential)]
	private struct KbdLlHookStruct
	{
		public uint VkCode;
		public uint ScanCode;
		public uint Flags;
		public uint Time;
		public nuint DwExtraInfo;
	}

	private readonly PeerDevice _peer;

	private readonly DeviceIdentity _identity;

	private readonly PeerSessionService _sessions;

	private readonly CancellationTokenSource _connectStop = new CancellationTokenSource();

	private readonly object _frameGate = new object();

	private readonly HashSet<int> _heldKeys = new HashSet<int>();

	private readonly HashSet<int> _interceptedHookKeys = new HashSet<int>();

	private readonly HashSet<string> _heldButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private nint _keyboardHookHandle;

	private LowLevelKeyboardProc? _keyboardHookProc;

	private nint _windowHandle;

	private readonly DispatcherTimer _clipboardTimer;

	private readonly DispatcherTimer _performanceTimer;

	private RemoteControlClient? _client;

	private RemoteAudioMixerPlayer.AudioSourceChannel? _audioChannel;

	private bool _audioMuted;

	private CancellationTokenSource? _fileSendStop;

	private Task? _fileSendTask;

	internal sealed class VideoProfileOptionItem : System.ComponentModel.INotifyPropertyChanged
	{
		private string? _hintText;

		public string Tag { get; }

		public string ShortLabel { get; }

		public string? HintText
		{
			get => _hintText;
			set
			{
				if (_hintText != value)
				{
					_hintText = value;
					PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HintText)));
				}
			}
		}

		public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

		public VideoProfileOptionItem(string tag, string shortLabel, string? hintText = null)
		{
			Tag = tag;
			ShortLabel = shortLabel;
			_hintText = hintText;
		}
	}

	private sealed record PendingVideoUpdate(RemoteVideoFrame? FullFrame, RemoteVideoPatchFrame? PatchFrame);

	private readonly VideoProfileOptionItem[] _qualityOptions =
	[
		new VideoProfileOptionItem(VideoProfilePolicy.Tier1080p.Tag, VideoProfilePolicy.Tier1080p.Label),
		new VideoProfileOptionItem(VideoProfilePolicy.Tier2K.Tag, VideoProfilePolicy.Tier2K.Label),
		new VideoProfileOptionItem(VideoProfilePolicy.Tier4K.Tag, VideoProfilePolicy.Tier4K.Label)
	];

	private readonly VideoProfileOptionItem[] _fpsOptions =
	[
		new VideoProfileOptionItem("30", "30帧"),
		new VideoProfileOptionItem("60", "60帧"),
		new VideoProfileOptionItem("90", "90帧"),
		new VideoProfileOptionItem("120", "120帧")
	];

	private readonly Queue<PendingVideoUpdate> _videoQueue = new Queue<PendingVideoUpdate>();

	private WriteableBitmap? _canvasBitmap;

	private byte[] _fullDecodeScratch = Array.Empty<byte>();
	private int _scratchWidth;
	private int _scratchHeight;

	private readonly string? _localGpuName;

	private readonly bool _localGpuRenderSupported;

	private RemoteScreenInfo? _screen;

	private long _lastFrameTimestamp;

	private int _fpsWindowFrames;

	private long _clipboardSequence;

	private long _lastRemoteClipboardSequence;

	private string? _lastObservedClipboardText;

	private string? _lastRemoteClipboardText;

	private RemoteControlCommand? _pendingRemoteClipboard;

	private int _frameWorkerActive;

	private bool _closing;

	private bool _captureExcluded;

	internal enum RemoteWindowDisplayMode
	{
		CompactWindow = 0,
		WindowedFullscreen = 1,
		TrueFullscreen = 2
	}

	internal RemoteWindowDisplayMode DisplayMode => _displayMode;

	internal bool IsCaptureExcluded => _captureExcluded;

	internal bool IsFullscreenMode => _displayMode == RemoteWindowDisplayMode.TrueFullscreen;

	internal PeerDevice TargetPeer => _peer;

	internal RemoteScreenInfo? CurrentScreenInfo => _screen;

	internal int CurrentPingRttMs => _client?.PingRttMs ?? 0;

	internal double CurrentBandwidthMbps => _client?.CurrentBandwidthMbps ?? 0.0;

	internal bool IsAudioMuted => _audioMuted;

	internal void ToggleMuteFromOverview()
	{
		AudioToggle_Click(AudioToggleButton, new RoutedEventArgs());
	}

	internal void RestoreAndActivate()
	{
		if (WindowState == WindowState.Minimized)
		{
			WindowState = _displayMode == RemoteWindowDisplayMode.CompactWindow
				? WindowState.Normal
				: WindowState.Maximized;
		}
		Show();
		Activate();
	}

	private bool _preventLocalCapture;

	private bool _videoUiReady;

	private bool _updatingVideoProfileUi;

	private int _targetFpsSetting = 120;

	private string? _linkageNotice;

	private long _linkageNoticeUntilTimestamp;

	private int _loopbackHitStreak;

	private int _loopbackCleanStreak;

	private long _lastLoopbackScanTimestamp;

	private long _lastMoveSentTimestamp;

	private int _lastMoveX = int.MinValue;

	private int _lastMoveY = int.MinValue;

	private bool _hasPendingMove;

	private int _pendingMoveX;

	private int _pendingMoveY;

	private readonly DispatcherTimer _moveFlushTimer;

	private volatile bool _loopbackPaused;

	private volatile bool _ignoreLoopbackDetection;

	private bool _filePastePressed;

	private string? _captureIssue;

	private string? _inputIssue;

	private string? _audioIssue;

	private int _hudMode;

	private bool _holdEscToExit = true;

	private bool _escHolding;

	private long _escHoldStartTicks;

	private readonly DispatcherTimer _escHoldTimer;

	private bool _privacyShieldEnabled;

	private bool _updatingScreenUi;

	private string? _activeScreenDeviceName;

	private RemoteWindowDisplayMode _displayMode = RemoteWindowDisplayMode.TrueFullscreen;

	private HwndSource? _hwndSource;

	private bool _pendingHeaderDrag;

	private Point _headerDragOrigin;

	private bool _switchingWindowMode;

	private bool _firstFrameReceived;

	private readonly DispatcherTimer _overlayTimer;

	private long _topOverlayHoldUntilTicks;

	private long _transferNoticeUntilTicks;

	private Rect? _lastWindowedBounds;

	public RemoteControlWindow(PeerDevice peer, DeviceIdentity identity, PeerSessionService sessions)
	{
		//IL_0054: Unknown result type (might be due to invalid IL or missing references)
		//IL_0059: Unknown result type (might be due to invalid IL or missing references)
		//IL_006f: Expected Obj, but got Unknown
		//IL_0088: Unknown result type (might be due to invalid IL or missing references)
		//IL_008d: Unknown result type (might be due to invalid IL or missing references)
		//IL_009f: Expected Obj, but got Unknown
		InitializeComponent();
		AppPreferences prefs = AppPreferencesStore.Shared.Current;
		_hudMode = Math.Clamp(prefs.DefaultHudMode, 0, 2);
		_holdEscToExit = prefs.HoldEscToExit;
		_preventLocalCapture = prefs.PreventLocalCaptureByDefault;
		_audioMuted = !prefs.DefaultAudioEnabled;
		_displayMode = prefs.DefaultFullscreen
			? RemoteWindowDisplayMode.TrueFullscreen
			: RemoteWindowDisplayMode.WindowedFullscreen;

		QualityComboBox.ItemsSource = _qualityOptions;
		SelectQualityComboItem(prefs.DefaultQualityTag);
		if (QualityComboBox.SelectedItem == null) QualityComboBox.SelectedIndex = 0;

		FpsComboBox.ItemsSource = _fpsOptions;
		var initProfile = VideoProfilePolicy.ResolveOnFpsChanged(
			(QualityComboBox.SelectedItem as VideoProfileOptionItem)?.Tag,
			prefs.DefaultFps);
		SelectQualityComboItem(initProfile.QualityTag);
		SelectFpsComboItem(initProfile.TargetFps);
		_targetFpsSetting = initProfile.TargetFps;
		if (FpsComboBox.SelectedItem == null) FpsComboBox.SelectedIndex = 3;

		RefreshVideoProfileOptionLabels();
		_videoUiReady = true;
		_peer = peer;
		_identity = identity;
		_sessions = sessions;
		_clipboardTimer = new DispatcherTimer((DispatcherPriority)4)
		{
			Interval = TimeSpan.FromMilliseconds(450L)
		};
		_clipboardTimer.Tick += ClipboardTimer_Tick;
		_performanceTimer = new DispatcherTimer((DispatcherPriority)4)
		{
			Interval = TimeSpan.FromSeconds(1L)
		};
		_performanceTimer.Tick += UpdateFrameRate;
		_overlayTimer = new DispatcherTimer((DispatcherPriority)6)
		{
			Interval = TimeSpan.FromMilliseconds(140L)
		};
		_overlayTimer.Tick += OverlayTimer_Tick;
		_overlayTimer.Start();
		_escHoldTimer = new DispatcherTimer((DispatcherPriority)7)
		{
			Interval = TimeSpan.FromMilliseconds(60L)
		};
		_escHoldTimer.Tick += EscHoldTimer_Tick;
		_moveFlushTimer = new DispatcherTimer((DispatcherPriority)6)
		{
			Interval = TimeSpan.FromMilliseconds(4L)
		};
		_moveFlushTimer.Tick += MoveFlushTimer_Tick;

		AudioToggleButton.Content = _audioMuted ? "声音: 关" : "声音: 开";
		AudioToggleButton.Background = new SolidColorBrush(_audioMuted ? Color.FromRgb(91, 53, 64) : Color.FromRgb(38, 51, 73));
		UpdateSubtitleText();

		ApplyCaptureVisibilitySetting();
		UpdateHudToggleButtonLabel();
		ApplyHudVisibility();
		SetDisplayMode(_displayMode);
		Activated += Window_Activated;
		Deactivated += Window_Deactivated;
		StateChanged += Window_StateChanged;
		SizeChanged += (_, _) => UpdateScreenStripConstraint();
		InputMethod.SetIsInputMethodEnabled(this, false);
		InputMethod.SetPreferredImeState(this, InputMethodState.Off);
		InputMethod.SetIsInputMethodEnabled(ScreenSurface, false);
		InputMethod.SetPreferredImeState(ScreenSurface, InputMethodState.Off);
		SourceInitialized += (_, _) =>
		{
			_windowHandle = new WindowInteropHelper(this).EnsureHandle();
			AttachMinMaxWndProcHook();
			DisableNativeIme(_windowHandle);
			SetCaptureExcluded(excluded: _preventLocalCapture);
			InstallKeyboardHook();
			if (_displayMode == RemoteWindowDisplayMode.WindowedFullscreen && WindowState == WindowState.Maximized)
			{
				// 触发系统重新按最新 WM_GETMINMAXINFO（rcWork）铺齐窗口工作区，绝不遮挡主控任务栏
				_switchingWindowMode = true;
				try
				{
					WindowState = WindowState.Normal;
					WindowState = WindowState.Maximized;
				}
				finally
				{
					_switchingWindowMode = false;
				}
			}
		};
		Loaded += (_, _) =>
		{
			_windowHandle = new WindowInteropHelper(this).EnsureHandle();
			DisableNativeIme(_windowHandle);
			SetCaptureExcluded(excluded: _preventLocalCapture);
			InstallKeyboardHook();
		};
		GpuAdapterDetector.GpuAdapterInfo? localGpu = GpuAdapterDetector.DetectPrimaryGpu();
		_localGpuName = localGpu?.Description;
		_localGpuRenderSupported = localGpu != null && (RenderCapability.Tier >> 16) >= 2;
		if (_localGpuRenderSupported)
		{
			RenderOptions.SetBitmapScalingMode(RemoteImage, BitmapScalingMode.Linear);
		}
		DeviceNameText.Text = peer.Alias;
		Title = "邻控 · " + peer.Alias;
		ScreenInfoText.Text = $"  ·  {peer.Address}  ·  正在协商远程画面";
	}

	public async Task ConnectAsync()
	{
		_ = 1;
		try
		{
			SetCaptureExcluded(excluded: _preventLocalCapture);
			RemoteControlClient remoteControlClient = await _sessions.OpenRemoteAsync(_peer, _connectStop.Token);
			if (_closing)
			{
				await remoteControlClient.DisposeAsync();
				return;
			}
			_client = remoteControlClient;
			_screen = remoteControlClient.Session.Screen;
			remoteControlClient.FrameReceived += OnFrameReceived;
			remoteControlClient.VideoPatchReceived += OnVideoPatchReceived;
			remoteControlClient.AudioFrameReceived += OnAudioFrameReceived;
			remoteControlClient.ClipboardTextReceived += OnClipboardTextReceived;
			remoteControlClient.ClipboardFilesOffered += OnClipboardFilesOffered;
			remoteControlClient.SessionStatusChanged += OnSessionStatusChanged;
			remoteControlClient.CursorShapeChanged += OnCursorShapeChanged;
			remoteControlClient.ScreenChanged += OnScreenChanged;
			remoteControlClient.PrivacyStatusChanged += OnPrivacyStatusChanged;
			remoteControlClient.Disconnected += OnDisconnected;

			PopulateScreenSelectOptions(remoteControlClient.Session.AllScreens, _screen.DeviceName);
			PrivacyShieldButton.IsEnabled = remoteControlClient.Session.PeerSupportsPrivacyShield;
			PrivacyShieldButton.Content = remoteControlClient.Session.PeerSupportsPrivacyShield
				? "隐私黑屏：关（防偷窥）"
				: "隐私黑屏：目标系统不支持";
			ActivityHistoryStore.RecordEvent("控制会话", remoteControlClient.Session.DeviceName, $"已建立加密远程控制（{_screen.Width}×{_screen.Height}）");
			if (remoteControlClient.Session.PeerSupportsAudio)
			{
				_audioChannel = RemoteAudioMixerPlayer.Shared.RegisterSource(remoteControlClient.Session.SessionId);
				_audioChannel.IsMuted = _audioMuted;
				AudioToggleButton.IsEnabled = true;
			}
			else
			{
				AudioToggleButton.Content = "声音: 对方版本不支持";
				AudioToggleButton.IsEnabled = false;
			}
			RemoteClipboardCoordinator.Shared.RegisterWindow(new RemoteClipboardCoordinator.WindowRegistration
			{
				Window = this,
				Handle = new WindowInteropHelper(this).EnsureHandle(),
				Client = remoteControlClient,
				StatusUpdater = UpdateReverseTransferStatus,
				OfferBannerUpdater = UpdateRemoteOfferBanner
			});
			_lastObservedClipboardText = ReadLocalClipboardText();
			_clipboardTimer.Start();
			_performanceTimer.Start();
			string refreshSuffix = _screen.RefreshHz > 0 ? $" @ {_screen.RefreshHz}Hz" : string.Empty;
			ScreenInfoText.Text = $"  ·  {_screen.DisplayName}  ·  {_screen.Width} × {_screen.Height}{refreshSuffix}";
			ConnectionStatusText.Text = "已安全连接";
			SendFileButton.IsEnabled = true;
			ConnectionDot.Fill = new SolidColorBrush(Color.FromRgb(58, 184, 137));
			ConnectingTitleText.Text = "正在接收远程画面";
			ConnectingHintText.Text = "已取得此电脑的独占控制权。新控制请求可以立即接管。";
			Focus();
			ScreenSurface.Focus();
			RefreshVideoProfileOptionLabels();
			SendSelectedVideoProfile();
			remoteControlClient.RunAsync();
		}
		catch (OperationCanceledException) when (_connectStop.IsCancellationRequested)
		{
		}
		catch (Exception ex2)
		{
			if (!_closing)
			{
				SetCaptureExcluded(excluded: false);
				ConnectionStatusText.Text = "连接失败";
				ConnectionDot.Fill = new SolidColorBrush(Color.FromRgb(222, 94, 94));
				ConnectingTitleText.Text = "没有连接上这台电脑";
				ConnectingHintText.Text = ex2.Message;
				ScreenInfoText.Text = $"  ·  {_peer.Address}  ·  请确认两台电脑在线且已配对";
			}
		}
	}

	private void SetCaptureExcluded(bool excluded)
	{
		if (_closing && excluded)
		{
			return;
		}
		nint handle = excluded
			? new WindowInteropHelper(this).EnsureHandle()
			: new WindowInteropHelper(this).Handle;
		if (handle == IntPtr.Zero)
		{
			return;
		}

		if (excluded)
		{
			uint preferred = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
				? WdaExcludeFromCapture
				: WdaMonitor;
			bool ok = SetWindowDisplayAffinity(handle, preferred);
			if (!ok && preferred == WdaExcludeFromCapture)
			{
				ok = SetWindowDisplayAffinity(handle, WdaMonitor);
			}
			if (ok && GetWindowDisplayAffinity(handle, out uint actual) && actual != WdaNone)
			{
				_captureExcluded = true;
			}
			else if (!ok)
			{
				PairingDiagnosticLog.Write("viewer-capture-affinity", null, new Win32Exception(Marshal.GetLastWin32Error()));
			}
		}
		else if (_captureExcluded)
		{
			if (SetWindowDisplayAffinity(handle, WdaNone))
			{
				_captureExcluded = false;
			}
			else
			{
				PairingDiagnosticLog.Write("viewer-capture-affinity", null, new Win32Exception(Marshal.GetLastWin32Error()));
			}
		}
	}

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

	private void OnAudioFrameReceived(RemoteAudioFrame frame)
	{
		if (!_closing)
		{
			_audioChannel?.EnqueueFrame(frame);
		}
	}

	private void QualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_videoUiReady || _updatingVideoProfileUi || _closing)
		{
			return;
		}
		string? selectedQualityTag = (QualityComboBox.SelectedItem as VideoProfileOptionItem)?.Tag;
		int currentFps = ParseSelectedFps();
		(int srcW, int srcH) = GetSourceScreenDimensions();
		var resolved = VideoProfilePolicy.ResolveOnQualityChanged(selectedQualityTag, currentFps, srcW, srcH);
		if (resolved.FpsAdjusted)
		{
			_updatingVideoProfileUi = true;
			try
			{
				SelectFpsComboItem(resolved.TargetFps);
			}
			finally
			{
				_updatingVideoProfileUi = false;
			}
		}
		ShowLinkageNotice(resolved.LinkageNotice);
		RefreshVideoProfileOptionLabels();
		SendSelectedVideoProfile();
	}

	private void FpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_videoUiReady || _updatingVideoProfileUi || _closing)
		{
			return;
		}
		string? currentQualityTag = (QualityComboBox.SelectedItem as VideoProfileOptionItem)?.Tag;
		int requestedFps = ParseSelectedFps();
		(int srcW, int srcH) = GetSourceScreenDimensions();
		var resolved = VideoProfilePolicy.ResolveOnFpsChanged(currentQualityTag, requestedFps, srcW, srcH);
		if (resolved.QualityAdjusted)
		{
			_updatingVideoProfileUi = true;
			try
			{
				SelectQualityComboItem(resolved.QualityTag);
			}
			finally
			{
				_updatingVideoProfileUi = false;
			}
		}
		ShowLinkageNotice(resolved.LinkageNotice);
		RefreshVideoProfileOptionLabels();
		SendSelectedVideoProfile();
	}

	private (int Width, int Height) GetSourceScreenDimensions()
	{
		return _screen != null ? (_screen.Width, _screen.Height) : (0, 0);
	}

	private void SelectQualityComboItem(string qualityTag)
	{
		foreach (VideoProfileOptionItem item in _qualityOptions)
		{
			if (item.Tag.Equals(qualityTag, StringComparison.OrdinalIgnoreCase) ||
				item.ShortLabel.Equals(qualityTag, StringComparison.OrdinalIgnoreCase))
			{
				QualityComboBox.SelectedItem = item;
				return;
			}
		}
	}

	private void SelectFpsComboItem(int fps)
	{
		string fpsText = fps.ToString();
		foreach (VideoProfileOptionItem item in _fpsOptions)
		{
			if (item.Tag.Equals(fpsText, StringComparison.OrdinalIgnoreCase))
			{
				FpsComboBox.SelectedItem = item;
				return;
			}
		}
	}

	private void ShowLinkageNotice(string? notice)
	{
		if (string.IsNullOrWhiteSpace(notice))
		{
			_linkageNotice = null;
			_linkageNoticeUntilTimestamp = 0L;
			return;
		}
		_linkageNotice = notice;
		_linkageNoticeUntilTimestamp = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 4L;
		if (PerformanceText != null && _captureIssue == null && _inputIssue == null)
		{
			PerformanceText.Text = notice;
			PerformanceText.ToolTip = notice;
		}
	}

	private void RefreshVideoProfileOptionLabels()
	{
		string? activeQualityTag = (QualityComboBox.SelectedItem as VideoProfileOptionItem)?.Tag;
		int activeFps = ParseSelectedFps();
		(int srcW, int srcH) = GetSourceScreenDimensions();
		VideoProfilePolicy.QualityTier activeTier = VideoProfilePolicy.ParseQualityTier(activeQualityTag);
		int effectiveMaxFps = VideoProfilePolicy.GetEffectiveMaxFps(activeTier, srcW, srcH);

		foreach (VideoProfileOptionItem item in _qualityOptions)
		{
			item.HintText = VideoProfilePolicy.FormatQualityHint(item.Tag, activeFps, srcW, srcH);
		}
		foreach (VideoProfileOptionItem item in _fpsOptions)
		{
			if (int.TryParse(item.Tag, out int itemFps))
			{
				item.HintText = VideoProfilePolicy.FormatFpsHint(itemFps, activeTier.Tag, srcW, srcH);
			}
		}

		string screenLimitHint = _screen != null
			? $"（对方原屏 {_screen.Width}×{_screen.Height}）"
			: string.Empty;
		QualityComboBox.ToolTip = $"当前画质：{activeTier.Label}（最高 {effectiveMaxFps} 帧{screenLimitHint}）· 切换画质时自动联动安全帧率";
		FpsComboBox.ToolTip = $"当前目标帧率：{activeFps} 帧（当前有效上限 {effectiveMaxFps} 帧）· 选更高帧率时自动切换匹配画质";
	}

	private void VideoProfileCombo_DropDownClosed(object? sender, EventArgs e)
	{
		if (!_closing && _client != null && _client.IsConnected)
		{
			_topOverlayHoldUntilTicks = Environment.TickCount64 + 600L;
			ScreenSurface.Focus();
		}
	}

	private void SendSelectedVideoProfile()
	{
		(int maxW, int maxH, int quality) = ParseSelectedQuality();
		int fps = ParseSelectedFps();
		_targetFpsSetting = fps;
		RemoteControlClient? client = _client;
		if (client != null && client.IsConnected)
		{
			SendCommand(new RemoteControlCommand(Guid.Empty, "video-profile", maxW, maxH, fps, quality, null, Pressed: false, 0L));
		}
	}

	private (int MaxWidth, int MaxHeight, int Quality) ParseSelectedQuality()
	{
		VideoProfilePolicy.QualityTier tier = VideoProfilePolicy.ParseQualityTier((QualityComboBox.SelectedItem as VideoProfileOptionItem)?.Tag);
		return (tier.MaxWidth, tier.MaxHeight, tier.Quality);
	}

	private int ParseSelectedFps()
	{
		if (FpsComboBox.SelectedItem is VideoProfileOptionItem item && int.TryParse(item.Tag, out int fps))
		{
			return VideoProfilePolicy.ClampSupportedFps(fps);
		}
		return 120;
	}

	private void CaptureVisibilityToggle_Click(object sender, RoutedEventArgs e)
	{
		_preventLocalCapture = !_preventLocalCapture;
		ApplyCaptureVisibilitySetting();
		if (_client != null && _client.IsConnected)
		{
			ScreenSurface.Focus();
		}
	}

	private void ApplyCaptureVisibilitySetting()
	{
		SetCaptureExcluded(excluded: _preventLocalCapture || _loopbackPaused);
		if (_preventLocalCapture)
		{
			CaptureVisibilityButton.Content = "本机截图：防抓屏开（点击恢复）";
			CaptureVisibilityButton.ToolTip = "当前已开启硬件防截屏（对本机截图/录屏隐藏窗口）；点击可恢复允许截图";
		}
		else
		{
			CaptureVisibilityButton.Content = "本机截图：允许（点击切换）";
			CaptureVisibilityButton.ToolTip = "当前允许本机截图工具截取此远程窗口；如需防截图或防套娃，可点击切换为隐身防抓屏";
		}
	}

	private void AudioToggle_Click(object sender, RoutedEventArgs e)
	{
		_audioMuted = !_audioMuted;
		if (_audioChannel != null)
		{
			_audioChannel.IsMuted = _audioMuted;
			if (_audioMuted)
			{
				_audioChannel.ClearBuffer();
			}
		}
		AudioToggleButton.Content = _audioMuted ? "声音: 关" : "声音: 开";
		AudioToggleButton.Background = new SolidColorBrush(_audioMuted ? Color.FromRgb(91, 53, 64) : Color.FromRgb(38, 51, 73));
		if (_client != null && _client.IsConnected)
		{
			SendCommand(new RemoteControlCommand(Guid.Empty, "audio-mute", 0, 0, 0, 0, null, Pressed: _audioMuted, 0L));
			ScreenSurface.Focus();
		}
	}

	private void FpsHudToggle_Click(object sender, RoutedEventArgs e)
	{
		_hudMode = (_hudMode + 1) % 3;
		UpdateHudToggleButtonLabel();
		ApplyHudVisibility();
		UpdateFrameRate(null, EventArgs.Empty);
		MoreActionsPopup.IsOpen = false;
		ScreenSurface.Focus();
	}

	private void UpdateHudToggleButtonLabel()
	{
		FpsHudToggleButton.Content = _hudMode switch
		{
			0 => "帧率浮标：详细（点击切极简）",
			1 => "帧率浮标：极简（点击隐藏）",
			_ => "帧率浮标：隐藏（点击恢复）"
		};
	}

	private void MoreActions_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = !MoreActionsPopup.IsOpen;
		RefreshOverlayBars();
	}

	private void MoreActionsPopup_Closed(object? sender, EventArgs e)
	{
		if (!_closing)
		{
			_topOverlayHoldUntilTicks = Environment.TickCount64 + 600L;
			RefreshOverlayBars();
		}
	}

	internal void PopulateScreenSelectOptions(IReadOnlyList<RemoteScreenInfo>? screens, string? activeDeviceName)
	{
		_activeScreenDeviceName = activeDeviceName;
		if (screens == null || screens.Count <= 1)
		{
			ScreenSwitchContainer.Visibility = Visibility.Collapsed;
			ScreenButtonsPanel.Children.Clear();
			return;
		}
		_updatingScreenUi = true;
		try
		{
			ScreenButtonsPanel.Children.Clear();
			int physicalCount = screens.Count(s => !string.Equals(s.DeviceName, DesktopCaptureService.AllScreensDeviceName, StringComparison.OrdinalIgnoreCase));
			bool compactNames = physicalCount >= 4;
			int physicalIndex = 0;

			for (int i = 0; i < screens.Count; i++)
			{
				RemoteScreenInfo screen = screens[i];
				bool isAll = string.Equals(screen.DeviceName, DesktopCaptureService.AllScreensDeviceName, StringComparison.OrdinalIgnoreCase);
				if (!isAll)
				{
					physicalIndex++;
				}
				string label = isAll
					? "全部"
					: (compactNames ? $"屏 {physicalIndex}" : $"显示器 {physicalIndex}");
				string refreshText = screen.RefreshHz > 0 ? $" @ {screen.RefreshHz}Hz" : string.Empty;
				string tooltip = $"{screen.DisplayName} · {screen.Width}×{screen.Height}{refreshText}（点击切换）";
				bool isSelected = string.Equals(screen.DeviceName, activeDeviceName, StringComparison.OrdinalIgnoreCase);

				Button chip = BuildScreenChipButton(screen.DeviceName, label, tooltip, isSelected);
				if (i < screens.Count - 1)
				{
					chip.Margin = new Thickness(0.0, 0.0, 2.0, 0.0);
				}
				ScreenButtonsPanel.Children.Add(chip);
			}
			ScreenSwitchContainer.Visibility = Visibility.Visible;
			UpdateScreenStripConstraint();
		}
		finally
		{
			_updatingScreenUi = false;
		}
	}

	private Button BuildScreenChipButton(string deviceName, string label, string tooltip, bool isSelected)
	{
		Button button = new Button
		{
			Tag = deviceName,
			Content = label,
			ToolTip = tooltip,
			FontSize = 11.0,
			Padding = new Thickness(8.0, 4.0, 8.0, 4.0),
			Height = 26.0,
			BorderThickness = new Thickness(0.0),
			Cursor = Cursors.Hand,
			VerticalContentAlignment = VerticalAlignment.Center
		};
		FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border));
		bd.Name = "ChipBd";
		bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(5.0));
		bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
		bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
		FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
		cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
		cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
		bd.AppendChild(cp);

		ControlTemplate tpl = new ControlTemplate(typeof(Button)) { VisualTree = bd };
		Trigger hoverTrigger = new Trigger { Property = IsMouseOverProperty, Value = true };
		hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(42, 58, 86)), "ChipBd"));
		tpl.Triggers.Add(hoverTrigger);
		button.Template = tpl;

		ApplyScreenChipVisual(button, isSelected);
		button.Click += ScreenChipButton_Click;
		return button;
	}

	private static void ApplyScreenChipVisual(Button button, bool isSelected)
	{
		if (isSelected)
		{
			button.Background = new SolidColorBrush(Color.FromRgb(45, 87, 204));
			button.Foreground = Brushes.White;
			button.FontWeight = FontWeights.SemiBold;
		}
		else
		{
			button.Background = Brushes.Transparent;
			button.Foreground = new SolidColorBrush(Color.FromRgb(186, 201, 222));
			button.FontWeight = FontWeights.Normal;
		}
	}

	private void UpdateActiveScreenButton(string? activeDeviceName)
	{
		_activeScreenDeviceName = activeDeviceName;
		foreach (UIElement child in ScreenButtonsPanel.Children)
		{
			if (child is Button btn && btn.Tag is string devName)
			{
				bool isSelected = string.Equals(devName, activeDeviceName, StringComparison.OrdinalIgnoreCase);
				ApplyScreenChipVisual(btn, isSelected);
				if (isSelected)
				{
					btn.BringIntoView();
				}
			}
		}
	}

	private void UpdateScreenStripConstraint()
	{
		if (ScreenSwitchContainer.Visibility != Visibility.Visible)
		{
			return;
		}
		double windowWidth = ActualWidth > 100.0 ? ActualWidth : Width;
		if (double.IsNaN(windowWidth) || windowWidth <= 0.0)
		{
			windowWidth = SystemParameters.WorkArea.Width;
		}
		double maxAllowed = _displayMode == RemoteWindowDisplayMode.CompactWindow && windowWidth < 1220.0
			? Math.Max(155.0, windowWidth - 820.0)
			: Math.Clamp(windowWidth * 0.34, 240.0, 560.0);
		ScreenSwitchScrollViewer.MaxWidth = maxAllowed;
	}

	private void ScreenSwitchScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
	{
		if (ScreenSwitchScrollViewer.ScrollableWidth > 0.5)
		{
			ScreenSwitchScrollViewer.ScrollToHorizontalOffset(ScreenSwitchScrollViewer.HorizontalOffset - e.Delta * 0.45);
			e.Handled = true;
		}
	}

	private async void ScreenChipButton_Click(object sender, RoutedEventArgs e)
	{
		if (_updatingScreenUi || _closing || _client == null || !_client.IsConnected)
		{
			return;
		}
		if (sender is Button btn && btn.Tag is string deviceName && !string.IsNullOrWhiteSpace(deviceName))
		{
			UpdateActiveScreenButton(deviceName);
			try
			{
				await _client.SwitchScreenAsync(deviceName);
			}
			catch
			{
			}
			ScreenSurface.Focus();
		}
	}

	private void OnScreenChanged(RemoteScreenInfo nextScreen)
	{
		if (_closing || Dispatcher.HasShutdownStarted)
		{
			return;
		}
		Dispatcher.BeginInvoke((Action)(() =>
		{
			if (_closing)
			{
				return;
			}
			_screen = nextScreen;
			UpdateActiveScreenButton(nextScreen.DeviceName);
			string refreshSuffix = nextScreen.RefreshHz > 0 ? $" @ {nextScreen.RefreshHz}Hz" : string.Empty;
			ScreenInfoText.Text = $"  ·  {nextScreen.DisplayName}  ·  {nextScreen.Width} × {nextScreen.Height}{refreshSuffix}";
			RefreshVideoProfileOptionLabels();
			SendSelectedVideoProfile();
			PulseTopOverlay(1800);
		}));
	}

	private void OnCursorShapeChanged(string shapeName)
	{
		if (_closing || Dispatcher.HasShutdownStarted)
		{
			return;
		}
		Dispatcher.BeginInvoke((Action)(() =>
		{
			if (_closing)
			{
				return;
			}
			ScreenSurface.Cursor = shapeName switch
			{
				"ibeam" => Cursors.IBeam,
				"hand" => Cursors.Hand,
				"sizewe" => Cursors.SizeWE,
				"sizens" => Cursors.SizeNS,
				"sizenwse" => Cursors.SizeNWSE,
				"sizenesw" => Cursors.SizeNESW,
				"sizeall" => Cursors.SizeAll,
				"wait" => Cursors.Wait,
				"appstarting" => Cursors.AppStarting,
				"cross" => Cursors.Cross,
				"no" => Cursors.No,
				_ => Cursors.Arrow
			};
		}));
	}

	private void OnPrivacyStatusChanged(bool active, string message)
	{
		if (_closing || Dispatcher.HasShutdownStarted)
		{
			return;
		}
		Dispatcher.BeginInvoke((Action)(() =>
		{
			if (_closing)
			{
				return;
			}
			_privacyShieldEnabled = active;
			PrivacyShieldButton.Content = active ? "隐私黑屏：开（防偷窥中）" : "隐私黑屏：关（防偷窥）";
			if (!string.IsNullOrWhiteSpace(message))
			{
				ShowLinkageNotice(message);
				UpdateFrameRate(null, EventArgs.Empty);
			}
		}));
	}

	private async void PrivacyShieldToggle_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = false;
		if (_client != null && _client.IsConnected)
		{
			try
			{
				await _client.SetPrivacyShieldAsync(!_privacyShieldEnabled);
			}
			catch
			{
			}
			ScreenSurface.Focus();
		}
	}

	private async void RemoteTaskMgr_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = false;
		if (_client != null && _client.IsConnected)
		{
			try { await _client.SendActionAsync("shortcut-taskmgr"); } catch { }
			ScreenSurface.Focus();
		}
	}

	private async void RemoteDesktopShortcut_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = false;
		if (_client != null && _client.IsConnected)
		{
			try { await _client.SendActionAsync("shortcut-desktop"); } catch { }
			ScreenSurface.Focus();
		}
	}

	private async void RemoteLock_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = false;
		if (_client != null && _client.IsConnected)
		{
			try { await _client.SendActionAsync("lock-workstation"); } catch { }
		}
	}

	private void FullscreenBarButton_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = false;
		ToggleTrueFullscreenMode();
	}

	internal void ToggleTrueFullscreenMode()
	{
		RemoteWindowDisplayMode next = _displayMode == RemoteWindowDisplayMode.TrueFullscreen
			? RemoteWindowDisplayMode.WindowedFullscreen
			: RemoteWindowDisplayMode.TrueFullscreen;
		SetDisplayMode(next);
		ScreenSurface.Focus();
	}

	private void FullscreenToggle_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = false;
		RemoteWindowDisplayMode next = _displayMode == RemoteWindowDisplayMode.WindowedFullscreen
			? RemoteWindowDisplayMode.CompactWindow
			: RemoteWindowDisplayMode.WindowedFullscreen;
		SetDisplayMode(next);
		ScreenSurface.Focus();
	}

	private void MinimizeWindow_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = false;
		WindowState = WindowState.Minimized;
	}

	private void UpdateSubtitleText()
	{
		string escTip = _holdEscToExit ? "长按 Esc 1秒退出" : "单击 Esc 退出";
		ToolbarSubtitleText.Text = _displayMode switch
		{
			RemoteWindowDisplayMode.TrueFullscreen => $"端到端加密 · 双击顶栏切窗口化全屏 · 支持拖拽文件/Ctrl+V · {escTip}",
			RemoteWindowDisplayMode.WindowedFullscreen => $"不遮任务栏模式 · 双击顶栏还原小窗 · 点右侧「全屏」沉浸铺满 · {escTip}",
			_ => $"按住顶栏拖动 · 双击铺满窗口工作区 · 点「全屏」沉浸全屏 · {escTip}"
		};
	}

	private static bool IsInteractiveToolbarControl(DependencyObject? source)
	{
		DependencyObject? cur = source;
		while (cur != null)
		{
			if (cur is System.Windows.Controls.Primitives.ButtonBase ||
				cur is ComboBox ||
				cur is ComboBoxItem ||
				cur is System.Windows.Controls.Primitives.TextBoxBase)
			{
				return true;
			}
			if (cur is FrameworkElement fe && fe.Name == nameof(TopOverlayBar))
			{
				break;
			}
			cur = VisualTreeHelper.GetParent(cur);
		}
		return false;
	}

	internal void HandleHeaderDoubleClickToggle()
	{
		_pendingHeaderDrag = false;
		if (MoreActionsPopup.IsOpen)
		{
			MoreActionsPopup.IsOpen = false;
		}
		RemoteWindowDisplayMode next = _displayMode switch
		{
			RemoteWindowDisplayMode.TrueFullscreen => RemoteWindowDisplayMode.WindowedFullscreen,
			RemoteWindowDisplayMode.WindowedFullscreen => RemoteWindowDisplayMode.CompactWindow,
			_ => RemoteWindowDisplayMode.WindowedFullscreen
		};
		SetDisplayMode(next);
		ScreenSurface.Focus();
	}

	private void TopOverlayBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (IsInteractiveToolbarControl(e.OriginalSource as DependencyObject))
		{
			return;
		}
		if (e.ClickCount >= 2)
		{
			HandleHeaderDoubleClickToggle();
			e.Handled = true;
			return;
		}
		if (e.ClickCount == 1 && _displayMode != RemoteWindowDisplayMode.TrueFullscreen)
		{
			_pendingHeaderDrag = true;
			_headerDragOrigin = e.GetPosition(TopOverlayBar);
			e.Handled = true;
		}
	}

	private void TopOverlayBar_MouseMove(object sender, MouseEventArgs e)
	{
		if (!_pendingHeaderDrag || _displayMode == RemoteWindowDisplayMode.TrueFullscreen || e.LeftButton != MouseButtonState.Pressed)
		{
			if (e.LeftButton != MouseButtonState.Pressed)
			{
				_pendingHeaderDrag = false;
			}
			return;
		}
		Point current = e.GetPosition(TopOverlayBar);
		// 放大拖动门槛，防止双击时因鼠标微幅晃动误触发 DragMove() 而吞掉第二次点击
		double dragThresholdX = Math.Max(10.0, SystemParameters.MinimumHorizontalDragDistance * 2.5);
		double dragThresholdY = Math.Max(10.0, SystemParameters.MinimumVerticalDragDistance * 2.5);
		if (Math.Abs(current.X - _headerDragOrigin.X) >= dragThresholdX ||
			Math.Abs(current.Y - _headerDragOrigin.Y) >= dragThresholdY)
		{
			_pendingHeaderDrag = false;
			if (_displayMode == RemoteWindowDisplayMode.WindowedFullscreen)
			{
				// 从工作区最大化拖出时自动还原小窗口并按比例对齐鼠标横向位置
				double ratioX = Math.Clamp(e.GetPosition(this).X / Math.Max(1.0, ActualWidth), 0.15, 0.85);
				Point screenPos = new Point(double.NaN, double.NaN);
				try
				{
					Point rawScreen = PointToScreen(e.GetPosition(this));
					PresentationSource? src = PresentationSource.FromVisual(this);
					double dpiX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
					double dpiY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
					screenPos = new Point(rawScreen.X / dpiX, rawScreen.Y / dpiY);
				}
				catch
				{
				}
				SetDisplayMode(RemoteWindowDisplayMode.CompactWindow);
				if (!double.IsNaN(screenPos.X))
				{
					Rect wa = SystemParameters.WorkArea;
					Left = Math.Clamp(screenPos.X - Width * ratioX, wa.Left - Width * 0.5, wa.Right - 140.0);
					Top = Math.Max(wa.Top, screenPos.Y - 24.0);
				}
			}
			try
			{
				DragMove();
			}
			catch
			{
			}
			e.Handled = true;
		}
	}

	private void TopOverlayBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		_pendingHeaderDrag = false;
	}

	private void Window_StateChanged(object? sender, EventArgs e)
	{
		if (_closing || _switchingWindowMode)
		{
			return;
		}
		if (_displayMode == RemoteWindowDisplayMode.CompactWindow && WindowState == WindowState.Maximized)
		{
			SetDisplayMode(RemoteWindowDisplayMode.WindowedFullscreen);
		}
		else if (_displayMode == RemoteWindowDisplayMode.WindowedFullscreen && WindowState == WindowState.Normal)
		{
			SetDisplayMode(RemoteWindowDisplayMode.CompactWindow);
		}
	}

	internal void SetFullscreenMode(bool fullscreen)
	{
		SetDisplayMode(fullscreen ? RemoteWindowDisplayMode.TrueFullscreen : RemoteWindowDisplayMode.WindowedFullscreen);
	}

	internal void SetDisplayMode(RemoteWindowDisplayMode nextMode)
	{
		if (_displayMode == RemoteWindowDisplayMode.CompactWindow &&
			nextMode != RemoteWindowDisplayMode.CompactWindow &&
			WindowState == WindowState.Normal &&
			Width >= 600.0 &&
			Height >= 400.0)
		{
			_lastWindowedBounds = new Rect(Left, Top, Width, Height);
		}

		if (ScreenSurface.IsMouseCaptured && _heldButtons.Count == 0)
		{
			ScreenSurface.ReleaseMouseCapture();
		}
		_displayMode = nextMode;
		_pendingHeaderDrag = false;
		_switchingWindowMode = true;
		try
		{
			if (nextMode == RemoteWindowDisplayMode.TrueFullscreen)
			{
				WindowChrome.SetWindowChrome(this, null);
				if (WindowState == WindowState.Maximized)
				{
					WindowState = WindowState.Normal;
				}
				WindowStyle = WindowStyle.None;
				ResizeMode = ResizeMode.NoResize;
				WindowState = WindowState.Maximized;
				ScreenSurface.Margin = new Thickness(0.0);
				WindowFrameOutline.Visibility = Visibility.Collapsed;
				_topOverlayHoldUntilTicks = Environment.TickCount64 + 450L;
				FullscreenBarButton.Content = "退出全屏";
				FullscreenBarButton.Background = new SolidColorBrush(Color.FromRgb(41, 78, 107));
				FullscreenBarButton.ToolTip = "退出沉浸全屏，切为不遮挡主控任务栏的窗口化全屏";
				FullscreenToggleButton.Content = "切换窗口化全屏（不遮任务栏）";
			}
			else if (nextMode == RemoteWindowDisplayMode.WindowedFullscreen)
			{
				WindowStyle = WindowStyle.None;
				ResizeMode = ResizeMode.CanResize;
				WindowChrome.SetWindowChrome(this, new WindowChrome
				{
					CaptionHeight = 0.0,
					CornerRadius = new CornerRadius(0.0),
					GlassFrameThickness = new Thickness(0.0),
					ResizeBorderThickness = new Thickness(0.0)
				});
				if (WindowState == WindowState.Maximized)
				{
					// 先退回 Normal 再最大化，强制触发系统重新读取 WM_GETMINMAXINFO（工作区 rcWork，绝不遮任务栏）
					WindowState = WindowState.Normal;
				}
				WindowState = WindowState.Maximized;
				ScreenSurface.Margin = new Thickness(0.0, 56.0, 0.0, 0.0);
				WindowFrameOutline.Visibility = Visibility.Collapsed;
				FullscreenBarButton.Content = "全屏";
				FullscreenBarButton.Background = new SolidColorBrush(Color.FromRgb(43, 79, 158));
				FullscreenBarButton.ToolTip = "进入全屏模式（铺满整个显示器并自动隐藏顶栏）";
				FullscreenToggleButton.Content = "还原为紧凑小窗口（或双击顶栏）";
			}
			else
			{
				WindowState = WindowState.Normal;
				WindowStyle = WindowStyle.None;
				ResizeMode = ResizeMode.CanResize;
				// 顶部拉伸边界设为 0，确保小窗口模式下鼠标移到顶栏最上沿也能 100% 灵敏拖动与双击最大化
				WindowChrome.SetWindowChrome(this, new WindowChrome
				{
					CaptionHeight = 0.0,
					CornerRadius = new CornerRadius(0.0),
					GlassFrameThickness = new Thickness(0.0),
					ResizeBorderThickness = new Thickness(6.0, 0.0, 6.0, 6.0)
				});
				Rect wa = SystemParameters.WorkArea;
				if (_lastWindowedBounds is Rect saved &&
					saved.Width >= MinWidth &&
					saved.Height >= MinHeight &&
					saved.Right > SystemParameters.VirtualScreenLeft + 120.0 &&
					saved.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 120.0 &&
					saved.Top >= SystemParameters.VirtualScreenTop - 16.0 &&
					saved.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100.0)
				{
					Width = saved.Width;
					Height = saved.Height;
					Left = saved.Left;
					Top = Math.Max(SystemParameters.VirtualScreenTop, saved.Top);
				}
				else
				{
					Width = Math.Clamp(Math.Round(wa.Width * 0.78), 1020.0, 1280.0);
					Height = Math.Clamp(Math.Round(wa.Height * 0.78), 600.0, 760.0);
					Left = wa.Left + Math.Max(0.0, (wa.Width - Width) / 2.0);
					Top = wa.Top + Math.Max(0.0, (wa.Height - Height) / 2.0);
				}
				ScreenSurface.Margin = new Thickness(0.0, 56.0, 0.0, 0.0);
				WindowFrameOutline.Visibility = Visibility.Visible;
				FullscreenBarButton.Content = "全屏";
				FullscreenBarButton.Background = new SolidColorBrush(Color.FromRgb(43, 79, 158));
				FullscreenBarButton.ToolTip = "进入全屏模式（铺满整个显示器并自动隐藏顶栏）";
				FullscreenToggleButton.Content = "切换窗口化全屏（或双击顶栏）";
			}
		}
		finally
		{
			_switchingWindowMode = false;
		}
		UpdateScreenStripConstraint();
		UpdateSubtitleText();
		RefreshOverlayBars();
	}

	private void Window_PreviewMouseMove(object sender, MouseEventArgs e)
	{
		if (_closing)
		{
			return;
		}
		Point pos = e.GetPosition(RootContainer);
		long now = Environment.TickCount64;
		double topHeight = TopOverlayBar.ActualHeight > 0.0 ? TopOverlayBar.ActualHeight : 56.0;

		// 仅保留顶部悬浮条唤出逻辑（远程画面内正在按住鼠标拖拽时不主动遮挡顶部）；底部任务栏区域保持绝对无遮挡
		bool pressingRemoteDrag = _heldButtons.Count > 0 || e.LeftButton == MouseButtonState.Pressed;
		if ((!pressingRemoteDrag && pos.Y <= 6.0) || (TopOverlayBar.Visibility == Visibility.Visible && pos.Y <= topHeight + 12.0))
		{
			_topOverlayHoldUntilTicks = now + 600L;
		}
		RefreshOverlayBars();
	}

	private void Window_MouseLeave(object sender, MouseEventArgs e)
	{
		if (_closing)
		{
			return;
		}
		long now = Environment.TickCount64;
		if (TopOverlayBar.Visibility == Visibility.Visible && !TopOverlayBar.IsMouseOver && !MoreActionsPopup.IsOpen)
		{
			_topOverlayHoldUntilTicks = Math.Min(_topOverlayHoldUntilTicks, now + 220L);
		}
	}

	private void OverlayTimer_Tick(object? sender, EventArgs e)
	{
		if (!_closing)
		{
			RefreshOverlayBars();
		}
	}

	private void PulseTopOverlay(int milliseconds = 2500)
	{
		_topOverlayHoldUntilTicks = Math.Max(_topOverlayHoldUntilTicks, Environment.TickCount64 + milliseconds);
		RefreshOverlayBars();
	}

	private void ShowTopTransferNotice(string text, int holdMs = 2600, bool revealTopBar = true)
	{
		TransferStatusText.Text = text;
		TransferStatusText.Visibility = Visibility.Visible;
		TransferStatusPanel.Visibility = Visibility.Visible;
		ToolbarSubtitleText.Visibility = Visibility.Collapsed;
		long until = Environment.TickCount64 + Math.Max(800, holdMs);
		_transferNoticeUntilTicks = Math.Max(_transferNoticeUntilTicks, until);
		if (revealTopBar)
		{
			_topOverlayHoldUntilTicks = Math.Max(_topOverlayHoldUntilTicks, until);
		}
		RefreshOverlayBars();
	}

	private void RefreshOverlayBars()
	{
		if (_closing)
		{
			return;
		}
		long now = Environment.TickCount64;
		bool transferActive = FileTransferProgressBar.Visibility == Visibility.Visible
			|| CancelTransferButton.Visibility == Visibility.Visible
			|| _fileSendStop != null;

		if (transferActive || now < _transferNoticeUntilTicks)
		{
			if (TransferStatusPanel.Visibility != Visibility.Visible)
			{
				TransferStatusPanel.Visibility = Visibility.Visible;
			}
			if (ToolbarSubtitleText.Visibility != Visibility.Collapsed)
			{
				ToolbarSubtitleText.Visibility = Visibility.Collapsed;
			}
		}
		else
		{
			if (TransferStatusPanel.Visibility != Visibility.Collapsed)
			{
				TransferStatusPanel.Visibility = Visibility.Collapsed;
				TransferStatusText.Visibility = Visibility.Collapsed;
				TransferStatusText.Text = string.Empty;
			}
			if (ToolbarSubtitleText.Visibility != Visibility.Visible)
			{
				ToolbarSubtitleText.Visibility = Visibility.Visible;
			}
		}

		bool disconnected = _client == null || !_client.IsConnected;
		bool comboOpen = QualityComboBox.IsDropDownOpen || FpsComboBox.IsDropDownOpen || MoreActionsPopup.IsOpen;
		bool hasVideo = _firstFrameReceived && RemoteImage.Source != null;
		bool trueFullscreen = _displayMode == RemoteWindowDisplayMode.TrueFullscreen;
		bool showTop = !trueFullscreen
			|| !hasVideo
			|| disconnected
			|| comboOpen
			|| transferActive
			|| TopOverlayBar.IsMouseOver
			|| now < _topOverlayHoldUntilTicks;

		Visibility targetTopVis = showTop ? Visibility.Visible : Visibility.Collapsed;
		if (TopOverlayBar.Visibility != targetTopVis)
		{
			TopOverlayBar.Visibility = targetTopVis;
		}

		Visibility handleVis = (!trueFullscreen || showTop) ? Visibility.Collapsed : Visibility.Visible;
		if (TopCenterHandle.Visibility != handleVis)
		{
			TopCenterHandle.Visibility = handleVis;
		}

		double hudTopMargin = showTop ? 66.0 : 12.0;
		if (Math.Abs(TopLeftHudBorder.Margin.Top - hudTopMargin) > 0.5)
		{
			TopLeftHudBorder.Margin = new Thickness(14.0, hudTopMargin, 0.0, 0.0);
		}
	}

	private void ApplyHudVisibility()
	{
		bool hasWarning = _captureIssue != null || _inputIssue != null || _audioIssue != null;
		bool showText = _hudMode != 2 || hasWarning;
		HudFpsPanel.Visibility = showText ? Visibility.Visible : Visibility.Collapsed;
		if (showText)
		{
			TopLeftHudBorder.Background = new SolidColorBrush(Color.FromArgb(184, 13, 21, 36));
			TopLeftHudBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 69, 98));
			TopLeftHudBorder.BorderThickness = new Thickness(1);
			TopLeftHudBorder.Padding = new Thickness(10, 5, 10, 5);
			LoopbackBeaconPanel.Margin = new Thickness(8, 0, 0, 0);
		}
		else
		{
			TopLeftHudBorder.Background = Brushes.Transparent;
			TopLeftHudBorder.BorderThickness = new Thickness(0);
			TopLeftHudBorder.Padding = new Thickness(0);
			LoopbackBeaconPanel.Margin = new Thickness(0);
		}
	}

	private void OnFrameReceived(RemoteVideoFrame frame)
	{
		if (_closing)
		{
			return;
		}
		lock (_frameGate)
		{
			if (_closing)
			{
				return;
			}
			// 全屏帧到达时可直接清理积压的旧帧与旧局部更新，消除延迟堆积
			ClearPendingVideoQueueLocked();
			_videoQueue.Enqueue(new PendingVideoUpdate(frame, null));
		}
		Interlocked.Exchange(ref _lastFrameTimestamp, Stopwatch.GetTimestamp());
		if (Interlocked.CompareExchange(ref _frameWorkerActive, 1, 0) == 0)
		{
			ProcessLatestFramesAsync();
		}
	}

	private void OnVideoPatchReceived(RemoteVideoPatchFrame patchFrame)
	{
		if (_closing)
		{
			return;
		}
		lock (_frameGate)
		{
			if (_closing)
			{
				return;
			}
			_videoQueue.Enqueue(new PendingVideoUpdate(null, patchFrame));
		}
		Interlocked.Exchange(ref _lastFrameTimestamp, Stopwatch.GetTimestamp());
		if (Interlocked.CompareExchange(ref _frameWorkerActive, 1, 0) == 0)
		{
			ProcessLatestFramesAsync();
		}
	}

	private void ClearPendingVideoQueueLocked()
	{
		_videoQueue.Clear();
	}

	private void UpdateFrameRate(object? sender, EventArgs e)
	{
		if (!_closing)
		{
			RemoteControlClient? client = _client;
			if (client == null || !client.IsConnected)
			{
				HudDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
				PerformanceText.Text = "连接已断开";
				ApplyHudVisibility();
				return;
			}
			int value = Interlocked.Exchange(ref _fpsWindowFrames, 0);
			long num = Interlocked.Read(in _lastFrameTimestamp);
			bool flag = num != 0L && Stopwatch.GetElapsedTime(num).TotalSeconds < 3.0;
			string gpuLabel = FormatGpuCapabilityLabel(client);
			string qualityLabel = (QualityComboBox.SelectedItem as VideoProfileOptionItem)?.ShortLabel ?? "1080p";
			string refreshCapHint = (_screen != null && _screen.RefreshHz > 0 && _targetFpsSetting > _screen.RefreshHz)
				? $" · 被控屏 {_screen.RefreshHz}Hz"
				: string.Empty;
			string rttText = client.PingRttMs > 0 ? $" · {client.PingRttMs,2}ms" : string.Empty;
			string bwText = client.CurrentBandwidthMbps > 0.05 ? $" · {client.CurrentBandwidthMbps:0.0} Mbps" : string.Empty;
			string? activeNotice = (_linkageNotice != null && Stopwatch.GetTimestamp() < _linkageNoticeUntilTimestamp)
				? _linkageNotice
				: null;
			string? issue = _captureIssue ?? _inputIssue ?? _audioIssue;
			HudDot.Fill = new SolidColorBrush(issue != null ? Color.FromRgb(232, 170, 84) : Color.FromRgb(58, 184, 137));
			if (issue != null || activeNotice != null)
			{
				PerformanceText.Text = issue ?? activeNotice!;
			}
			else if (!flag)
			{
				PerformanceText.Text = "正在等待远程电脑发送画面…";
			}
			else if (_hudMode == 1)
			{
				PerformanceText.Text = $"{value,3}/{_targetFpsSetting} FPS{rttText}";
			}
			else
			{
				PerformanceText.Text = $"{value,3}/{_targetFpsSetting} FPS · {qualityLabel}{refreshCapHint}{rttText}{bwText} · {gpuLabel}";
			}
			PerformanceText.ToolTip = PerformanceText.Text;
			ApplyHudVisibility();
		}
	}

	private string FormatGpuCapabilityLabel(RemoteControlClient client)
	{
		if (client.Session.PeerSupportsGpuVideo && !string.IsNullOrWhiteSpace(client.Session.PeerGpuName))
		{
			return $"GPU 加速 ({client.Session.PeerGpuName})";
		}
		if (_localGpuRenderSupported && !string.IsNullOrWhiteSpace(_localGpuName))
		{
			return $"本机 GPU 渲染 ({_localGpuName})";
		}
		return "局域网连接";
	}

	private async Task ProcessLatestFramesAsync()
	{
		while (true)
		{
			PendingVideoUpdate item;
			lock (_frameGate)
			{
				if (_closing || _videoQueue.Count == 0)
				{
					if (_closing)
					{
						ClearPendingVideoQueueLocked();
					}
					Interlocked.Exchange(ref _frameWorkerActive, 0);
					break;
				}
				item = _videoQueue.Dequeue();
			}

			try
			{
				if (item.FullFrame != null)
				{
					RemoteVideoFrame frame = item.FullFrame;
					int stride = frame.Width * 4;
					int needed = checked(stride * frame.Height);
					if (_fullDecodeScratch.Length < needed)
					{
						_fullDecodeScratch = new byte[needed];
					}
					bool loopbackActive = await Task.Run(() =>
					{
						DecodeJpegToBgr32(frame.JpegBytes, frame.Width, frame.Height, _fullDecodeScratch, stride);
						return EvaluateLoopbackGuardState(_fullDecodeScratch, frame.Width, frame.Height, stride);
					});
					_scratchWidth = frame.Width;
					_scratchHeight = frame.Height;
					if (_closing || ((DispatcherObject)this).Dispatcher.HasShutdownStarted)
					{
						continue;
					}
					Int32Rect[] fullRect = [new Int32Rect(0, 0, frame.Width, frame.Height)];
					await ((DispatcherObject)this).Dispatcher.InvokeAsync((Action)(() =>
					{
						if (_closing)
						{
							return;
						}
						RemoteControlClient? client = _client;
						if (client == null || !client.IsConnected)
						{
							return;
						}
						if (loopbackActive)
						{
							ShowLoopbackGuard();
							UpdateConnectionStatus();
							return;
						}
						HideLoopbackGuardIfVisible();
						if (_canvasBitmap == null || _canvasBitmap.PixelWidth != frame.Width || _canvasBitmap.PixelHeight != frame.Height)
						{
							_canvasBitmap = new WriteableBitmap(frame.Width, frame.Height, 96.0, 96.0, PixelFormats.Bgr32, null);
							RemoteImage.Source = _canvasBitmap;
							if (_client?.Session != null && _screen != null)
							{
								string refreshSuffix = _screen.RefreshHz > 0 ? $" @ {_screen.RefreshHz}Hz" : string.Empty;
								ScreenInfoText.Text = (frame.Width == _screen.Width && frame.Height == _screen.Height)
									? $"  ·  {_screen.DisplayName}  ·  {frame.Width} × {frame.Height}{refreshSuffix}"
									: $"  ·  {_screen.DisplayName}  ·  {frame.Width} × {frame.Height} (原屏 {_screen.Width} × {_screen.Height}{refreshSuffix})";
							}
						}
						CopyRectsToWriteableBitmap(_canvasBitmap, _fullDecodeScratch, stride, fullRect);
						ConnectingPanel.Visibility = Visibility.Collapsed;
						if (!_firstFrameReceived)
						{
							_firstFrameReceived = true;
							_topOverlayHoldUntilTicks = Environment.TickCount64 + 650L;
							RefreshOverlayBars();
						}
						UpdateConnectionStatus();
						Interlocked.Increment(ref _fpsWindowFrames);
					}), (DispatcherPriority)7);
				}
				else if (item.PatchFrame != null)
				{
					RemoteVideoPatchFrame patchFrame = item.PatchFrame;
					if (_scratchWidth != patchFrame.FullWidth || _scratchHeight != patchFrame.FullHeight)
					{
						continue;
					}
					int fullStride = patchFrame.FullWidth * 4;
					int fullNeeded = checked(fullStride * patchFrame.FullHeight);
					if (_fullDecodeScratch.Length < fullNeeded)
					{
						continue;
					}

					// 将同一批到达队列的连续增量补丁合并到后台画布中，减少 UI 线程调度与 BackBuffer 锁定次数
					List<RemoteVideoPatchFrame> batch = new List<RemoteVideoPatchFrame>(4) { patchFrame };
					lock (_frameGate)
					{
						while (batch.Count < 4 && _videoQueue.Count > 0)
						{
							PendingVideoUpdate peek = _videoQueue.Peek();
							if (peek.FullFrame != null || peek.PatchFrame == null ||
								peek.PatchFrame.FullWidth != patchFrame.FullWidth ||
								peek.PatchFrame.FullHeight != patchFrame.FullHeight)
							{
								break;
							}
							batch.Add(_videoQueue.Dequeue().PatchFrame!);
						}
					}

					(List<Int32Rect> dirtyRects, bool loopbackActive) = await Task.Run(() =>
					{
						List<Int32Rect> rects = new List<Int32Rect>(16);
						foreach (RemoteVideoPatchFrame pf in batch)
						{
							DecodePatchFrameIntoScratch(pf, _fullDecodeScratch, fullStride, rects);
						}
						bool hit = EvaluateLoopbackGuardState(_fullDecodeScratch, patchFrame.FullWidth, patchFrame.FullHeight, fullStride);
						return (rects, hit);
					});
					if (_closing || ((DispatcherObject)this).Dispatcher.HasShutdownStarted)
					{
						continue;
					}
					await ((DispatcherObject)this).Dispatcher.InvokeAsync((Action)(() =>
					{
						if (_closing)
						{
							return;
						}
						RemoteControlClient? client = _client;
						if (client == null || !client.IsConnected)
						{
							return;
						}
						if (loopbackActive)
						{
							ShowLoopbackGuard();
							UpdateConnectionStatus();
							return;
						}
						HideLoopbackGuardIfVisible();
						if (_canvasBitmap == null || _canvasBitmap.PixelWidth != patchFrame.FullWidth || _canvasBitmap.PixelHeight != patchFrame.FullHeight)
						{
							return;
						}
						CopyRectsToWriteableBitmap(_canvasBitmap, _fullDecodeScratch, fullStride, dirtyRects);
						ConnectingPanel.Visibility = Visibility.Collapsed;
						UpdateConnectionStatus();
						Interlocked.Add(ref _fpsWindowFrames, batch.Count);
					}), (DispatcherPriority)7);
				}
			}
			catch (Exception ex)
			{
				Exception ex2 = ex;
				if (!_closing && !((DispatcherObject)this).Dispatcher.HasShutdownStarted)
				{
					await ((DispatcherObject)this).Dispatcher.InvokeAsync((Action)(() =>
					{
						ConnectingTitleText.Text = "画面解码失败";
						ConnectingHintText.Text = ex2.Message;
						ConnectingPanel.Visibility = Visibility.Visible;
					}));
				}
			}
		}
	}

	internal static unsafe void DecodePatchFrameIntoScratch(
		RemoteVideoPatchFrame patchFrame,
		byte[] scratch,
		int fullStride,
		List<Int32Rect> dirtyRects)
	{
		int count = patchFrame.Patches.Count;
		if (count == 0)
		{
			return;
		}
		fixed (byte* basePtr = scratch)
		{
			nint baseInt = (nint)basePtr;
			if (count == 1)
			{
				VideoPatchRect p = patchFrame.Patches[0];
				DecodeJpegToPtr(p.JpegBytes, p.Width, p.Height, IntPtr.Add(baseInt, checked(p.Y * fullStride + p.X * 4)), fullStride);
				dirtyRects.Add(new Int32Rect(p.X, p.Y, p.Width, p.Height));
			}
			else
			{
				Parallel.For(0, count, i =>
				{
					VideoPatchRect p = patchFrame.Patches[i];
					DecodeJpegToPtr(p.JpegBytes, p.Width, p.Height, IntPtr.Add(baseInt, checked(p.Y * fullStride + p.X * 4)), fullStride);
				});
				for (int i = 0; i < count; i++)
				{
					VideoPatchRect p = patchFrame.Patches[i];
					dirtyRects.Add(new Int32Rect(p.X, p.Y, p.Width, p.Height));
				}
			}
		}
	}

	private static void DecodeJpegToPtr(byte[] jpegBytes, int expectedWidth, int expectedHeight, nint destPtr, int stride)
	{
		int requiredBytes = checked((expectedHeight - 1) * stride + expectedWidth * 4);
		using MemoryStream streamSource = new MemoryStream(jpegBytes, writable: false);
		BitmapFrame frame = BitmapFrame.Create(streamSource, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
		if (frame.PixelWidth != expectedWidth || frame.PixelHeight != expectedHeight)
		{
			throw new InvalidDataException("画面帧像素尺寸与协商结果不匹配。");
		}
		BitmapSource source = frame;
		if (source.Format != PixelFormats.Bgr32 && source.Format != PixelFormats.Bgra32)
		{
			source = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0.0);
		}
		source.CopyPixels(Int32Rect.Empty, destPtr, requiredBytes, stride);
	}

	private static void DecodeJpegToBgr32(byte[] jpegBytes, int expectedWidth, int expectedHeight, byte[] destPixels, int stride)
	{
		int requiredBytes = checked(stride * expectedHeight);
		if (destPixels.Length < requiredBytes)
		{
			throw new ArgumentException("目标像素缓冲区长度不足。", nameof(destPixels));
		}
		using MemoryStream streamSource = new MemoryStream(jpegBytes, writable: false);
		BitmapFrame frame = BitmapFrame.Create(streamSource, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
		if (frame.PixelWidth != expectedWidth || frame.PixelHeight != expectedHeight)
		{
			throw new InvalidDataException("画面帧像素尺寸与协商结果不匹配。");
		}
		BitmapSource source = frame;
		if (source.Format != PixelFormats.Bgr32 && source.Format != PixelFormats.Bgra32)
		{
			source = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0.0);
		}
		source.CopyPixels(destPixels, stride, 0);
	}

	internal static unsafe void CopyRectsToWriteableBitmap(
		WriteableBitmap bitmap,
		byte[] scratch,
		int fullStride,
		IReadOnlyList<Int32Rect> dirtyRects)
	{
		if (dirtyRects.Count == 0)
		{
			return;
		}
		int maxW = bitmap.PixelWidth;
		int maxH = bitmap.PixelHeight;
		bitmap.Lock();
		try
		{
			byte* dstBase = (byte*)bitmap.BackBuffer;
			int dstStride = bitmap.BackBufferStride;
			fixed (byte* srcBase = scratch)
			{
				if (dirtyRects.Count == 1 &&
					dirtyRects[0].X == 0 && dirtyRects[0].Y == 0 &&
					dirtyRects[0].Width == maxW && dirtyRects[0].Height == maxH &&
					dstStride == fullStride)
				{
					long totalBytes = (long)fullStride * maxH;
					Buffer.MemoryCopy(srcBase, dstBase, totalBytes, totalBytes);
					bitmap.AddDirtyRect(dirtyRects[0]);
					return;
				}

				for (int i = 0; i < dirtyRects.Count; i++)
				{
					Int32Rect r = dirtyRects[i];
					if (r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 || r.X + r.Width > maxW || r.Y + r.Height > maxH)
					{
						continue;
					}
					long rowCopyBytes = (long)r.Width * 4;
					for (int row = 0; row < r.Height; row++)
					{
						int y = r.Y + row;
						Buffer.MemoryCopy(srcBase + y * fullStride + r.X * 4, dstBase + y * dstStride + r.X * 4, rowCopyBytes, rowCopyBytes);
					}
					bitmap.AddDirtyRect(r);
				}
			}
		}
		finally
		{
			bitmap.Unlock();
		}
	}

	private bool EvaluateLoopbackGuardState(byte[] bgra, int width, int height, int stride)
	{
		if (_ignoreLoopbackDetection)
		{
			_loopbackPaused = false;
			return false;
		}
		// 正常运行期按时间门控每 250ms 扫描一次光学信标（彻底消除高刷下每帧 ~2ms 全图扫像素负载）；疑似命中或熔断中逐帧复核
		long nowTs = Stopwatch.GetTimestamp();
		if (!_loopbackPaused && _loopbackHitStreak == 0 && _lastLoopbackScanTimestamp != 0L && Stopwatch.GetElapsedTime(_lastLoopbackScanTimestamp, nowTs).TotalMilliseconds < 250.0)
		{
			return false;
		}
		_lastLoopbackScanTimestamp = nowTs;
		if (ContainsLoopbackBeacon(bgra, width, height, stride))
		{
			_loopbackCleanStreak = 0;
			_loopbackHitStreak++;
			if (_loopbackHitStreak >= 2)
			{
				_loopbackPaused = true;
			}
		}
		else
		{
			_loopbackHitStreak = 0;
			if (_loopbackPaused)
			{
				_loopbackCleanStreak++;
				if (_loopbackCleanStreak >= 2)
				{
					_loopbackPaused = false;
				}
			}
		}
		return _loopbackPaused;
	}

	private void HideLoopbackGuardIfVisible()
	{
		if (LoopbackGuardOverlay.Visibility == Visibility.Visible)
		{
			LoopbackGuardOverlay.Visibility = Visibility.Collapsed;
			SetCaptureExcluded(excluded: _preventLocalCapture);
		}
	}

	private void ShowLoopbackGuard()
	{
		if (LoopbackGuardOverlay.Visibility != Visibility.Visible)
		{
			LoopbackGuardOverlay.Visibility = Visibility.Visible;
			ConnectingPanel.Visibility = Visibility.Collapsed;
			SetCaptureExcluded(excluded: true);
			ReleaseHeldInput();
		}
	}

	private void MinimizeFromLoopback_Click(object sender, RoutedEventArgs e)
	{
		WindowState = WindowState.Minimized;
	}

	private void ResumeFromLoopback_Click(object sender, RoutedEventArgs e)
	{
		_ignoreLoopbackDetection = true;
		_loopbackPaused = false;
		_loopbackHitStreak = 0;
		_loopbackCleanStreak = 0;
		LoopbackGuardOverlay.Visibility = Visibility.Collapsed;
		SetCaptureExcluded(excluded: _preventLocalCapture);
		UpdateConnectionStatus();
	}

	/// <summary>
	/// 极速扫描 BGRA32 画面中是否出现了被远程回传的本控制端 4 色防套娃光学信标（深底 + 品红/青/黄/绿）。
	/// 兼容任意桌面缩放比例及 JPEG YUV 4:2:0 有损压缩带来的边缘混色。
	/// </summary>
	internal static bool ContainsLoopbackBeacon(byte[] bgra, int width, int height, int stride)
	{
		if (bgra == null || width < 32 || height < 16 || stride < width * 4 || bgra.Length < (height - 1) * stride + width * 4)
		{
			return false;
		}

		for (int y = 2; y < height - 2; y += 2)
		{
			int rowOffset = y * stride;
			for (int x = 3; x < width - 10; x += 2)
			{
				int p = rowOffset + x * 4;
				if (!IsBeaconMagenta(bgra[p], bgra[p + 1], bgra[p + 2]))
				{
					continue;
				}

				// 确定当前品红段起止中心
				int leftX = x;
				int minLeft = Math.Max(0, x - 26);
				while (leftX > minLeft)
				{
					int prev = rowOffset + (leftX - 1) * 4;
					if (!IsBeaconMagenta(bgra[prev], bgra[prev + 1], bgra[prev + 2]))
					{
						break;
					}
					leftX--;
				}

				int rightX = x + 1;
				int maxRight = Math.Min(width, leftX + 28);
				while (rightX < maxRight)
				{
					int next = rowOffset + rightX * 4;
					if (!IsBeaconMagenta(bgra[next], bgra[next + 1], bgra[next + 2]))
					{
						break;
					}
					rightX++;
				}

				int magSpan = rightX - leftX;
				if (magSpan < 1 || magSpan > 28)
				{
					x = rightX;
					continue;
				}

				// 验证左侧或上/下邻域存在深色控制栏背景
				bool darkContext = false;
				if (leftX >= 2)
				{
					int lp = rowOffset + Math.Max(0, leftX - 2) * 4;
					darkContext = IsDarkHeader(bgra[lp], bgra[lp + 1], bgra[lp + 2]);
				}
				if (!darkContext && leftX >= 4)
				{
					int lp2 = rowOffset + Math.Max(0, leftX - 4) * 4;
					darkContext = IsDarkHeader(bgra[lp2], bgra[lp2 + 1], bgra[lp2 + 2]);
				}
				if (!darkContext && y >= 3)
				{
					int tp = (y - Math.Clamp(magSpan, 2, 10)) * stride + ((leftX + rightX) / 2) * 4;
					if (tp >= 0)
					{
						darkContext = IsDarkHeader(bgra[tp], bgra[tp + 1], bgra[tp + 2]);
					}
				}
				if (!darkContext)
				{
					x = rightX;
					continue;
				}

				int c1 = (leftX + rightX - 1) / 2;
				// 从品红结尾附近向右搜索青色块中心
				if (!TryFindColorSpanCenter(bgra, rowOffset, width, rightX, Math.Min(width, rightX + 26), IsBeaconCyan, out int c2, out int right2))
				{
					x = rightX;
					continue;
				}

				int step = c2 - c1;
				if (step < 2 || step > 28)
				{
					x = right2;
					continue;
				}

				// 按真实测量步长向右搜索第 3 块（亮黄）与第 4 块（翠绿）
				int search3From = Math.Max(right2 - 1, c2 + Math.Max(1, step / 2));
				int search3To = Math.Min(width, c2 + step + Math.Max(4, step));
				if (!TryFindColorSpanCenter(bgra, rowOffset, width, search3From, search3To, IsBeaconYellow, out int c3, out int right3))
				{
					x = right2;
					continue;
				}

				int step2 = c3 - c2;
				if (Math.Abs(step2 - step) > Math.Max(3, step / 2))
				{
					x = right3;
					continue;
				}

				int search4From = Math.Max(right3 - 1, c3 + Math.Max(1, step / 2));
				int search4To = Math.Min(width, c3 + step + Math.Max(4, step));
				if (TryFindColorSpanCenter(bgra, rowOffset, width, search4From, search4To, IsBeaconGreen, out int c4, out _))
				{
					int step3 = c4 - c3;
					if (Math.Abs(step3 - step) <= Math.Max(3, step / 2))
					{
						return true;
					}
				}

				x = rightX;
			}
		}

		return false;
	}

	private static bool TryFindColorSpanCenter(
		byte[] bgra,
		int rowOffset,
		int width,
		int fromX,
		int toX,
		Func<byte, byte, byte, bool> predicate,
		out int centerX,
		out int spanEnd)
	{
		centerX = 0;
		spanEnd = fromX;
		int limit = Math.Min(width, toX);
		for (int x = Math.Max(0, fromX); x < limit; x++)
		{
			int idx = rowOffset + x * 4;
			if (!predicate(bgra[idx], bgra[idx + 1], bgra[idx + 2]))
			{
				continue;
			}
			int end = x + 1;
			int spanLimit = Math.Min(width, x + 28);
			while (end < spanLimit)
			{
				int nidx = rowOffset + end * 4;
				if (!predicate(bgra[nidx], bgra[nidx + 1], bgra[nidx + 2]))
				{
					break;
				}
				end++;
			}
			centerX = (x + end - 1) / 2;
			spanEnd = end;
			return true;
		}
		return false;
	}

	private static bool IsBeaconMagenta(byte b, byte g, byte r) => r >= 145 && b >= 120 && g <= 130 && (r - g) >= 50 && (b - g) >= 35;
	private static bool IsBeaconCyan(byte b, byte g, byte r) => g >= 135 && b >= 125 && r <= 140 && (g - r) >= 45 && (b - r) >= 40;
	private static bool IsBeaconYellow(byte b, byte g, byte r) => r >= 145 && g >= 130 && b <= 145 && (r - b) >= 45 && (g - b) >= 35;
	private static bool IsBeaconGreen(byte b, byte g, byte r) => g >= 125 && r <= 145 && b <= 155 && (g - r) >= 40 && (g - b) >= 30;
	private static bool IsDarkHeader(byte b, byte g, byte r) => r <= 95 && g <= 105 && b <= 130;

	private void OnSessionStatusChanged(RemoteControlCommand command)
	{
		if (_closing || ((DispatcherObject)this).Dispatcher.HasShutdownStarted)
		{
			return;
		}
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (!_closing)
			{
				RemoteControlClient? client = _client;
				if (client != null && client.IsConnected)
				{
					if (command.Type == "capture-status")
					{
						_captureIssue = command.Text;
					}
					else if (command.Type == "input-status")
					{
						_inputIssue = command.Text;
					}
					else if (command.Type == "audio-status")
					{
						_audioIssue = command.Text;
						AudioToggleButton.ToolTip = string.IsNullOrWhiteSpace(_audioIssue)
							? "切换播放这台远程电脑的声音（多开控制窗口时全部自动低延迟混音播放）"
							: _audioIssue;
					}
					ApplyHudVisibility();
					UpdateConnectionStatus();
					string captureIssue = _captureIssue;
					if (captureIssue != null && RemoteImage.Source == null)
					{
						ConnectingTitleText.Text = "正在恢复远程画面";
						ConnectingHintText.Text = captureIssue;
						ConnectingPanel.Visibility = Visibility.Visible;
					}
				}
			}
		}), Array.Empty<object>());
	}

	private void UpdateConnectionStatus()
	{
		string text;
		if (_loopbackPaused && !_ignoreLoopbackDetection)
		{
			text = "检测到画面循环嵌套 · 已暂停";
		}
		else if (_captureIssue != null)
		{
			text = "远程画面异常";
		}
		else if (_inputIssue != null)
		{
			text = "目标电脑限制键鼠输入";
		}
		else
		{
			text = ((RemoteImage.Source != null) ? "实时画面" : "等待画面");
		}
		if (!string.Equals(ConnectionStatusText.Text, text, StringComparison.Ordinal))
		{
			ConnectionStatusText.Text = text;
		}
		string? tip = _captureIssue ?? _inputIssue;
		if (!Equals(ConnectionStatusText.ToolTip, tip))
		{
			ConnectionStatusText.ToolTip = tip;
		}
	}

	private void OnDisconnected(string reason)
	{
		if (_closing || ((DispatcherObject)this).Dispatcher.HasShutdownStarted)
		{
			return;
		}
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (!_closing)
			{
				RemoteImage.Source = null;
				_canvasBitmap = null;
				_scratchWidth = 0;
				_scratchHeight = 0;
				_loopbackHitStreak = 0;
				_loopbackCleanStreak = 0;
				_loopbackPaused = false;
				LoopbackGuardOverlay.Visibility = Visibility.Collapsed;
				lock (_frameGate)
				{
					ClearPendingVideoQueueLocked();
				}
				SetCaptureExcluded(excluded: false);
				ConnectionStatusText.Text = (reason.Contains("接管", StringComparison.Ordinal) ? "控制权已被接管" : "连接已断开");
				ConnectionDot.Fill = new SolidColorBrush(Color.FromRgb(222, 94, 94));
				ConnectingTitleText.Text = (reason.Contains("接管", StringComparison.Ordinal) ? "另一台电脑已接管控制" : "远程连接已结束");
				ConnectingHintText.Text = reason;
				ConnectingPanel.Visibility = Visibility.Visible;
				SendFileButton.IsEnabled = false;
				AudioToggleButton.IsEnabled = false;
				_audioChannel?.Dispose();
				_audioChannel = null;
				SaveRemoteFilesButton.Visibility = Visibility.Collapsed;
				RemoteClipboardCoordinator.Shared.UnregisterWindow(this, _client);
				_pendingRemoteClipboard = null;
				ReleaseHeldInput();
				_firstFrameReceived = false;
				RefreshOverlayBars();
			}
		}), Array.Empty<object>());
	}

	private void ClipboardTimer_Tick(object? sender, EventArgs e)
	{
		if (!IsActive || _client == null || !_client.IsConnected || LocalClipboardHasFiles())
		{
			return;
		}
		string text = ReadLocalClipboardText();
		if (text != null && !string.Equals(text, _lastObservedClipboardText, StringComparison.Ordinal))
		{
			_lastObservedClipboardText = text;
			if (Encoding.UTF8.GetByteCount(text) > 1048576)
			{
				PerformanceText.Text = "剪贴板文本超过 1 MiB，本次未同步";
			}
			else if (!string.Equals(text, _lastRemoteClipboardText, StringComparison.Ordinal))
			{
				SendCommand(new RemoteControlCommand(Guid.Empty, "clipboard-publish", 0, 0, 0, 0, null, Pressed: false, ++_clipboardSequence, text));
			}
		}
	}

	private void Window_Activated(object? sender, EventArgs e)
	{
		if (!_closing && _client != null && _client.IsConnected)
		{
			DisableNativeIme(_windowHandle);
			SetCaptureExcluded(excluded: _preventLocalCapture || _loopbackPaused);
			if (!QualityComboBox.IsDropDownOpen && !FpsComboBox.IsDropDownOpen && !ScreenSurface.IsKeyboardFocusWithin)
			{
				ScreenSurface.Focus();
			}
		}
		RemoteControlClient? client = _client;
		if (client != null && client.IsConnected)
		{
			_lastObservedClipboardText = ReadLocalClipboardText();
			RemoteControlCommand pendingRemoteClipboard = _pendingRemoteClipboard;
			if ((object)pendingRemoteClipboard != null && !LocalClipboardHasFiles())
			{
				_pendingRemoteClipboard = null;
				ApplyRemoteClipboard(pendingRemoteClipboard.Text ?? "");
			}
		}
	}

	private void Window_Deactivated(object? sender, EventArgs e)
	{
		ReleaseHeldInput();
		RemoteClipboardCoordinator.Shared.NotifyWindowDeactivated(this);
	}

	private void OnClipboardFilesOffered(RemoteReverseFileMessage offer)
	{
		RemoteControlClient? client = _client;
		if (_closing || client == null || ((DispatcherObject)this).Dispatcher.HasShutdownStarted)
		{
			return;
		}
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (!_closing && _client != null && ReferenceEquals(_client, client))
			{
				RemoteClipboardCoordinator.Shared.PublishRemoteOffer(this, client, offer);
			}
		}), Array.Empty<object>());
	}

	private void UpdateReverseTransferStatus(string status, double? progressPercent, bool active)
	{
		if (_closing || ((DispatcherObject)this).Dispatcher.HasShutdownStarted)
		{
			return;
		}
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (_closing)
			{
				return;
			}
			if (active)
			{
				FileTransferProgressBar.Visibility = Visibility.Visible;
				if (progressPercent.HasValue)
				{
					FileTransferProgressBar.IsIndeterminate = false;
					FileTransferProgressBar.Maximum = 100.0;
					FileTransferProgressBar.Value = Math.Clamp(progressPercent.Value, 0.0, 100.0);
				}
				else
				{
					FileTransferProgressBar.IsIndeterminate = true;
				}
				CancelTransferButton.Visibility = Visibility.Visible;
				ShowTopTransferNotice(status, 3000);
			}
			else
			{
				FileTransferProgressBar.IsIndeterminate = false;
				FileTransferProgressBar.Visibility = Visibility.Collapsed;
				if (_fileSendStop == null)
				{
					CancelTransferButton.Visibility = Visibility.Collapsed;
				}
				if (!string.IsNullOrWhiteSpace(status))
				{
					ShowTopTransferNotice(status, 2400);
				}
				else
				{
					RefreshOverlayBars();
				}
			}
		}), Array.Empty<object>());
	}

	private void UpdateRemoteOfferBanner(bool visible, string? summary)
	{
		if (_closing || ((DispatcherObject)this).Dispatcher.HasShutdownStarted)
		{
			return;
		}
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (_closing)
			{
				return;
			}
			if (visible && !string.IsNullOrWhiteSpace(summary))
			{
				SaveRemoteFilesButton.Visibility = Visibility.Visible;
				SaveRemoteFilesButton.ToolTip = $"远程电脑已复制：{summary}\n可切回本机文件夹直接按 Ctrl+V 粘贴，或点击此按钮选择文件夹保存";
			}
			else
			{
				SaveRemoteFilesButton.Visibility = Visibility.Collapsed;
			}
		}), Array.Empty<object>());
	}

	private async void SaveRemoteFiles_Click(object sender, RoutedEventArgs e)
	{
		await RemoteClipboardCoordinator.Shared.SaveCurrentOfferWithDialogAsync(this);
	}

	private void OnClipboardTextReceived(RemoteControlCommand command)
	{
		if (command.Text == null || command.Sequence < 1 || _closing || ((DispatcherObject)this).Dispatcher.HasShutdownStarted)
		{
			return;
		}
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (!_closing && command.Sequence > _lastRemoteClipboardSequence && Encoding.UTF8.GetByteCount(command.Text) <= 1048576)
			{
				_lastRemoteClipboardSequence = command.Sequence;
				if (!IsActive || LocalClipboardHasFiles())
				{
					_pendingRemoteClipboard = command;
				}
				else
				{
					_pendingRemoteClipboard = null;
					ApplyRemoteClipboard(command.Text);
				}
			}
		}), Array.Empty<object>());
	}

	private void ApplyRemoteClipboard(string text)
	{
		_lastRemoteClipboardText = text;
		_lastObservedClipboardText = text;
		try
		{
			if (text.Length == 0)
			{
				Clipboard.Clear();
			}
			else
			{
				Clipboard.SetText(text, TextDataFormat.UnicodeText);
			}
			RemoteClipboardCoordinator.Shared.NotifyLocalClipboardWrittenFromRemoteText();
		}
		catch
		{
		}
	}

	private static string? ReadLocalClipboardText()
	{
		try
		{
			return Clipboard.ContainsText(TextDataFormat.UnicodeText) ? Clipboard.GetText(TextDataFormat.UnicodeText) : null;
		}
		catch
		{
			return null;
		}
	}

	private static bool LocalClipboardHasFiles()
	{
		try
		{
			return Clipboard.ContainsFileDropList();
		}
		catch (ExternalException)
		{
			return false;
		}
	}

	private void MoveFlushTimer_Tick(object? sender, EventArgs e)
	{
		_moveFlushTimer.Stop();
		if (!_hasPendingMove || _closing || !IsActive || _client == null || !_client.IsConnected)
		{
			_hasPendingMove = false;
			return;
		}
		int x = _pendingMoveX;
		int y = _pendingMoveY;
		_hasPendingMove = false;
		if (x == _lastMoveX && y == _lastMoveY)
		{
			return;
		}
		_lastMoveSentTimestamp = Stopwatch.GetTimestamp();
		_lastMoveX = x;
		_lastMoveY = y;
		SendCommand(new RemoteControlCommand(Guid.Empty, "move", x, y, 0, 0, null, Pressed: false, 0L));
	}

	private void Screen_MouseMove(object sender, MouseEventArgs e)
	{
		//IL_0020: Unknown result type (might be due to invalid IL or missing references)
		if (IsActive && _client != null && (object)_screen != null)
		{
			(int, int)? tuple = MapPosition(e.GetPosition(RemoteImage));
			if (tuple.HasValue)
			{
				(int x, int y) = tuple.GetValueOrDefault();
				if (x == _lastMoveX && y == _lastMoveY && !_hasPendingMove)
				{
					return;
				}
				long now = Stopwatch.GetTimestamp();
				if (_lastMoveSentTimestamp != 0L && Stopwatch.GetElapsedTime(_lastMoveSentTimestamp, now).TotalMilliseconds < 3.5)
				{
					// 尾帧延迟保留：高刷节流期间暂存终末悬停坐标并在 4ms 到期后补发，防止停止移动时产生光标停滞偏差
					_pendingMoveX = x;
					_pendingMoveY = y;
					_hasPendingMove = true;
					if (!_moveFlushTimer.IsEnabled)
					{
						_moveFlushTimer.Start();
					}
					return;
				}
				_hasPendingMove = false;
				_moveFlushTimer.Stop();
				_lastMoveSentTimestamp = now;
				_lastMoveX = x;
				_lastMoveY = y;
				SendCommand(new RemoteControlCommand(Guid.Empty, "move", x, y, 0, 0, null, Pressed: false, 0L));
			}
		}
	}

	private void Screen_MouseDown(object sender, MouseButtonEventArgs e)
	{
		//IL_0027: Unknown result type (might be due to invalid IL or missing references)
		if (!IsActive)
		{
			return;
		}
		RemoteControlClient? client = _client;
		if (client == null || !client.IsConnected)
		{
			return;
		}
		(int, int)? tuple = MapPosition(e.GetPosition(RemoteImage));
		if (tuple.HasValue)
		{
			(int, int) valueOrDefault = tuple.GetValueOrDefault();
			string text = ToRemoteButton(e.ChangedButton);
			if (text != null)
			{
				_hasPendingMove = false;
				_moveFlushTimer.Stop();
				_lastMoveX = valueOrDefault.Item1;
				_lastMoveY = valueOrDefault.Item2;
				_lastMoveSentTimestamp = Stopwatch.GetTimestamp();
				ScreenSurface.Focus();
				ScreenSurface.CaptureMouse();
				_heldButtons.Add(text);
				SendCommand(new RemoteControlCommand(Guid.Empty, "button-at", valueOrDefault.Item1, valueOrDefault.Item2, 0, 0, text, Pressed: true, 0L));
				e.Handled = true;
			}
		}
	}

	private void Screen_MouseUp(object sender, MouseButtonEventArgs e)
	{
		string text = ToRemoteButton(e.ChangedButton);
		if (text != null && _heldButtons.Remove(text))
		{
			SendCommand(new RemoteControlCommand(Guid.Empty, "button", 0, 0, 0, 0, text, Pressed: false, 0L));
			if (_heldButtons.Count == 0)
			{
				ScreenSurface.ReleaseMouseCapture();
			}
			e.Handled = true;
		}
	}

	private void Screen_MouseWheel(object sender, MouseWheelEventArgs e)
	{
		if (IsActive && _client != null)
		{
			SendCommand(new RemoteControlCommand(Guid.Empty, "wheel", 0, 0, 0, e.Delta, null, Pressed: false, 0L));
			e.Handled = true;
		}
	}

	private void Screen_DragEnter(object sender, DragEventArgs e)
	{
		if (_closing || _client == null || !_client.IsConnected)
		{
			e.Effects = DragDropEffects.None;
			e.Handled = true;
			return;
		}
		if (e.Data.GetDataPresent(DataFormats.FileDrop))
		{
			e.Effects = DragDropEffects.Copy;
			DragDropOverlay.Visibility = Visibility.Visible;
		}
		else
		{
			e.Effects = DragDropEffects.None;
		}
		e.Handled = true;
	}

	private void Screen_DragLeave(object sender, DragEventArgs e)
	{
		DragDropOverlay.Visibility = Visibility.Collapsed;
	}

	private async void Screen_Drop(object sender, DragEventArgs e)
	{
		DragDropOverlay.Visibility = Visibility.Collapsed;
		if (_closing || _client == null || !_client.IsConnected || _fileSendStop != null)
		{
			return;
		}
		if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
		{
			string[] validFiles = dropped.Where(File.Exists).ToArray();
			if (validFiles.Length == 0)
			{
				ShowTopTransferNotice("拖入内容暂不支持直接发送文件夹层级，请直接拖入单个或多个文件（文件夹建议压缩后拖入）。", 2800);
				return;
			}
			await StartFileBatchAsync(validFiles, paste: false);
		}
	}

	private void EscHoldTimer_Tick(object? sender, EventArgs e)
	{
		if (!_escHolding || _closing)
		{
			_escHoldTimer.Stop();
			EscHoldNoticeBorder.Visibility = Visibility.Collapsed;
			return;
		}
		double heldSec = Stopwatch.GetElapsedTime(_escHoldStartTicks).TotalSeconds;
		double remain = Math.Max(0.0, 1.0 - heldSec);
		if (heldSec >= 1.0)
		{
			_escHolding = false;
			_escHoldTimer.Stop();
			EscHoldNoticeBorder.Visibility = Visibility.Collapsed;
			Close();
			return;
		}
		if (heldSec >= 0.16)
		{
			EscHoldNoticeText.Text = $"继续按住 Esc 退出远程控制 ({remain:0.0}s)… 松开则向远程发送 Esc";
			EscHoldNoticeBorder.Visibility = Visibility.Visible;
		}
	}

	private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
	{
		Key val = e.Key == Key.System
			? e.SystemKey
			: (e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key);

		if (val == Key.Q && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift))
		{
			e.Handled = true;
			Close();
			return;
		}

		if (val == Key.Escape)
		{
			e.Handled = true;
			if (MoreActionsPopup.IsOpen || QualityComboBox.IsDropDownOpen || FpsComboBox.IsDropDownOpen)
			{
				MoreActionsPopup.IsOpen = false;
				QualityComboBox.IsDropDownOpen = false;
				FpsComboBox.IsDropDownOpen = false;
				ScreenSurface.Focus();
				return;
			}
			if (!_holdEscToExit)
			{
				Close();
				return;
			}
			if (!e.IsRepeat && !_escHolding)
			{
				_escHolding = true;
				_escHoldStartTicks = Stopwatch.GetTimestamp();
				_escHoldTimer.Start();
			}
			return;
		}

		if ((int)val == 93 && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
		{
			e.Handled = true;
			Close();
			return;
		}

		if (!IsActive)
		{
			return;
		}
		RemoteControlClient? client = _client;
		if (client == null || !client.IsConnected || !ScreenSurface.IsKeyboardFocusWithin || (int)val == 0)
		{
			return;
		}
		if ((int)val == 65 && (int)Keyboard.Modifiers == 2 && (_filePastePressed || LocalClipboardHasFiles()))
		{
			e.Handled = true;
			if (!_filePastePressed && !e.IsRepeat)
			{
				_filePastePressed = true;
				BeginClipboardFilePaste();
			}
			return;
		}
		int num = KeyInterop.VirtualKeyFromKey(val);
		if (num > 0 && (!e.IsRepeat || !_heldKeys.Contains(num)))
		{
			_heldKeys.Add(num);
			SendCommand(new RemoteControlCommand(Guid.Empty, "key", 0, 0, num, 0, null, Pressed: true, 0L));
			e.Handled = true;
		}
	}

	private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
	{
		Key val = e.Key == Key.System
			? e.SystemKey
			: (e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key);

		if (val == Key.Escape && _holdEscToExit)
		{
			e.Handled = true;
			bool wasHolding = _escHolding;
			_escHolding = false;
			_escHoldTimer.Stop();
			EscHoldNoticeBorder.Visibility = Visibility.Collapsed;
			if (wasHolding && Stopwatch.GetElapsedTime(_escHoldStartTicks).TotalSeconds < 1.0 && IsActive && _client != null && _client.IsConnected && ScreenSurface.IsKeyboardFocusWithin)
			{
				SendCommand(new RemoteControlCommand(Guid.Empty, "key", 0, 0, 0x1B, 0, null, Pressed: true, 0L));
				SendCommand(new RemoteControlCommand(Guid.Empty, "key", 0, 0, 0x1B, 0, null, Pressed: false, 0L));
			}
			return;
		}

		if ((int)val == 65 && _filePastePressed)
		{
			_filePastePressed = false;
			e.Handled = true;
			return;
		}
		int num = KeyInterop.VirtualKeyFromKey(val);
		if (num > 0 && _heldKeys.Remove(num))
		{
			SendCommand(new RemoteControlCommand(Guid.Empty, "key", 0, 0, num, 0, null, Pressed: false, 0L));
			e.Handled = true;
		}
	}

	private void Screen_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		ReleaseHeldInput();
	}

	private void ReleaseHeldInput()
	{
		_escHolding = false;
		_escHoldTimer.Stop();
		_hasPendingMove = false;
		_moveFlushTimer.Stop();
		EscHoldNoticeBorder.Visibility = Visibility.Collapsed;
		if (_client != null)
		{
			int[] array = _heldKeys.ToArray();
			foreach (int code in array)
			{
				SendCommand(new RemoteControlCommand(Guid.Empty, "key", 0, 0, code, 0, null, Pressed: false, 0L));
			}
			string[] array2 = _heldButtons.ToArray();
			foreach (string button in array2)
			{
				SendCommand(new RemoteControlCommand(Guid.Empty, "button", 0, 0, 0, 0, button, Pressed: false, 0L));
			}
			_heldKeys.Clear();
			_interceptedHookKeys.Clear();
			_heldButtons.Clear();
			_filePastePressed = false;
			ScreenSurface.ReleaseMouseCapture();
		}
	}

	internal static bool ShouldInterceptSystemKey(int virtualKey, bool isAltDown, bool isWinHeld, bool isUp, bool wasInterceptedPreviously)
	{
		if (virtualKey == VkLWin || virtualKey == VkRWin)
		{
			return true;
		}
		if (isWinHeld && virtualKey != VkEscape)
		{
			return true;
		}
		if (isAltDown && (virtualKey == VkTab || virtualKey == VkEscape))
		{
			return true;
		}
		return isUp && wasInterceptedPreviously;
	}

	private static void DisableNativeIme(nint hwnd)
	{
		if (hwnd != IntPtr.Zero)
		{
			try
			{
				ImmAssociateContext(hwnd, IntPtr.Zero);
			}
			catch
			{
			}
		}
	}

	private void InstallKeyboardHook()
	{
		if (_closing || _keyboardHookHandle != IntPtr.Zero)
		{
			return;
		}
		_keyboardHookProc ??= KeyboardHookCallback;
		nint moduleHandle = GetModuleHandleW(null);
		nint hook = SetWindowsHookExW(WhKeyboardLl, _keyboardHookProc, moduleHandle, 0u);
		if (hook == IntPtr.Zero)
		{
			hook = SetWindowsHookExW(WhKeyboardLl, _keyboardHookProc, IntPtr.Zero, 0u);
		}
		if (hook != IntPtr.Zero)
		{
			_keyboardHookHandle = hook;
		}
	}

	private void UninstallKeyboardHook()
	{
		nint handle = _keyboardHookHandle;
		if (handle != IntPtr.Zero)
		{
			_keyboardHookHandle = IntPtr.Zero;
			UnhookWindowsHookEx(handle);
		}
		_interceptedHookKeys.Clear();
	}

	private bool CanForwardHookKeysNow()
	{
		if (_closing || _loopbackPaused || !IsActive || !ScreenSurface.IsKeyboardFocusWithin)
		{
			return false;
		}
		RemoteControlClient? client = _client;
		if (client == null || !client.IsConnected)
		{
			return false;
		}
		return _windowHandle != IntPtr.Zero && GetForegroundWindow() == _windowHandle;
	}

	private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
	{
		if (nCode >= 0 && lParam != IntPtr.Zero)
		{
			KbdLlHookStruct hookStruct = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
			if ((hookStruct.Flags & LlkhfInjected) == 0)
			{
				int vk = (int)hookStruct.VkCode;
				bool isDown = wParam == (nint)WmKeyDown || wParam == (nint)WmSysKeyDown;
				bool isUp = wParam == (nint)WmKeyUp || wParam == (nint)WmSysKeyUp;
				if (isDown || isUp)
				{
					bool altDown = (hookStruct.Flags & LlkhfAltDown) != 0;
					bool isWinHeld = _interceptedHookKeys.Contains(VkLWin) || _interceptedHookKeys.Contains(VkRWin);
					bool wasIntercepted = _interceptedHookKeys.Contains(vk);
					bool canCapture = CanForwardHookKeysNow();

					if (canCapture && ShouldInterceptSystemKey(vk, altDown, isWinHeld, isUp, wasIntercepted))
					{
						// 直接从当前 UI 线程同步入队发送，确保 LWin/RWin Down 严格先于后续 E/D/R 的 PreviewKeyDown 入网
						if (isDown)
						{
							bool added = _interceptedHookKeys.Add(vk);
							if (added || !_heldKeys.Contains(vk))
							{
								_heldKeys.Add(vk);
								SendCommand(new RemoteControlCommand(Guid.Empty, "key", 0, 0, vk, 0, null, Pressed: true, 0L));
							}
						}
						else
						{
							_interceptedHookKeys.Remove(vk);
							if (_heldKeys.Remove(vk))
							{
								SendCommand(new RemoteControlCommand(Guid.Empty, "key", 0, 0, vk, 0, null, Pressed: false, 0L));
							}
						}
						return (nint)1;
					}

					if (!canCapture && isUp && wasIntercepted)
					{
						_interceptedHookKeys.Remove(vk);
						if (_heldKeys.Remove(vk))
						{
							SendCommand(new RemoteControlCommand(Guid.Empty, "key", 0, 0, vk, 0, null, Pressed: false, 0L));
						}
						return (nint)1;
					}
				}
			}
		}
		return CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, nint hmod, uint dwThreadId);

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool UnhookWindowsHookEx(nint hhk);

	[DllImport("user32.dll")]
	private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern nint GetModuleHandleW(string? lpModuleName);

	[DllImport("imm32.dll")]
	private static extern nint ImmAssociateContext(nint hWnd, nint hIMC);

	private (int X, int Y)? MapPosition(Point point)
	{
		if ((object)_screen == null || RemoteImage.ActualWidth <= 0.0 || RemoteImage.ActualHeight <= 0.0)
		{
			return null;
		}
		double num = Math.Min(RemoteImage.ActualWidth / (double)_screen.Width, RemoteImage.ActualHeight / (double)_screen.Height);
		if (num <= 0.0)
		{
			return null;
		}
		double num2 = (double)_screen.Width * num;
		double num3 = (double)_screen.Height * num;
		double num4 = (RemoteImage.ActualWidth - num2) / 2.0;
		double num5 = (RemoteImage.ActualHeight - num3) / 2.0;
		double num6 = (point.X - num4) / num;
		double num7 = (point.Y - num5) / num;
		if (num6 < 0.0 || num7 < 0.0 || num6 >= (double)_screen.Width || num7 >= (double)_screen.Height)
		{
			return null;
		}
		return (_screen.X + (int)num6, _screen.Y + (int)num7);
	}

	private void SendCommand(RemoteControlCommand command)
	{
		if (_client != null && !_closing)
		{
			SendCommandAsync(_client, command);
		}
	}

	private async Task SendCommandAsync(RemoteControlClient client, RemoteControlCommand command)
	{
		try
		{
			await client.SendInputAsync(command);
		}
		catch (Exception ex)
		{
			Exception ex2 = ex;
			if (!_closing && !((DispatcherObject)this).Dispatcher.HasShutdownStarted)
			{
				((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
				{
					ConnectionStatusText.Text = "控制通道异常";
					PerformanceText.Text = ex2.Message;
				}), Array.Empty<object>());
			}
		}
	}

	private void EndSession_Click(object sender, RoutedEventArgs e)
	{
		Close();
	}

	private async void SendFile_Click(object sender, RoutedEventArgs e)
	{
		if (_client != null && _client.IsConnected && _fileSendStop == null)
		{
			OpenFileDialog openFileDialog = new OpenFileDialog
			{
				Title = "选择要发送到远程电脑的文件",
				Filter = "所有文件 (*.*)|*.*",
				Multiselect = true,
				CheckFileExists = true,
				CheckPathExists = true
			};
			if (openFileDialog.ShowDialog(this) == true && openFileDialog.FileNames.Length != 0)
			{
				await StartFileBatchAsync(openFileDialog.FileNames, paste: false);
			}
		}
	}

	private void BeginClipboardFilePaste()
	{
		try
		{
			string[] array = Clipboard.GetFileDropList().Cast<string>().ToArray();
			if (array.Length != 0)
			{
				if (array.Any((string path) => !File.Exists(path)))
				{
					ShowTopTransferNotice("剪贴板里有文件夹或已不存在的文件，请复制可访问的文件后再粘贴。", 2600);
				}
				else
				{
					StartFileBatchAsync(array, paste: true);
				}
			}
		}
		catch (ExternalException)
		{
			ShowTopTransferNotice("Windows 剪贴板正被占用，请重试粘贴。", 2400);
		}
	}

	private async Task StartFileBatchAsync(IReadOnlyList<string> paths, bool paste)
	{
		RemoteControlClient client = _client;
		if (client == null || !client.IsConnected || _fileSendStop != null)
		{
			return;
		}
		_fileSendStop = new CancellationTokenSource();
		SendFileButton.IsEnabled = false;
		CancelTransferButton.Visibility = Visibility.Visible;
		FileTransferProgressBar.Visibility = Visibility.Visible;
		FileTransferProgressBar.Value = 0.0;
		TransferStatusPanel.Visibility = Visibility.Visible;
		TransferStatusText.Visibility = Visibility.Visible;
		ToolbarSubtitleText.Visibility = Visibility.Collapsed;
		RefreshOverlayBars();
		_fileSendTask = SendSelectedFilesAsync(client, paths, paste, _fileSendStop.Token);
		try
		{
			await _fileSendTask;
		}
		finally
		{
			FileTransferProgressBar.IsIndeterminate = false;
			FileTransferProgressBar.Visibility = Visibility.Collapsed;
			CancelTransferButton.Visibility = Visibility.Collapsed;
			SendFileButton.IsEnabled = _client?.IsConnected ?? false;
			_fileSendStop.Dispose();
			_fileSendStop = null;
			_fileSendTask = null;
			RefreshOverlayBars();
		}
	}

	private async Task SendSelectedFilesAsync(RemoteControlClient client, IReadOnlyList<string> paths, bool paste, CancellationToken cancellationToken)
	{
		_ = 1;
		try
		{
			FileTransferProgressBar.IsIndeterminate = true;
			ShowTopTransferNotice(paste ? "正在确认远程粘贴位置…" : "请在远程画面中选择目标文件夹", 3000);
			ScreenSurface.Focus();
			(Guid Token, string Directory) destination = await client.SelectFileDestinationAsync(paste, cancellationToken);
			for (int index = 0; index < paths.Count; index++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				string text = paths[index];
				string fileName = Path.GetFileName(text);
				string fileNumber = $"{index + 1}/{paths.Count}";
				FileTransferProgressBar.IsIndeterminate = true;
				ShowTopTransferNotice(fileNumber + " · 正在读取和校验 " + fileName + "…", 2000, revealTopBar: false);
				long started = Stopwatch.GetTimestamp();
				long initialBytes = -1L;
				Progress<RemoteFileTransferProgress> progress = new Progress<RemoteFileTransferProgress>((RemoteFileTransferProgress remoteFileTransferProgress) =>
				{
					if (remoteFileTransferProgress.CompletedBytes == 0L && remoteFileTransferProgress.TotalBytes > 0)
					{
						ShowTopTransferNotice(fileNumber + " · 等待目标磁盘接收 " + fileName + "…", 2000, revealTopBar: false);
					}
					else
					{
						if (initialBytes < 0)
						{
							initialBytes = remoteFileTransferProgress.CompletedBytes;
							started = Stopwatch.GetTimestamp();
						}
						double num = Math.Max(0.1, Stopwatch.GetElapsedTime(started).TotalSeconds);
						long bytes = (long)((double)(remoteFileTransferProgress.CompletedBytes - initialBytes) / num);
						FileTransferProgressBar.IsIndeterminate = false;
						FileTransferProgressBar.Maximum = Math.Max(1L, remoteFileTransferProgress.TotalBytes);
						FileTransferProgressBar.Value = ((remoteFileTransferProgress.TotalBytes == 0L) ? 1 : Math.Clamp(remoteFileTransferProgress.CompletedBytes, 0L, remoteFileTransferProgress.TotalBytes));
						int value2 = (int)((remoteFileTransferProgress.TotalBytes == 0L) ? 100 : (remoteFileTransferProgress.CompletedBytes * 100 / remoteFileTransferProgress.TotalBytes));
						ShowTopTransferNotice((remoteFileTransferProgress.CompletedBytes >= remoteFileTransferProgress.TotalBytes) ? (fileNumber + " · 正在确认 " + fileName + " 已保存…") : $"{fileNumber} · {fileName} · {value2}% · {FormatBytes(remoteFileTransferProgress.CompletedBytes)} / {FormatBytes(remoteFileTransferProgress.TotalBytes)} · {FormatBytes(bytes)}/s", 2000, revealTopBar: false);
					}
				});
				string value = await client.SendFileAsync(text, _identity.DeviceId, _peer.DeviceId, progress, cancellationToken, destination.Token);
				long sizeBytes = new FileInfo(text).Length;
				ActivityHistoryStore.RecordTransfer("发送", _peer.Alias, fileName, sizeBytes, value, "发送成功", isSuccess: true);
				ShowTopTransferNotice($"{fileNumber} · {fileName} 已保存到 {value}", 2600);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			ShowTopTransferNotice("已取消文件传输 · 部分内容已保留，可重新发送以续传", 2600);
		}
		catch (Exception ex2)
		{
			ShowTopTransferNotice("文件传输未完成：" + ex2.Message + "  ·  可重新发送以续传", 2800);
		}
	}

	private void CancelTransfer_Click(object sender, RoutedEventArgs e)
	{
		_fileSendStop?.Cancel();
		RemoteClipboardCoordinator.Shared.CancelActivePullForWindow(this);
	}

	private async void SendClipboard_Click(object sender, RoutedEventArgs e)
	{
		MoreActionsPopup.IsOpen = false;
		if (_client == null || !_client.IsConnected)
		{
			return;
		}
		string text = ReadLocalClipboardText();
		if (text == null)
		{
			ShowTopTransferNotice("本机剪贴板当前没有可同步的文本", 2200);
			return;
		}
		if (Encoding.UTF8.GetByteCount(text) > 1048576)
		{
			ShowTopTransferNotice("剪贴板文本超过 1 MiB，本次未同步", 2200);
			return;
		}
		_lastObservedClipboardText = text;
		try
		{
			await _client.SendInputAsync(new RemoteControlCommand(Guid.Empty, "clipboard-publish", 0, 0, 0, 0, null, Pressed: false, ++_clipboardSequence, text));
			ShowTopTransferNotice("本机文本剪贴板已发送到当前远程电脑", 2200);
		}
		catch (Exception ex)
		{
			ShowTopTransferNotice("剪贴板未能同步：" + ex.Message, 2400);
		}
	}

	private static string FormatBytes(long bytes)
	{
		if (bytes < 1048576)
		{
			if (bytes < 1024)
			{
				return $"{bytes} B";
			}
			return $"{(double)bytes / 1024.0:0.0} KB";
		}
		if (bytes < 1073741824)
		{
			return $"{(double)bytes / 1048576.0:0.0} MB";
		}
		return $"{(double)bytes / 1073741824.0:0.00} GB";
	}

	private async void Window_Closed(object? sender, EventArgs e)
	{
		_closing = true;
		_hwndSource?.RemoveHook(WndProcHook);
		_hwndSource = null;
		UninstallKeyboardHook();
		_clipboardTimer.Stop();
		_performanceTimer.Stop();
		_overlayTimer.Stop();
		_escHoldTimer.Stop();
		_moveFlushTimer.Stop();
		_fileSendStop?.Cancel();
		_connectStop.Cancel();
		lock (_frameGate)
		{
			ClearPendingVideoQueueLocked();
		}
		RemoteControlClient client = _client;
		_audioChannel?.Dispose();
		_audioChannel = null;
		RemoteClipboardCoordinator.Shared.UnregisterWindow(this, client);
		if (client != null)
		{
			if (_fileSendTask != null)
			{
				try
				{
					await _fileSendTask;
				}
				catch
				{
				}
			}
			client.FrameReceived -= OnFrameReceived;
			client.VideoPatchReceived -= OnVideoPatchReceived;
			client.AudioFrameReceived -= OnAudioFrameReceived;
			client.ClipboardTextReceived -= OnClipboardTextReceived;
			client.ClipboardFilesOffered -= OnClipboardFilesOffered;
			client.SessionStatusChanged -= OnSessionStatusChanged;
			client.CursorShapeChanged -= OnCursorShapeChanged;
			client.ScreenChanged -= OnScreenChanged;
			client.PrivacyStatusChanged -= OnPrivacyStatusChanged;
			client.Disconnected -= OnDisconnected;
			await client.DisposeAsync();
		}
		_connectStop.Dispose();
	}

	private void AttachMinMaxWndProcHook()
	{
		if (_windowHandle == IntPtr.Zero || _hwndSource != null)
		{
			return;
		}
		_hwndSource = HwndSource.FromHwnd(_windowHandle);
		_hwndSource?.AddHook(WndProcHook);
	}

	private nint WndProcHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
	{
		const int WmGetMinMaxInfo = 0x0024;
		if (msg == WmGetMinMaxInfo && lParam != IntPtr.Zero && HandleMinMaxInfo(hwnd, lParam))
		{
			handled = true;
		}
		return IntPtr.Zero;
	}

	private bool HandleMinMaxInfo(nint hwnd, nint lParam)
	{
		const uint MonitorDefaultToNearest = 2u;
		nint monitor = MonitorFromWindowNative(hwnd, MonitorDefaultToNearest);
		if (monitor == IntPtr.Zero)
		{
			return false;
		}
		MONITORINFO_STRUCT info = new MONITORINFO_STRUCT
		{
			cbSize = Marshal.SizeOf<MONITORINFO_STRUCT>()
		};
		if (!GetMonitorInfoW(monitor, ref info))
		{
			return false;
		}
		MINMAXINFO_STRUCT mmi = Marshal.PtrToStructure<MINMAXINFO_STRUCT>(lParam);
		if (_displayMode == RemoteWindowDisplayMode.TrueFullscreen)
		{
			// 沉浸全屏：铺满整块物理显示器（包含任务栏）
			mmi.ptMaxPosition.X = 0;
			mmi.ptMaxPosition.Y = 0;
			mmi.ptMaxSize.X = info.rcMonitor.Right - info.rcMonitor.Left;
			mmi.ptMaxSize.Y = info.rcMonitor.Bottom - info.rcMonitor.Top;
		}
		else
		{
			// 窗口化全屏 / 最大化：严格限位到当前显示器工作区 rcWork，绝不遮挡主控任务栏
			mmi.ptMaxPosition.X = info.rcWork.Left - info.rcMonitor.Left;
			mmi.ptMaxPosition.Y = info.rcWork.Top - info.rcMonitor.Top;
			mmi.ptMaxSize.X = info.rcWork.Right - info.rcWork.Left;
			mmi.ptMaxSize.Y = info.rcWork.Bottom - info.rcWork.Top;
		}
		Marshal.StructureToPtr(mmi, lParam, fDeleteOld: true);
		return true;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct POINT_STRUCT
	{
		public int X;
		public int Y;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct RECT_STRUCT
	{
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MONITORINFO_STRUCT
	{
		public int cbSize;
		public RECT_STRUCT rcMonitor;
		public RECT_STRUCT rcWork;
		public uint dwFlags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MINMAXINFO_STRUCT
	{
		public POINT_STRUCT ptReserved;
		public POINT_STRUCT ptMaxSize;
		public POINT_STRUCT ptMaxPosition;
		public POINT_STRUCT ptMinTrackSize;
		public POINT_STRUCT ptMaxTrackSize;
	}

	[DllImport("user32.dll", EntryPoint = "MonitorFromWindow")]
	private static extern nint MonitorFromWindowNative(nint hwnd, uint dwFlags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO_STRUCT lpmi);

	private static string? ToRemoteButton(MouseButton button)
	{
		return button switch
		{
			MouseButton.Left => "left", 
			MouseButton.Right => "right", 
			MouseButton.Middle => "middle", 
			_ => null, 
		};
	}
}
