using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using LanRemote.Models;
using LanRemote.Services;

namespace LanRemote;

public partial class MainWindow : Window, IComponentConnector, IStyleConnector
{
	private readonly DeviceIdentityStore _identityStore;

	private readonly PeerDiscoveryService _discovery;

	private readonly TrayIconService _trayIcon;

	private readonly PairingInviteStore? _pairingInvites;

	private readonly ObservableCollection<PeerDevice> _devices = new ObservableCollection<PeerDevice>();

	private readonly Dictionary<string, PeerDevice> _directCards = new Dictionary<string, PeerDevice>(StringComparer.OrdinalIgnoreCase);

	private readonly Dictionary<string, PeerDevice> _linkedCards = new Dictionary<string, PeerDevice>(StringComparer.OrdinalIgnoreCase);

	private readonly Dictionary<string, RemoteControlWindow> _remoteWindows = new Dictionary<string, RemoteControlWindow>(StringComparer.OrdinalIgnoreCase);

	private DeviceCertificateStore? _certificateStore;

	private PairedPeerStore? _pairedPeers;

	private PeerSessionService? _peerSessions;

	private string? _securityInitializationError;

	private bool _firewallReady;

	private bool _allowExit;

	private string _currentNavTag = "Devices";

	private CancellationTokenSource? _syncStop;

	private bool _syncRunning;

	private CheckBox? _settingsAutoStartBox;

	private TextBlock? _settingsAutoStartStatusText;

	private bool _updatingAutoStartUi;

	private static readonly uint RestoreWindowMessage = RegisterWindowMessage("LanRemote_RestoreMainWindow_8A91C3");

	private HwndSource? _hwndSource;

	public MainWindow()
	{
		InitializeComponent();
		AppUpdateService.CleanupStaleUpdateArtifacts();
		_ = Task.Run(async () =>
		{
			await Task.Delay(3500);
			AppUpdateService.CleanupStaleUpdateArtifacts(cleanOlderThanSeconds: 2);
		});
		SyncUpdatesButton.Content = $"一键同步 v{AppUpdateService.GetCurrentAppVersionString()}";
		_identityStore = new DeviceIdentityStore();
		_discovery = new PeerDiscoveryService(_identityStore.Identity);
		try
		{
			PairingInviteStore pairingInvites = (_pairingInvites = new PairingInviteStore());
			_certificateStore = new DeviceCertificateStore(_identityStore.Identity.DeviceId);
			_pairedPeers = new PairedPeerStore();
			_peerSessions = new PeerSessionService(_identityStore.Identity, _certificateStore, _pairedPeers, pairingInvites);
			_peerSessions.StatusChanged += OnStatusChanged;
			_peerSessions.FileReceived += OnFileReceived;
			_peerSessions.LinkAvailable += OnLinkAvailable;
			_peerSessions.LinkUnavailable += OnLinkUnavailable;
			_peerSessions.AppUpdateRestartRequested += OnAppUpdateRestartRequested;
		}
		catch (Exception ex)
		{
			_securityInitializationError = ex.Message;
		}
		_trayIcon = new TrayIconService();
		PairingCodeButton.IsEnabled = _pairingInvites != null;
		_trayIcon.OpenRequested += RestoreFromTray;
		_trayIcon.ExitRequested += ExitApplication;
		AppPreferencesStore.AutoStartChanged += OnAutoStartChangedExternally;
		StateChanged += (object? _, EventArgs _) =>
		{
			if (WindowState == WindowState.Minimized && !_allowExit)
			{
				HideToTray(notify: false);
			}
		};
		DeviceItems.ItemsSource = _devices;
		_discovery.PeerUpdated += OnPeerUpdated;
		_discovery.PeerExpired += OnPeerExpired;
		_discovery.StatusChanged += OnStatusChanged;
		_discovery.CrossSubnetPeerHint += delegate(IPAddress hintAddress)
		{
			_peerSessions?.EnqueueRoutedHint(hintAddress);
		};
		_firewallReady = FirewallRuleManager.IsDiscoveryRuleConfigured();
		FirewallSetupPanel.Visibility = (_firewallReady ? Visibility.Collapsed : Visibility.Visible);
		RefreshButton.Visibility = (AddressPairButton.Visibility = ((!_firewallReady) ? Visibility.Collapsed : Visibility.Visible));
		LoadOfflinePairedDevices();
		EmptyDevices.Visibility = (((!_firewallReady && _devices.Count == 0) || _devices.Count == 0) ? Visibility.Visible : Visibility.Collapsed);
		UpdateDeviceSummary();
		if (_firewallReady)
		{
			StartNetworkServices();
		}
		else
		{
			OnStatusChanged("首次使用：一键配置后自动扫描设备");
		}
		ActivityHistoryStore.HistoryUpdated += OnHistoryStoreUpdated;
		SourceInitialized += (_, _) =>
		{
			nint handle = new WindowInteropHelper(this).Handle;
			if (handle != IntPtr.Zero)
			{
				_hwndSource = HwndSource.FromHwnd(handle);
				_hwndSource?.AddHook(WndProcHook);
			}
		};
		SelectNavigation("Devices");
	}

	private void OnHistoryStoreUpdated()
	{
		if (!_allowExit && !Dispatcher.HasShutdownStarted && (string.Equals(_currentNavTag, "Transfers", StringComparison.Ordinal) || string.Equals(_currentNavTag, "Activity", StringComparison.Ordinal)))
		{
			Dispatcher.BeginInvoke((Action)(() =>
			{
				if (!_allowExit && (string.Equals(_currentNavTag, "Transfers", StringComparison.Ordinal) || string.Equals(_currentNavTag, "Activity", StringComparison.Ordinal)))
				{
					PopulateSecondaryPageContent(_currentNavTag);
				}
			}));
		}
	}

	private void LoadOfflinePairedDevices()
	{
		if (_pairedPeers == null)
		{
			return;
		}
		foreach (PairedPeerInfo paired in _pairedPeers.GetAll())
		{
			try
			{
				bool alreadyAdded = _devices.Any(d => d.DeviceId.Equals(paired.DeviceId, StringComparison.OrdinalIgnoreCase));
				if (!alreadyAdded)
				{
					_devices.Add(BuildOfflineDeviceCard(paired));
				}
			}
			finally
			{
				CryptographicOperations.ZeroMemory(paired.PairSecret);
			}
		}
	}

	private static PeerDevice BuildOfflineDeviceCard(PairedPeerInfo paired)
	{
		return new PeerDevice
		{
			DeviceId = paired.DeviceId,
			HostName = paired.DisplayName,
			Alias = paired.DisplayName,
			Address = paired.LastAddress ?? paired.RoutedAddress ?? "",
			ControlPort = PeerSessionService.ControlPort,
			IsPaired = true,
			IsOffline = true,
			MacAddress = paired.MacAddress,
			GpuSummary = paired.GpuSummary,
			AppVersion = paired.AppVersion ?? "",
			LastSeenUtc = paired.LastSeenUtc ?? paired.PairedAtUtc
		};
	}

	private void OnPeerUpdated(PeerDevice peer)
	{
		((DispatcherObject)this).Dispatcher.Invoke((Action)(() =>
		{
			_directCards[peer.DeviceId] = peer;
			RefreshDeviceCard(peer.DeviceId);
		}));
	}

	private void OnPeerExpired(string deviceId)
	{
		((DispatcherObject)this).Dispatcher.Invoke((Action)(() =>
		{
			_directCards.Remove(deviceId);
			RefreshDeviceCard(deviceId);
		}));
	}

	private void OnLinkAvailable(PeerDevice peer)
	{
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (!_allowExit)
			{
				if (peer.AwaitsPeerPairing)
				{
					PeerSessionService? peerSessions = _peerSessions;
					if (peerSessions != null && peerSessions.HasUsableLink(peer.DeviceId))
					{
						return;
					}
				}
				_linkedCards[peer.DeviceId] = peer;
				RefreshDeviceCard(peer.DeviceId);
			}
		}), Array.Empty<object>());
	}

	private async void OnLinkUnavailable(string deviceId)
	{
		await Task.Delay(TimeSpan.FromSeconds(5L)).ConfigureAwait(continueOnCapturedContext: false);
		if (((DispatcherObject)this).Dispatcher.HasShutdownStarted)
		{
			return;
		}
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (!_allowExit)
			{
				PeerSessionService? peerSessions = _peerSessions;
				if (peerSessions == null || !peerSessions.HasUsableLink(deviceId))
				{
					PeerDevice peerDevice = _peerSessions?.GetIncomingDiscovery(deviceId);
					if (peerDevice != null)
					{
						_linkedCards[deviceId] = peerDevice;
					}
					else
					{
						_linkedCards.Remove(deviceId);
					}
					RefreshDeviceCard(deviceId);
				}
			}
		}), Array.Empty<object>());
	}

	private void RefreshDeviceCard(string deviceId)
	{
		PeerDevice? peerDevice = _directCards.GetValueOrDefault(deviceId) ?? _linkedCards.GetValueOrDefault(deviceId);
		PeerDevice? peerDevice2 = _devices.FirstOrDefault((PeerDevice d) => d.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
		PairedPeerInfo? pairedPeerInfo = _pairedPeers?.Find(deviceId);
		try
		{
			if (peerDevice == null)
			{
				if (pairedPeerInfo != null)
				{
					PeerDevice offlineCard = BuildOfflineDeviceCard(pairedPeerInfo);
					if (peerDevice2 == null)
					{
						_devices.Add(offlineCard);
					}
					else
					{
						peerDevice2.IsOffline = true;
						peerDevice2.IsPaired = true;
						if (!string.IsNullOrWhiteSpace(offlineCard.MacAddress)) peerDevice2.MacAddress = offlineCard.MacAddress;
						if (!string.IsNullOrWhiteSpace(offlineCard.GpuSummary)) peerDevice2.GpuSummary = offlineCard.GpuSummary;
						if (!string.IsNullOrWhiteSpace(offlineCard.AppVersion)) peerDevice2.AppVersion = offlineCard.AppVersion;
						// 将离线设备移至列表末尾，在线设备始终置顶显示
						int idx = _devices.IndexOf(peerDevice2);
						if (idx >= 0 && idx < _devices.Count - 1)
						{
							_devices.Move(idx, _devices.Count - 1);
						}
					}
				}
				else if (peerDevice2 != null)
				{
					_devices.Remove(peerDevice2);
				}
			}
			else
			{
				peerDevice.IsPaired = (object)pairedPeerInfo != null;
				peerDevice.IsOffline = false;
				if ((object)pairedPeerInfo != null)
				{
					_pairedPeers!.UpdatePeerMetadata(
						deviceId,
						peerDevice.MacAddress,
						peerDevice.Address,
						peerDevice.GpuSummary,
						peerDevice.AppVersion,
						peerDevice.LastSeenUtc);
					peerDevice.MacAddress ??= pairedPeerInfo.MacAddress;
					peerDevice.GpuSummary ??= pairedPeerInfo.GpuSummary;
					if (string.IsNullOrWhiteSpace(peerDevice.AppVersion) && !string.IsNullOrWhiteSpace(pairedPeerInfo.AppVersion))
					{
						peerDevice.AppVersion = pairedPeerInfo.AppVersion;
					}
				}
				if (peerDevice2 == null)
				{
					int firstOfflineIdx = -1;
					for (int i = 0; i < _devices.Count; i++)
					{
						if (_devices[i].IsOffline)
						{
							firstOfflineIdx = i;
							break;
						}
					}
					if (firstOfflineIdx >= 0) _devices.Insert(firstOfflineIdx, peerDevice);
					else _devices.Add(peerDevice);
				}
				else if (peerDevice2.IsOffline || peerDevice2.IsReverse != peerDevice.IsReverse || peerDevice2.UsesSavedAddress != peerDevice.UsesSavedAddress || peerDevice2.AwaitsPeerPairing != peerDevice.AwaitsPeerPairing || peerDevice2.ExpectedCertificateSha256 != peerDevice.ExpectedCertificateSha256)
				{
					int existingIdx = _devices.IndexOf(peerDevice2);
					if (peerDevice2.IsOffline)
					{
						_devices.RemoveAt(existingIdx);
						_devices.Insert(0, peerDevice);
					}
					else
					{
						_devices[existingIdx] = peerDevice;
					}
				}
				else
				{
					peerDevice2.Alias = peerDevice.Alias;
					peerDevice2.HostName = peerDevice.HostName;
					peerDevice2.Address = peerDevice.Address;
					peerDevice2.LastSeenUtc = peerDevice.LastSeenUtc;
					peerDevice2.ControlPort = peerDevice.ControlPort;
					peerDevice2.IsPaired = peerDevice.IsPaired;
					peerDevice2.IsOffline = false;
					if (!string.IsNullOrWhiteSpace(peerDevice.MacAddress)) peerDevice2.MacAddress = peerDevice.MacAddress;
					if (!string.IsNullOrWhiteSpace(peerDevice.GpuSummary)) peerDevice2.GpuSummary = peerDevice.GpuSummary;
					if (!string.IsNullOrWhiteSpace(peerDevice.AppVersion))
					{
						peerDevice2.AppVersion = peerDevice.AppVersion;
					}
				}
			}
		}
		finally
		{
			if (pairedPeerInfo != null)
			{
				CryptographicOperations.ZeroMemory(pairedPeerInfo.PairSecret);
			}
		}
		EmptyDevices.Visibility = ((_devices.Count != 0) ? Visibility.Collapsed : Visibility.Visible);
		UpdateDeviceSummary();
	}

	private void OnStatusChanged(string status)
	{
		((DispatcherObject)this).Dispatcher.Invoke((Action)(() =>
		{
			NetworkStatusText.Text = status;
			NetworkStatusDot.Fill = ((status.Contains("不可用", StringComparison.Ordinal) || status.Contains("未检测到", StringComparison.Ordinal) || status.Contains("需要配置", StringComparison.Ordinal) || status.Contains("首次使用", StringComparison.Ordinal)) ? new SolidColorBrush(Color.FromRgb(222, 94, 94)) : new SolidColorBrush(Color.FromRgb(58, 184, 137)));
		}));
	}

	private void OnFileReceived(string path)
	{
		string name = Path.GetFileName(path);
		if (!((DispatcherObject)this).Dispatcher.HasShutdownStarted)
		{
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
			{
				NetworkStatusText.Text = "已接收文件：" + name;
				_trayIcon.NotifyFileReceived(name);
			}), Array.Empty<object>());
		}
	}

	private void UpdateDeviceSummary()
	{
		TextBlock deviceCountText = DeviceCountText;
		string text;
		if (_firewallReady)
		{
			int onlineCount = _devices.Count(d => !d.IsOffline);
			int offlineCount = _devices.Count(d => d.IsOffline);
			int pairedCount = _devices.Count(d => d.IsPaired);
			if (_devices.Count == 0)
			{
				text = "未发现其他设备 · 请在其他电脑启动邻控";
			}
			else
			{
				string offlineSuffix = offlineCount > 0 ? $"（含 {offlineCount} 台离线保留）" : string.Empty;
				text = $"发现 {onlineCount} 台在线设备{offlineSuffix} · {pairedCount} 台已安全配对";
			}
		}
		else
		{
			text = "完成安全配置后开始扫描";
		}
		deviceCountText.Text = text;
	}

	private void StartNetworkServices()
	{
		_discovery.Start();
		if (_securityInitializationError != null)
		{
			OnStatusChanged("安全身份不可用：" + _securityInitializationError);
			return;
		}
		try
		{
			_peerSessions?.Start();
		}
		catch (Exception ex)
		{
			OnStatusChanged("安全会话服务不可用：" + ex.Message);
		}
		PeerSessionService? peerSessions = _peerSessions;
		if (peerSessions != null && peerSessions.IsRunning)
		{
			OnStatusChanged($"{_discovery.StatusSummary} · TCP {39518}");
		}
	}

	private async void ConfigureFirewall_Click(object sender, RoutedEventArgs e)
	{
		ConfigureFirewallButton.IsEnabled = false;
		ConfigureFirewallButton.Content = "正在安全配置…";
		try
		{
			await FirewallRuleManager.ConfigureWithElevationAsync();
			_firewallReady = true;
			FirewallSetupPanel.Visibility = Visibility.Collapsed;
			Button refreshButton = RefreshButton;
			Visibility visibility = (AddressPairButton.Visibility = Visibility.Visible);
			refreshButton.Visibility = visibility;
			EmptyDevices.Visibility = Visibility.Visible;
			UpdateDeviceSummary();
			StartNetworkServices();
		}
		catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
		{
			NetworkStatusText.Text = "已取消权限请求，局域网发现未启动";
			NetworkStatusDot.Fill = new SolidColorBrush(Color.FromRgb(222, 94, 94));
		}
		catch (Exception ex2)
		{
			MessageBox.Show(this, "无法配置局域网发现：" + ex2.Message, "配置失败", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
		finally
		{
			ConfigureFirewallButton.Content = "一键配置并扫描";
			ConfigureFirewallButton.IsEnabled = true;
		}
	}

	private void Refresh_Click(object sender, RoutedEventArgs e)
	{
		NetworkStatusText.Text = "正在重新搜索…";
		_discovery.TriggerScan();
		_peerSessions?.TriggerRoutedScan(includeDeepSweep: true);
	}

	private void GeneratePairingCode_Click(object sender, RoutedEventArgs e)
	{
		PeerSessionService? peerSessions = _peerSessions;
		if (peerSessions == null || !peerSessions.IsRunning)
		{
			MessageBox.Show(this, "安全配对服务尚未启动。请先完成防火墙安全配置。", "暂时无法配对", MessageBoxButton.OK, MessageBoxImage.Asterisk);
			return;
		}
		if (_pairingInvites == null)
		{
			MessageBox.Show(this, _securityInitializationError ?? "本机配对码服务不可用。", "无法打开配对码", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		PairingInvite orCreate;
		try
		{
			orCreate = _pairingInvites.GetOrCreate();
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, "无法保存本机配对码：" + ex.Message, "邻控", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		Window dialog = new Window
		{
			Title = "本机接入信息",
			Width = 470.0,
			SizeToContent = SizeToContent.Height,
			ResizeMode = ResizeMode.NoResize,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = Brushes.White,
			FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI")
		};
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(26.0)
		};
		PairingInvite currentInvite = orCreate;
		stackPanel.Children.Add(new TextBlock
		{
			Text = "跨楼首次连接：到另一台电脑点「按地址配对」，填写本机地址和下面的配对码。留在这台电脑等待对方加入。",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 13.0,
			Margin = new Thickness(0.0, 0.0, 0.0, 9.0)
		});
		stackPanel.Children.Add(new TextBox
		{
			Text = GetPairingAddressLabels(),
			IsReadOnly = true,
			TextWrapping = TextWrapping.Wrap,
			Padding = new Thickness(7.0),
			Margin = new Thickness(0.0, 0.0, 0.0, 13.0)
		});
		stackPanel.Children.Add(new TextBlock
		{
			Text = "在另一台电脑输入此配对码",
			FontSize = 18.0,
			FontWeight = FontWeights.SemiBold,
			Foreground = new SolidColorBrush(Color.FromRgb(30, 44, 65))
		});
		stackPanel.Children.Add(new TextBlock
		{
			Text = "此码会安全保存在本机，直到你手动重新生成。设备配对成功后，后续连接无需再输入配对码，双击设备即可连接。只分享给你信任的电脑。",
			FontSize = 12.0,
			Foreground = new SolidColorBrush(Color.FromRgb(119, 132, 151)),
			Margin = new Thickness(0.0, 8.0, 0.0, 14.0),
			TextWrapping = TextWrapping.Wrap
		});
		TextBox codeText = new TextBox
		{
			Text = orCreate.Code,
			IsReadOnly = true,
			FontFamily = new FontFamily("Consolas"),
			FontSize = 24.0,
			FontWeight = FontWeights.Bold,
			HorizontalContentAlignment = HorizontalAlignment.Center,
			Padding = new Thickness(8.0),
			BorderBrush = new SolidColorBrush(Color.FromRgb(213, 222, 236)),
			Background = new SolidColorBrush(Color.FromRgb(246, 248, 252))
		};
		stackPanel.Children.Add(codeText);
		TextBlock createdAtText = new TextBlock
		{
			Text = $"生成于本地时间 {orCreate.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
			FontSize = 11.0,
			Foreground = new SolidColorBrush(Color.FromRgb(119, 132, 151)),
			Margin = new Thickness(0.0, 9.0, 0.0, 0.0),
			HorizontalAlignment = HorizontalAlignment.Center
		};
		stackPanel.Children.Add(createdAtText);
		StackPanel stackPanel2 = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Right,
			Margin = new Thickness(0.0, 18.0, 0.0, 0.0)
		};
		Button copy = new Button
		{
			Content = "复制配对码",
			Padding = new Thickness(14.0, 7.0, 14.0, 7.0),
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
		};
		copy.Click += (object _, RoutedEventArgs _) =>
		{
			try
			{
				Clipboard.SetText(currentInvite.Code);
				copy.Content = "已复制";
			}
			catch (Exception ex2)
			{
				MessageBox.Show(dialog, "无法复制配对码：" + ex2.Message, "邻控", MessageBoxButton.OK, MessageBoxImage.Asterisk);
			}
		};
		Button button = new Button
		{
			Content = "重新生成",
			Padding = new Thickness(14.0, 7.0, 14.0, 7.0),
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
		};
		button.Click += (object _, RoutedEventArgs _) =>
		{
			if (MessageBox.Show(dialog, "重新生成后，旧配对码会立即失效，尚未完成的首次配对需要使用新码重试。已经成功配对的设备仍可直接连接。确定重新生成吗？", "重新生成配对码", MessageBoxButton.YesNo, MessageBoxImage.Exclamation) != MessageBoxResult.Yes)
			{
				return;
			}
			try
			{
				PairingInvite pairingInvite = (currentInvite = _pairingInvites.Regenerate());
				codeText.Text = pairingInvite.Code;
				createdAtText.Text = $"生成于本地时间 {pairingInvite.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
				copy.Content = "复制配对码";
			}
			catch (Exception ex2)
			{
				MessageBox.Show(dialog, "无法安全保存新的配对码：" + ex2.Message, "邻控", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			}
		};
		Button element = new Button
		{
			Content = "关闭",
			Padding = new Thickness(14.0, 7.0, 14.0, 7.0),
			IsDefault = true,
			IsCancel = true
		};
		stackPanel2.Children.Add(copy);
		stackPanel2.Children.Add(button);
		stackPanel2.Children.Add(element);
		stackPanel.Children.Add(stackPanel2);
		dialog.Content = stackPanel;
		dialog.Loaded += (object _, RoutedEventArgs _) =>
		{
			codeText.Focus();
			codeText.SelectAll();
		};
		dialog.ShowDialog();
	}

	private static string GetPairingAddressLabels()
	{
		List<(IPAddress, bool, bool)> list = new List<(IPAddress, bool, bool)>();
		NetworkInterface[] allNetworkInterfaces = NetworkInterface.GetAllNetworkInterfaces();
		foreach (NetworkInterface networkInterface in allNetworkInterfaces)
		{
			bool flag = networkInterface.OperationalStatus != OperationalStatus.Up;
			if (!flag)
			{
				bool flag2;
				switch (networkInterface.NetworkInterfaceType)
				{
				case NetworkInterfaceType.Ethernet:
				case NetworkInterfaceType.FastEthernetT:
				case NetworkInterfaceType.FastEthernetFx:
				case NetworkInterfaceType.Wireless80211:
				case NetworkInterfaceType.GigabitEthernet:
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				flag = !flag2;
			}
			if (flag)
			{
				continue;
			}
			try
			{
				IPInterfaceProperties iPProperties = networkInterface.GetIPProperties();
				bool item = iPProperties.GatewayAddresses.Any((GatewayIPAddressInformation info) => LanNetworkPolicy.IsPrivateIpv4(info.Address));
				bool item2 = networkInterface.NetworkInterfaceType != NetworkInterfaceType.Wireless80211;
				foreach (UnicastIPAddressInformation unicastAddress in iPProperties.UnicastAddresses)
				{
					if (LanNetworkPolicy.IsPrivateIpv4(unicastAddress.Address))
					{
						list.Add((unicastAddress.Address, item, item2));
					}
				}
			}
			catch (NetworkInformationException)
			{
			}
		}
		string[] array = list.OrderByDescending(((IPAddress Address, bool Gateway, bool Wired) tuple) => tuple.Gateway).ThenByDescending(((IPAddress Address, bool Gateway, bool Wired) tuple) => tuple.Wired).DistinctBy(((IPAddress Address, bool Gateway, bool Wired) tuple) => tuple.Address)
			.Take(4)
			.Select(((IPAddress Address, bool Gateway, bool Wired) tuple) => $"{(tuple.Wired ? "有线" : "Wi-Fi")} {tuple.Address}")
			.ToArray();
		if (array.Length != 0)
		{
			return string.Join("  ·  ", array);
		}
		return "暂未检测到本机局域网地址";
	}

	private async void PairAtAddress_Click(object sender, RoutedEventArgs e)
	{
		PeerSessionService peerSessions = _peerSessions;
		if (peerSessions == null || !peerSessions.IsRunning)
		{
			return;
		}
		Window dialog = new Window
		{
			Title = "按地址配对",
			Width = 460.0,
			SizeToContent = SizeToContent.Height,
			ResizeMode = ResizeMode.NoResize,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = Brushes.White,
			FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI")
		};
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(24.0)
		};
		stackPanel.Children.Add(new TextBlock
		{
			Text = "从能访问对方的电脑发起。跨楼时，在三楼电脑打开此窗口，填写一楼电脑「本机接入信息」中的有线地址和配对码。",
			TextWrapping = TextWrapping.Wrap,
			Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
		});
		stackPanel.Children.Add(new TextBlock
		{
			Text = "对方 IPv4 地址"
		});
		TextBox addressText = new TextBox
		{
			MaxLength = 15,
			Height = 34.0,
			Margin = new Thickness(0.0, 5.0, 0.0, 12.0),
			Padding = new Thickness(7.0)
		};
		stackPanel.Children.Add(addressText);
		stackPanel.Children.Add(new TextBlock
		{
			Text = "对方配对码"
		});
		TextBox codeText = new TextBox
		{
			MaxLength = 23,
			Height = 34.0,
			Margin = new Thickness(0.0, 5.0, 0.0, 8.0),
			Padding = new Thickness(7.0),
			CharacterCasing = CharacterCasing.Upper
		};
		stackPanel.Children.Add(codeText);
		TextBlock status = new TextBlock
		{
			Foreground = Brushes.Firebrick,
			TextWrapping = TextWrapping.Wrap
		};
		stackPanel.Children.Add(status);
		StackPanel stackPanel2 = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Right,
			Margin = new Thickness(0.0, 14.0, 0.0, 0.0)
		};
		stackPanel2.Children.Add(new Button
		{
			Content = "取消",
			Padding = new Thickness(12.0, 7.0, 12.0, 7.0),
			IsCancel = true,
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
		});
		Button button = new Button
		{
			Content = "安全配对",
			Padding = new Thickness(12.0, 7.0, 12.0, 7.0),
			IsDefault = true
		};
		stackPanel2.Children.Add(button);
		stackPanel.Children.Add(stackPanel2);
		IPAddress address = null;
		button.Click += (object _, RoutedEventArgs _) =>
		{
			if (!IPAddress.TryParse(addressText.Text.Trim(), out address) || !LanNetworkPolicy.IsPrivateIpv4(address))
			{
				status.Text = "请填写目标电脑当前的局域网 IPv4 地址。";
			}
			else if (!PairingCodeProtocol.IsValidCode(codeText.Text))
			{
				status.Text = "请填写对方显示的完整 16 位配对码。";
			}
			else
			{
				dialog.DialogResult = true;
			}
		};
		dialog.Content = stackPanel;
		dialog.Loaded += (object _, RoutedEventArgs _) =>
		{
			addressText.Focus();
		};
		if (dialog.ShowDialog() != true || address == null)
		{
			return;
		}
		AddressPairButton.IsEnabled = false;
		AddressPairButton.Content = "正在配对…";
		try
		{
			PeerDevice peerDevice = await peerSessions.PairAtAddressAsync(address, codeText.Text);
			ActivityHistoryStore.RecordEvent("安全配对", peerDevice.Alias, "通过直连地址完成 TLS/HMAC 加密配对");
			OnLinkAvailable(peerDevice);
			NetworkStatusText.Text = "已配对 " + peerDevice.Alias + "，正在建立回连";
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, ex.Message ?? "", "按地址配对失败", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
		finally
		{
			codeText.Clear();
			AddressPairButton.IsEnabled = true;
			AddressPairButton.Content = "按地址配对";
		}
	}

	private async void PairOrConnect_Click(object sender, RoutedEventArgs e)
	{
		if (!(sender is Button { Tag: var tag } button) || !(tag is PeerDevice peer))
		{
			return;
		}
		if (peer.IsOffline)
		{
			if (peer.CanWakeOnLan)
			{
				button.IsEnabled = false;
				button.Content = "正在发送 WOL 唤醒包…";
				try
				{
					int sent = await WakeOnLanService.SendWakePacketAsync(peer.MacAddress!, peer.Address);
					ActivityHistoryStore.RecordEvent("远程唤醒", peer.Alias, $"已向 MAC {peer.MacAddress} 广播 {sent} 个 Wake-on-LAN 魔术包");
					NetworkStatusText.Text = $"已向「{peer.Alias}」({peer.MacAddress}) 发送唤醒信号，正在重新扫描…";
					_discovery.TriggerScan();
				}
				catch (Exception ex)
				{
					MessageBox.Show(this, "发送局域网唤醒包失败：" + ex.Message, "唤醒失败", MessageBoxButton.OK, MessageBoxImage.Exclamation);
				}
				finally
				{
					button.IsEnabled = true;
					button.Content = peer.ActionLabel;
				}
			}
			else
			{
				_discovery.TriggerScan();
				_peerSessions?.TriggerRoutedScan();
				NetworkStatusText.Text = $"「{peer.Alias}」暂不在线，已触发主动探测（待对方新版在线一次后可自动记录 MAC 支持 WOL 唤醒）";
			}
			return;
		}
		if (peer.AwaitsPeerPairing)
		{
			MessageBox.Show(this, "请先在「" + peer.Alias + "」的设备列表选择本机，并输入本机显示的配对码。配对成功后，两边都能双击连接。", "跨网段配对", MessageBoxButton.OK, MessageBoxImage.Asterisk);
			return;
		}
		if (peer.IsPaired)
		{
			OpenRemoteControl(peer);
			return;
		}
		PeerSessionService? peerSessions = _peerSessions;
		if (peerSessions == null || !peerSessions.IsRunning)
		{
			MessageBox.Show(this, "安全会话服务尚未启动。请先完成防火墙安全配置。", "暂时无法配对", MessageBoxButton.OK, MessageBoxImage.Asterisk);
			return;
		}
		string text = AskForPairingCode(peer);
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}
		button.IsEnabled = false;
		button.Content = "正在安全配对…";
		try
		{
			await _peerSessions.PairAsync(peer, text);
			peer.IsPaired = true;
			ActivityHistoryStore.RecordEvent("安全配对", peer.Alias, $"已完成加密配对（{peer.ConnectionLabel}）");
			NetworkStatusText.Text = "已与 " + peer.Alias + " 建立加密配对";
			UpdateDeviceSummary();
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, "与 " + peer.Alias + " 配对失败：" + ex.Message, "配对失败", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
		finally
		{
			button.IsEnabled = true;
			button.Content = peer.ActionLabel;
		}
	}

	private string? AskForPairingCode(PeerDevice peer)
	{
		Window dialog = new Window
		{
			Title = "配对 " + peer.Alias,
			Width = 430.0,
			Height = 250.0,
			ResizeMode = ResizeMode.NoResize,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = Brushes.White,
			FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI")
		};
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(24.0)
		};
		stackPanel.Children.Add(new TextBlock
		{
			Text = "输入“" + peer.Alias + "”电脑上显示的配对码",
			FontSize = 16.0,
			FontWeight = FontWeights.SemiBold,
			Foreground = new SolidColorBrush(Color.FromRgb(30, 44, 65)),
			TextWrapping = TextWrapping.Wrap
		});
		stackPanel.Children.Add(new TextBlock
		{
			Text = "配对成功后，两台电脑会保存加密信任记录；以后双击该设备卡片即可连接。",
			FontSize = 12.0,
			Foreground = new SolidColorBrush(Color.FromRgb(119, 132, 151)),
			Margin = new Thickness(0.0, 8.0, 0.0, 12.0),
			TextWrapping = TextWrapping.Wrap
		});
		TextBox input = new TextBox
		{
			Height = 38.0,
			MaxLength = 23,
			FontFamily = new FontFamily("Consolas"),
			FontSize = 17.0,
			CharacterCasing = CharacterCasing.Upper,
			Padding = new Thickness(9.0, 6.0, 9.0, 5.0)
		};
		stackPanel.Children.Add(input);
		StackPanel stackPanel2 = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Right,
			Margin = new Thickness(0.0, 16.0, 0.0, 0.0)
		};
		Button element = new Button
		{
			Content = "取消",
			Padding = new Thickness(14.0, 7.0, 14.0, 7.0),
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0),
			IsCancel = true
		};
		Button button = new Button
		{
			Content = "安全配对",
			Padding = new Thickness(14.0, 7.0, 14.0, 7.0),
			IsDefault = true,
			Background = new SolidColorBrush(Color.FromRgb(65, 105, 225)),
			Foreground = Brushes.White,
			BorderThickness = new Thickness(0.0)
		};
		button.Click += (object _, RoutedEventArgs _) =>
		{
			if (!PairingCodeProtocol.IsValidCode(input.Text))
			{
				MessageBox.Show(dialog, "配对码应为 16 位字母和数字 2–7，可带空格或短横线。", "配对码格式不正确", MessageBoxButton.OK, MessageBoxImage.Asterisk);
			}
			else
			{
				dialog.DialogResult = true;
			}
		};
		stackPanel2.Children.Add(element);
		stackPanel2.Children.Add(button);
		stackPanel.Children.Add(stackPanel2);
		dialog.Content = stackPanel;
		dialog.Loaded += (object _, RoutedEventArgs _) =>
		{
			input.Focus();
		};
		if (dialog.ShowDialog() != true)
		{
			return null;
		}
		return input.Text;
	}

	private void UnpairDevice_Click(object sender, RoutedEventArgs e)
	{
		if (!(sender is MenuItem { Tag: PeerDevice peer }) || _pairedPeers == null)
		{
			return;
		}
		if (MessageBox.Show(this, $"确定要解除与「{peer.Alias}」的安全配对信任记录吗？\n之后再次连接需重新输入配对码。", "解除配对确认", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
		{
			return;
		}
		_pairedPeers.Unpair(peer.DeviceId);
		ActivityHistoryStore.RecordEvent("解除配对", peer.Alias, "已从本地信任列表中移除该设备");
		RefreshDeviceCard(peer.DeviceId);
	}

	private void DeviceCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (e.ClickCount != 2 || !(sender is FrameworkElement { DataContext: PeerDevice { IsPaired: not false, IsOffline: false } dataContext } frameworkElement))
		{
			return;
		}
		object originalSource = e.OriginalSource;
		DependencyObject val = (DependencyObject)((originalSource is DependencyObject) ? originalSource : null);
		while (val != null && (object)val != frameworkElement)
		{
			if (val is ButtonBase)
			{
				return;
			}
			val = ((val is FrameworkContentElement frameworkContentElement) ? frameworkContentElement.Parent : VisualTreeHelper.GetParent(val));
		}
		e.Handled = true;
		OpenRemoteControl(dataContext);
	}

	private void OpenRemoteControl(PeerDevice peer)
	{
		if (_remoteWindows.TryGetValue(peer.DeviceId, out RemoteControlWindow value))
		{
			if (value.IsVisible)
			{
				value.Activate();
				return;
			}
			_remoteWindows.Remove(peer.DeviceId);
		}
		PeerSessionService? peerSessions = _peerSessions;
		if (peerSessions == null || !peerSessions.IsRunning || _certificateStore == null || _pairedPeers == null)
		{
			MessageBox.Show(this, "安全会话服务尚未启动。请先完成防火墙安全配置。", "暂时无法连接", MessageBoxButton.OK, MessageBoxImage.Asterisk);
			return;
		}
		RemoteControlWindow remoteControlWindow = new RemoteControlWindow(peer, _identityStore.Identity, _peerSessions);
		_remoteWindows[peer.DeviceId] = remoteControlWindow;
		remoteControlWindow.Closed += (object? _, EventArgs _) =>
		{
			_remoteWindows.Remove(peer.DeviceId);
			if (string.Equals(_currentNavTag, "Sessions", StringComparison.Ordinal))
			{
				SelectNavigation("Sessions");
			}
		};
		remoteControlWindow.Show();
		remoteControlWindow.ConnectAsync();
	}

	public void HideToTray(bool notify = true)
	{
		ShowInTaskbar = false;
		Hide();
		if (notify)
		{
			_trayIcon.NotifyHidden();
		}
	}

	public void RestoreFromTray()
	{
		if (!Dispatcher.CheckAccess())
		{
			Dispatcher.BeginInvoke(RestoreFromTray);
			return;
		}
		ShowInTaskbar = true;
		if (WindowState == WindowState.Minimized)
		{
			WindowState = WindowState.Normal;
		}
		if (!IsVisible)
		{
			Show();
		}
		BringWindowToForegroundSafely();
		// 下一空闲帧再补置顶激活，防止系统托盘弹窗收起时抢回焦点导致窗口只留在任务栏等待二次点击
		Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
		{
			if (!_allowExit && IsVisible)
			{
				BringWindowToForegroundSafely();
			}
		}));
	}

	private void BringWindowToForegroundSafely()
	{
		try
		{
			nint hwnd = new WindowInteropHelper(this).EnsureHandle();
			if (hwnd != IntPtr.Zero)
			{
				ShowWindowNative(hwnd, IsIconicNative(hwnd) ? 9 : 5);
				nint fgHwnd = GetForegroundWindowNative();
				uint fgThread = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessIdNative(fgHwnd, out _) : 0u;
				uint curThread = GetCurrentThreadIdNative();
				bool attached = false;
				try
				{
					if (fgThread != 0u && fgThread != curThread)
					{
						attached = AttachThreadInputNative(curThread, fgThread, attach: true);
					}
					SetForegroundWindowNative(hwnd);
					BringWindowToTopNative(hwnd);
				}
				finally
				{
					if (attached)
					{
						AttachThreadInputNative(curThread, fgThread, attach: false);
					}
				}
			}
			bool prevTopmost = Topmost;
			Topmost = true;
			Activate();
			Focus();
			Topmost = prevTopmost;
		}
		catch
		{
			Activate();
		}
	}

	private nint WndProcHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
	{
		if (RestoreWindowMessage != 0u && (uint)msg == RestoreWindowMessage)
		{
			RestoreFromTray();
			handled = true;
		}
		return IntPtr.Zero;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")]
	private static extern uint RegisterWindowMessage(string lpString);

	[DllImport("user32.dll", EntryPoint = "ShowWindow")]
	private static extern bool ShowWindowNative(nint hWnd, int nCmdShow);

	[DllImport("user32.dll", EntryPoint = "IsIconic")]
	private static extern bool IsIconicNative(nint hWnd);

	[DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
	private static extern nint GetForegroundWindowNative();

	[DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
	private static extern uint GetWindowThreadProcessIdNative(nint hWnd, out uint lpdwProcessId);

	[DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
	private static extern uint GetCurrentThreadIdNative();

	[DllImport("user32.dll", EntryPoint = "AttachThreadInput")]
	private static extern bool AttachThreadInputNative(uint idAttach, uint idAttachTo, bool attach);

	[DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
	private static extern bool SetForegroundWindowNative(nint hWnd);

	[DllImport("user32.dll", EntryPoint = "BringWindowToTop")]
	private static extern bool BringWindowToTopNative(nint hWnd);

	private void ExitApplication()
	{
		RemoteControlWindow[] array = _remoteWindows.Values.ToArray();
		for (int i = 0; i < array.Length; i++)
		{
			array[i].Close();
		}
		_allowExit = true;
		Close();
	}

	private void EditAlias_Click(object sender, RoutedEventArgs e)
	{
		Window dialog = new Window
		{
			Title = "编辑本机备注",
			Width = 410.0,
			Height = 225.0,
			ResizeMode = ResizeMode.NoResize,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			Background = Brushes.White,
			FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI")
		};
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(24.0)
		};
		stackPanel.Children.Add(new TextBlock
		{
			Text = "设置这台电脑在邻控中的备注名",
			FontSize = 16.0,
			FontWeight = FontWeights.SemiBold,
			Foreground = new SolidColorBrush(Color.FromRgb(30, 44, 65))
		});
		stackPanel.Children.Add(new TextBlock
		{
			Text = "最多 32 个字符。其他运行邻控的设备会在发现信息中看到此名称。",
			FontSize = 12.0,
			Foreground = new SolidColorBrush(Color.FromRgb(119, 132, 151)),
			Margin = new Thickness(0.0, 8.0, 0.0, 12.0),
			TextWrapping = TextWrapping.Wrap
		});
		TextBox input = new TextBox
		{
			Text = _identityStore.Identity.Alias,
			Height = 36.0,
			Padding = new Thickness(9.0, 7.0, 9.0, 5.0),
			FontSize = 13.0,
			MaxLength = 32
		};
		stackPanel.Children.Add(input);
		StackPanel stackPanel2 = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Right,
			Margin = new Thickness(0.0, 17.0, 0.0, 0.0)
		};
		Button element = new Button
		{
			Content = "取消",
			Padding = new Thickness(14.0, 7.0, 14.0, 7.0),
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0),
			IsCancel = true
		};
		Button button = new Button
		{
			Content = "保存备注",
			Padding = new Thickness(14.0, 7.0, 14.0, 7.0),
			IsDefault = true,
			Background = new SolidColorBrush(Color.FromRgb(65, 105, 225)),
			Foreground = Brushes.White,
			BorderThickness = new Thickness(0.0)
		};
		button.Click += (object _, RoutedEventArgs _) =>
		{
			if (!_identityStore.SetAlias(input.Text))
			{
				MessageBox.Show(dialog, "备注名需要为 1 到 32 个字符，不能包含控制字符。", "无法保存", MessageBoxButton.OK, MessageBoxImage.Asterisk);
			}
			else
			{
				NetworkStatusText.Text = (_firewallReady ? "本机备注已保存 · 正在同步到局域网广播" : "本机备注已保存 · 配置网络权限后启用发现");
				if (_firewallReady)
				{
					_discovery.TriggerScan();
					_peerSessions?.TriggerRoutedScan();
				}
				dialog.DialogResult = true;
				if (string.Equals(_currentNavTag, "Settings", StringComparison.Ordinal))
				{
					SelectNavigation("Settings");
				}
			}
		};
		stackPanel2.Children.Add(element);
		stackPanel2.Children.Add(button);
		stackPanel.Children.Add(stackPanel2);
		dialog.Content = stackPanel;
		dialog.Loaded += (object _, RoutedEventArgs _) =>
		{
			input.Focus();
			input.SelectAll();
		};
		dialog.ShowDialog();
	}

	private void Nav_Click(object sender, RoutedEventArgs e)
	{
		if (sender is Button { Tag: string tag })
		{
			SelectNavigation(tag);
		}
	}

	private void SelectNavigation(string tag)
	{
		_currentNavTag = tag;
		Button[] navButtons =
		[
			NavDevicesButton,
			NavSessionsButton,
			NavTransfersButton,
			NavActivityButton,
			NavSettingsButton
		];
		SolidColorBrush activeBackground = new SolidColorBrush(Color.FromRgb(32, 46, 67));
		foreach (Button navBtn in navButtons)
		{
			bool isSelected = string.Equals(navBtn.Tag as string, tag, StringComparison.Ordinal);
			if (isSelected)
			{
				navBtn.Background = activeBackground;
				navBtn.Foreground = Brushes.White;
				navBtn.FontWeight = FontWeights.SemiBold;
			}
			else
			{
				navBtn.ClearValue(Control.BackgroundProperty);
				navBtn.ClearValue(Control.ForegroundProperty);
				navBtn.ClearValue(Control.FontWeightProperty);
			}
		}

		(string title, string icon, string desc) = tag switch
		{
			"Devices" => ("设备", "⌕", ""),
			"Sessions" => ("会话", "▣", "已配对设备可从设备页同时打开多个独立远程控制窗口（含实时画面与多路混音）；每台被控电脑同一时刻只接受一个控制端。"),
			"Transfers" => ("文件传输", "⇅", "支持双向传文件：打开远程窗口后，点右上角“发送文件”或直接用 Ctrl+V 跨机粘贴文件（从本机贴到远程，或从远程复制到本机粘贴）；大文件自动分块校验并支持断线续传。"),
			"Activity" => ("活动记录", "◷", "展示本机已安全配对设备状态及本地连接/诊断日志记录（不记录任何远程桌面画面内容）。"),
			"Settings" => ("设置", "⚙", "管理本机备注名、网络及跨网段防火墙放行规则，以及查看本机接入端口与配对信息。"),
			_ => ("设备", "⌕", ""),
		};

		BreadcrumbText.Text = "工作区";
		PageTitleText.Text = title;
		bool isDevices = string.Equals(tag, "Devices", StringComparison.Ordinal);
		DevicesPage.Visibility = (isDevices ? Visibility.Visible : Visibility.Collapsed);
		PlaceholderPage.Visibility = (isDevices ? Visibility.Collapsed : Visibility.Visible);
		if (isDevices)
		{
			return;
		}

		PlaceholderIcon.Text = icon;
		PlaceholderTitle.Text = tag switch
		{
			"Sessions" => (_remoteWindows.Count > 0 ? $"当前活跃会话（{_remoteWindows.Count}）" : "暂无活跃远程会话"),
			"Transfers" => "双向文件传输与跨机粘贴",
			"Activity" => "本机状态与诊断记录",
			"Settings" => "本机与网络设置",
			_ => title,
		};
		PlaceholderDescription.Text = desc;
		PopulateSecondaryPageContent(tag);
	}

	private void PopulateSecondaryPageContent(string tag)
	{
		_settingsAutoStartBox = null;
		_settingsAutoStartStatusText = null;
		PlaceholderDetailsList.Children.Clear();
		PlaceholderDetailsCard.Visibility = Visibility.Collapsed;
		PlaceholderActionsPanel.Children.Clear();

		Style? primaryStyle = TryFindResource("PrimaryButton") as Style;
		Style? quietStyle = TryFindResource("QuietButton") as Style;

		Button CreateActionButton(string label, bool primary, RoutedEventHandler onClick)
		{
			Button btn = new Button
			{
				Content = label,
				Margin = new Thickness(5.0, 0.0, 5.0, 6.0),
				Style = (primary ? primaryStyle : quietStyle)
			};
			btn.Click += onClick;
			return btn;
		}

		switch (tag)
		{
			case "Sessions":
				if (_remoteWindows.Count > 0)
				{
					PlaceholderDetailsCard.Visibility = Visibility.Visible;
					foreach (KeyValuePair<string, RemoteControlWindow> entry in _remoteWindows)
					{
						RemoteControlWindow win = entry.Value;
						PeerDevice? matched = _devices.FirstOrDefault(d => d.DeviceId.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
						string alias = matched?.Alias ?? win.TargetPeer.Alias;
						string addr = matched?.ConnectionLabel ?? win.TargetPeer.ConnectionLabel;
						RemoteScreenInfo? screen = win.CurrentScreenInfo;
						string screenSummary = screen != null ? $"{screen.Width}×{screen.Height}" : "协商中";
						string netSummary = win.CurrentPingRttMs > 0 ? $" · {win.CurrentPingRttMs}ms · {win.CurrentBandwidthMbps:0.0} Mbps" : string.Empty;

						Border rowBorder = new Border
						{
							Background = new SolidColorBrush(Color.FromRgb(248, 250, 253)),
							BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
							BorderThickness = new Thickness(1.0),
							CornerRadius = new CornerRadius(10.0),
							Padding = new Thickness(14.0, 12.0, 14.0, 12.0),
							Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
						};
						Grid rowGrid = new Grid();
						rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
						rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

						StackPanel infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
						infoPanel.Children.Add(new TextBlock
						{
							Text = alias,
							FontSize = 14.0,
							FontWeight = FontWeights.SemiBold,
							Foreground = new SolidColorBrush(Color.FromRgb(23, 36, 58))
						});
						infoPanel.Children.Add(new TextBlock
						{
							Text = $"{addr} · 画面 {screenSummary}{netSummary}",
							FontSize = 11.5,
							Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
							Margin = new Thickness(0.0, 3.0, 0.0, 0.0)
						});
						Grid.SetColumn(infoPanel, 0);
						rowGrid.Children.Add(infoPanel);

						StackPanel actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
						actions.Children.Add(CreateActionButton(win.IsAudioMuted ? "声音: 关" : "声音: 开", primary: false, (_, _) =>
						{
							win.ToggleMuteFromOverview();
							PopulateSecondaryPageContent("Sessions");
						}));
						actions.Children.Add(CreateActionButton("前置窗口", primary: true, (_, _) =>
						{
							win.RestoreAndActivate();
						}));
						actions.Children.Add(CreateActionButton("断开", primary: false, (_, _) =>
						{
							win.Close();
						}));
						Grid.SetColumn(actions, 1);
						rowGrid.Children.Add(actions);

						rowBorder.Child = rowGrid;
						PlaceholderDetailsList.Children.Add(rowBorder);
					}
				}
				else
				{
					PlaceholderDetailsCard.Visibility = Visibility.Visible;
					PlaceholderDetailsList.Children.Add(new TextBlock
					{
						Text = "当前没有开启中的远程桌面控制窗口。双击任意已配对在线设备卡片即可立即接入，支持同时控制多台电脑并混音播放全部声音。",
						Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
						FontSize = 12.5,
						TextWrapping = TextWrapping.Wrap
					});
				}
				PlaceholderActionsPanel.Children.Add(CreateActionButton("前往设备列表", primary: true, (_, _) => SelectNavigation("Devices")));
				break;

			case "Transfers":
			{
				string receivedDir = AppPreferencesStore.Shared.GetEffectiveReceiveDirectory();
				PlaceholderDetailsCard.Visibility = Visibility.Visible;
				PlaceholderDetailsList.Children.Add(new TextBlock
				{
					Text = "当前默认接收保存目录：" + receivedDir,
					Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
					FontWeight = FontWeights.SemiBold,
					FontSize = 12.5,
					TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
				});

				IReadOnlyList<ActivityHistoryStore.TransferRecordItem> history = ActivityHistoryStore.GetRecentTransfers(40);
				if (history.Count == 0)
				{
					PlaceholderDetailsList.Children.Add(new TextBlock
					{
						Text = "暂无文件传输历史记录。在控制窗口点击「发送文件」、直接拖入文件或使用 Ctrl+V 跨机粘贴文件后将在此展示收发明细。",
						Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
						FontSize = 12.0,
						TextWrapping = TextWrapping.Wrap
					});
				}
				else
				{
					foreach (ActivityHistoryStore.TransferRecordItem item in history)
					{
						Border rowBorder = new Border
						{
							Background = new SolidColorBrush(Color.FromRgb(248, 250, 253)),
							BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
							BorderThickness = new Thickness(1.0),
							CornerRadius = new CornerRadius(9.0),
							Padding = new Thickness(12.0, 9.0, 12.0, 9.0),
							Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
						};
						Grid g = new Grid();
						g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
						g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
						g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

						bool isSend = string.Equals(item.Direction, "发送", StringComparison.Ordinal);
						Border dirBadge = new Border
						{
							Background = new SolidColorBrush(isSend ? Color.FromRgb(237, 242, 255) : Color.FromRgb(230, 247, 240)),
							CornerRadius = new CornerRadius(6.0),
							Padding = new Thickness(8.0, 3.0, 8.0, 3.0),
							VerticalAlignment = VerticalAlignment.Center,
							Margin = new Thickness(0.0, 0.0, 10.0, 0.0),
							Child = new TextBlock
							{
								Text = item.Direction,
								FontSize = 11.0,
								FontWeight = FontWeights.SemiBold,
								Foreground = new SolidColorBrush(isSend ? Color.FromRgb(53, 86, 168) : Color.FromRgb(31, 122, 92))
							}
						};
						Grid.SetColumn(dirBadge, 0);
						g.Children.Add(dirBadge);

						StackPanel meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
						meta.Children.Add(new TextBlock
						{
							Text = $"{item.FileName}  ({FormatTransferBytes(item.TotalBytes)})  ·  对端：{item.PeerName}",
							FontSize = 12.5,
							FontWeight = FontWeights.SemiBold,
							Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
							TextTrimming = TextTrimming.CharacterEllipsis
						});
						meta.Children.Add(new TextBlock
						{
							Text = $"{item.StatusText}  ·  {item.TargetPath}",
							FontSize = 11.0,
							Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
							TextTrimming = TextTrimming.CharacterEllipsis,
							Margin = new Thickness(0.0, 2.0, 0.0, 0.0)
						});
						Grid.SetColumn(meta, 1);
						g.Children.Add(meta);

						TextBlock timeText = new TextBlock
						{
							Text = item.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm"),
							FontSize = 11.0,
							Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
							VerticalAlignment = VerticalAlignment.Center,
							Margin = new Thickness(10.0, 0.0, 0.0, 0.0)
						};
						Grid.SetColumn(timeText, 2);
						g.Children.Add(timeText);

						rowBorder.Child = g;
						PlaceholderDetailsList.Children.Add(rowBorder);
					}
				}

				PlaceholderActionsPanel.Children.Add(CreateActionButton("打开接收文件夹", primary: true, (_, _) =>
				{
					try
					{
						Directory.CreateDirectory(receivedDir);
						System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(receivedDir) { UseShellExecute = true });
					}
					catch (Exception ex)
					{
						MessageBox.Show(this, "无法打开接收文件夹：" + ex.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Exclamation);
					}
				}));
				if (history.Count > 0)
				{
					PlaceholderActionsPanel.Children.Add(CreateActionButton("清空传输记录", primary: false, (_, _) =>
					{
						ActivityHistoryStore.ClearTransfers();
						PopulateSecondaryPageContent("Transfers");
					}));
				}
				break;
			}

			case "Activity":
			{
				int pairedCount = _pairedPeers?.GetAll().Count ?? 0;
				string diagPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "diagnostics.log");
				PlaceholderDetailsCard.Visibility = Visibility.Visible;
				PlaceholderDetailsList.Children.Add(new TextBlock
				{
					Text = $"设备总览：发现 {_devices.Count(d => !d.IsOffline)} 台在线 · {_devices.Count(d => d.IsOffline)} 台离线保留 · 已安全配对 {pairedCount} 台 · 活跃会话 {_remoteWindows.Count} 个",
					Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
					FontWeight = FontWeights.SemiBold,
					FontSize = 12.5,
					TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
				});

				IReadOnlyList<ActivityHistoryStore.ActivityEventItem> events = ActivityHistoryStore.GetRecentEvents(40);
				if (events.Count == 0)
				{
					PlaceholderDetailsList.Children.Add(new TextBlock
					{
						Text = "暂无连接或操作审计事件。",
						Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
						FontSize = 12.0,
						Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
					});
				}
				else
				{
					foreach (ActivityHistoryStore.ActivityEventItem ev in events)
					{
						Border evCard = new Border
						{
							Background = new SolidColorBrush(ev.IsWarning ? Color.FromRgb(255, 248, 232) : Color.FromRgb(248, 250, 253)),
							BorderBrush = new SolidColorBrush(ev.IsWarning ? Color.FromRgb(241, 220, 168) : Color.FromRgb(226, 232, 240)),
							BorderThickness = new Thickness(1.0),
							CornerRadius = new CornerRadius(8.0),
							Padding = new Thickness(12.0, 8.0, 12.0, 8.0),
							Margin = new Thickness(0.0, 0.0, 0.0, 6.0)
						};
						Grid eg = new Grid();
						eg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
						eg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
						eg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

						TextBlock cat = new TextBlock
						{
							Text = $"[{ev.Category}]",
							FontWeight = FontWeights.SemiBold,
							FontSize = 11.5,
							Foreground = new SolidColorBrush(Color.FromRgb(53, 86, 168)),
							VerticalAlignment = VerticalAlignment.Center,
							Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
						};
						Grid.SetColumn(cat, 0);
						eg.Children.Add(cat);

						TextBlock descText = new TextBlock
						{
							Text = $"{ev.PeerName} · {ev.Summary}",
							FontSize = 12.0,
							Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
							TextWrapping = TextWrapping.Wrap,
							VerticalAlignment = VerticalAlignment.Center
						};
						Grid.SetColumn(descText, 1);
						eg.Children.Add(descText);

						TextBlock ts = new TextBlock
						{
							Text = ev.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm:ss"),
							FontSize = 11.0,
							Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
							VerticalAlignment = VerticalAlignment.Center,
							Margin = new Thickness(10.0, 0.0, 0.0, 0.0)
						};
						Grid.SetColumn(ts, 2);
						eg.Children.Add(ts);

						evCard.Child = eg;
						PlaceholderDetailsList.Children.Add(evCard);
					}
				}

				string logSummary = "暂无连接或配对底层异常日志。";
				try
				{
					if (File.Exists(diagPath))
					{
						string[] lines = File.ReadLines(diagPath).TakeLast(6).ToArray();
						if (lines.Length > 0) logSummary = string.Join(Environment.NewLine, lines);
					}
				}
				catch
				{
				}
				PlaceholderDetailsList.Children.Add(new TextBlock
				{
					Text = "最近底层诊断摘要 (diagnostics.log)：",
					Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
					FontWeight = FontWeights.SemiBold,
					FontSize = 11.5,
					Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
				});
				PlaceholderDetailsList.Children.Add(new TextBlock
				{
					Text = logSummary,
					Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
					FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
					FontSize = 11.0,
					TextWrapping = TextWrapping.Wrap
				});
				PlaceholderActionsPanel.Children.Add(CreateActionButton("打开日志目录", primary: false, (_, _) =>
				{
					string dir = Path.GetDirectoryName(diagPath)!;
					Directory.CreateDirectory(dir);
					System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
				}));
				if (events.Count > 0)
				{
					PlaceholderActionsPanel.Children.Add(CreateActionButton("清空事件记录", primary: false, (_, _) =>
					{
						ActivityHistoryStore.ClearEvents();
						PopulateSecondaryPageContent("Activity");
					}));
				}
				break;
			}

			case "Settings":
			{
				AppPreferences prefs = AppPreferencesStore.Shared.Current;
				bool isElevated = IsCurrentProcessElevated();
				string localMac = WakeOnLanService.GetLocalPrimaryMacAddress() ?? "未检测到物理网卡";
				string localGpu = GpuAdapterDetector.DetectPrimaryGpu()?.Description ?? "基础软件渲染";

				PlaceholderDetailsCard.Visibility = Visibility.Visible;
				PlaceholderDetailsList.Children.Add(new TextBlock
				{
					Text = $"本机备注：{_identityStore.Identity.Alias}   ·   硬件：{localGpu}   ·   MAC：{localMac}",
					Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
					FontWeight = FontWeights.SemiBold,
					FontSize = 12.5,
					TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(0.0, 0.0, 0.0, 4.0)
				});
				PlaceholderDetailsList.Children.Add(new TextBlock
				{
					Text = $"运行权限：{(isElevated ? "管理员权限（支持 UAC 提权弹窗与高权限应用操作）" : "普通用户权限（遇到对方管理员窗口时可能受系统安全桌面限制）")}   ·   防火墙：{(_firewallReady ? "已放行同网段与跨网段" : "待配置")}",
					Foreground = new SolidColorBrush(isElevated ? Color.FromRgb(39, 139, 103) : Color.FromRgb(100, 116, 139)),
					FontSize = 11.5,
					TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
				});

				// 1. 开机自动启动（静默最小化托盘）
				bool autoStartOn = AppPreferencesStore.IsAutoStartEnabled();
				CheckBox autoStartBox = new CheckBox
				{
					Content = "开机自动启动邻控并静默隐藏至系统托盘（推荐，无需每次手动开启被控服务）",
					IsChecked = autoStartOn,
					FontSize = 13.0,
					Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
					Margin = new Thickness(0.0, 0.0, 0.0, 4.0)
				};
				TextBlock autoStartStatus = new TextBlock
				{
					FontSize = 11.5,
					TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(22.0, 0.0, 0.0, 12.0)
				};
				_settingsAutoStartBox = autoStartBox;
				_settingsAutoStartStatusText = autoStartStatus;
				UpdateAutoStartStatusText(autoStartOn);

				void ApplyAutoStartToggle(bool enable)
				{
					if (_updatingAutoStartUi)
					{
						return;
					}
					try
					{
						AppPreferencesStore.SetAutoStartEnabled(enable);
						ActivityHistoryStore.RecordEvent("系统设置", "本机", enable ? "已开启开机静默自动启动" : "已关闭开机自动启动");
						UpdateAutoStartStatusText(enable);
					}
					catch (Exception ex)
					{
						_updatingAutoStartUi = true;
						autoStartBox.IsChecked = !enable;
						_updatingAutoStartUi = false;
						UpdateAutoStartStatusText(AppPreferencesStore.IsAutoStartEnabled());
						MessageBox.Show(this, "设置开机自启失败：" + ex.Message, "设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
					}
				}

				autoStartBox.Checked += (_, _) => ApplyAutoStartToggle(true);
				autoStartBox.Unchecked += (_, _) => ApplyAutoStartToggle(false);
				PlaceholderDetailsList.Children.Add(autoStartBox);
				PlaceholderDetailsList.Children.Add(autoStartStatus);

				// 2. 长按 Esc 防误触 / 声音 / 全屏 / 防截图默认勾选
				CheckBox holdEscBox = new CheckBox
				{
					Content = "长按 Esc 1 秒退出远程控制（单击 Esc 透传给远端关闭弹窗，防止误关监控窗口）",
					IsChecked = prefs.HoldEscToExit,
					FontSize = 13.0,
					Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
					Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
				};
				holdEscBox.Click += (_, _) => AppPreferencesStore.Shared.Update(p => p with { HoldEscToExit = holdEscBox.IsChecked == true });
				PlaceholderDetailsList.Children.Add(holdEscBox);

				CheckBox defaultFullBox = new CheckBox
				{
					Content = "打开远程监控时默认采用无边框全屏铺满显示（鼠标移至边缘悬浮呼出功能栏）",
					IsChecked = prefs.DefaultFullscreen,
					FontSize = 13.0,
					Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
					Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
				};
				defaultFullBox.Click += (_, _) => AppPreferencesStore.Shared.Update(p => p with { DefaultFullscreen = defaultFullBox.IsChecked == true });
				PlaceholderDetailsList.Children.Add(defaultFullBox);

				CheckBox defaultAudioBox = new CheckBox
				{
					Content = "建立控制会话后默认自动播放并混音远程电脑系统声音",
					IsChecked = prefs.DefaultAudioEnabled,
					FontSize = 13.0,
					Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
					Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
				};
				defaultAudioBox.Click += (_, _) => AppPreferencesStore.Shared.Update(p => p with { DefaultAudioEnabled = defaultAudioBox.IsChecked == true });
				PlaceholderDetailsList.Children.Add(defaultAudioBox);

				CheckBox preventCapBox = new CheckBox
				{
					Content = "默认开启本机硬件防截屏（防止本机截图工具或录屏捕获控制窗口）",
					IsChecked = prefs.PreventLocalCaptureByDefault,
					FontSize = 13.0,
					Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
					Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
				};
				preventCapBox.Click += (_, _) => AppPreferencesStore.Shared.Update(p => p with { PreventLocalCaptureByDefault = preventCapBox.IsChecked == true });
				PlaceholderDetailsList.Children.Add(preventCapBox);

				// 3. 默认画质、帧率与 HUD 模式下拉行
				WrapPanel comboRow = new WrapPanel { Margin = new Thickness(0.0, 0.0, 0.0, 14.0) };

				ComboBox qualitySelect = new ComboBox { Width = 120.0, Margin = new Thickness(0.0, 0.0, 14.0, 6.0) };
				qualitySelect.Items.Add(new ComboBoxItem { Content = "默认画质：1080p", Tag = "1080p" });
				qualitySelect.Items.Add(new ComboBoxItem { Content = "默认画质：2K", Tag = "2k" });
				qualitySelect.Items.Add(new ComboBoxItem { Content = "默认画质：4K", Tag = "4k" });
				qualitySelect.SelectedIndex = prefs.DefaultQualityTag switch { "2k" => 1, "4k" => 2, _ => 0 };
				qualitySelect.SelectionChanged += (_, _) =>
				{
					if (qualitySelect.SelectedItem is ComboBoxItem ci && ci.Tag is string qTag)
					{
						AppPreferencesStore.Shared.Update(p => p with { DefaultQualityTag = qTag });
					}
				};
				comboRow.Children.Add(qualitySelect);

				ComboBox fpsSelect = new ComboBox { Width = 126.0, Margin = new Thickness(0.0, 0.0, 14.0, 6.0) };
				fpsSelect.Items.Add(new ComboBoxItem { Content = "默认帧率：30 帧", Tag = 30 });
				fpsSelect.Items.Add(new ComboBoxItem { Content = "默认帧率：60 帧", Tag = 60 });
				fpsSelect.Items.Add(new ComboBoxItem { Content = "默认帧率：90 帧", Tag = 90 });
				fpsSelect.Items.Add(new ComboBoxItem { Content = "默认帧率：120 帧", Tag = 120 });
				fpsSelect.SelectedIndex = prefs.DefaultFps switch { 30 => 0, 60 => 1, 90 => 2, _ => 3 };
				fpsSelect.SelectionChanged += (_, _) =>
				{
					if (fpsSelect.SelectedItem is ComboBoxItem ci && ci.Tag is int fVal)
					{
						AppPreferencesStore.Shared.Update(p => p with { DefaultFps = fVal });
					}
				};
				comboRow.Children.Add(fpsSelect);

				ComboBox hudSelect = new ComboBox { Width = 175.0, Margin = new Thickness(0.0, 0.0, 0.0, 6.0) };
				hudSelect.Items.Add(new ComboBoxItem { Content = "左上角浮标：详细指标", Tag = 0 });
				hudSelect.Items.Add(new ComboBoxItem { Content = "左上角浮标：极简 FPS+延迟", Tag = 1 });
				hudSelect.Items.Add(new ComboBoxItem { Content = "左上角浮标：默认隐藏", Tag = 2 });
				hudSelect.SelectedIndex = Math.Clamp(prefs.DefaultHudMode, 0, 2);
				hudSelect.SelectionChanged += (_, _) =>
				{
					if (hudSelect.SelectedItem is ComboBoxItem ci && ci.Tag is int hMode)
					{
						AppPreferencesStore.Shared.Update(p => p with { DefaultHudMode = hMode });
					}
				};
				comboRow.Children.Add(hudSelect);
				PlaceholderDetailsList.Children.Add(comboRow);

				// 4. 自定义文件接收目录
				WrapPanel dirRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
				TextBlock recvDirText = new TextBlock
				{
					Text = "文件接收保存路径：" + AppPreferencesStore.Shared.GetEffectiveReceiveDirectory(),
					FontSize = 12.0,
					Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
					VerticalAlignment = VerticalAlignment.Center,
					Margin = new Thickness(0.0, 0.0, 12.0, 4.0)
				};
				dirRow.Children.Add(recvDirText);
				dirRow.Children.Add(CreateActionButton("更改目录", primary: false, (_, _) =>
				{
					using var dlg = new System.Windows.Forms.FolderBrowserDialog
					{
						Description = "选择邻控接收远程文件的默认保存文件夹",
						SelectedPath = AppPreferencesStore.Shared.GetEffectiveReceiveDirectory(),
						UseDescriptionForTitle = true
					};
					if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
					{
						AppPreferencesStore.Shared.Update(p => p with { CustomReceiveDirectory = dlg.SelectedPath });
						recvDirText.Text = "文件接收保存路径：" + AppPreferencesStore.Shared.GetEffectiveReceiveDirectory();
					}
				}));
				if (!string.IsNullOrWhiteSpace(prefs.CustomReceiveDirectory))
				{
					dirRow.Children.Add(CreateActionButton("恢复默认目录", primary: false, (_, _) =>
					{
						AppPreferencesStore.Shared.Update(p => p with { CustomReceiveDirectory = null });
						recvDirText.Text = "文件接收保存路径：" + AppPreferencesStore.Shared.GetEffectiveReceiveDirectory();
					}));
				}
				PlaceholderDetailsList.Children.Add(dirRow);

				PlaceholderActionsPanel.Children.Add(CreateActionButton("编辑本机备注", primary: false, EditAlias_Click));
				PlaceholderActionsPanel.Children.Add(CreateActionButton("本机接入信息", primary: false, GeneratePairingCode_Click));
				if (!isElevated)
				{
					PlaceholderActionsPanel.Children.Add(CreateActionButton("以管理员身份重启", primary: false, (_, _) => RestartAsAdministrator()));
				}
				PlaceholderActionsPanel.Children.Add(CreateActionButton(_firewallReady ? "重配网络防火墙" : "一键配置并扫描", primary: true, (s, args) =>
				{
					ConfigureFirewall_Click(ConfigureFirewallButton, args);
					SelectNavigation("Devices");
				}));
				break;
			}
		}
	}

	private static bool IsCurrentProcessElevated()
	{
		try
		{
			using System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent();
			return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
		}
		catch
		{
			return false;
		}
	}

	private void RestartAsAdministrator()
	{
		string? exePath = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
		{
			MessageBox.Show(this, "未找到可执行文件位置。", "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}
		try
		{
			System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exePath)
			{
				UseShellExecute = true,
				Verb = "runas",
				Arguments = "--wait-instance"
			});
			ExitApplication();
		}
		catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
		{
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, "提权重启失败：" + ex.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
	}

	private static string FormatTransferBytes(long bytes)
	{
		if (bytes < 1024L) return $"{bytes} B";
		if (bytes < 1048576L) return $"{bytes / 1024.0:0.1} KB";
		if (bytes < 1073741824L) return $"{bytes / 1048576.0:0.1} MB";
		return $"{bytes / 1073741824.0:0.2} GB";
	}

	private async void SyncUpdates_Click(object sender, RoutedEventArgs e)
	{
		if (_syncRunning || _peerSessions == null)
		{
			return;
		}
		if (!_firewallReady || !_peerSessions.IsRunning)
		{
			MessageBox.Show(this, "请先完成首次「一键配置并扫描」以开启局域网加密通道。", "尚未就绪", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}

		if (!AppUpdateService.TryLocateLocalUpdatePackage(out AppUpdateService.UpdatePackageInfo? package, out string? locateReason) || package == null)
		{
			MessageBoxResult pick = MessageBox.Show(
				this,
				(locateReason ?? "未定位到可同步的单文件 LanRemote.exe。") + "\r\n\r\n是否手动选择要同步给局域网所有电脑的 LanRemote.exe？",
				"选择同步安装包",
				MessageBoxButton.YesNo,
				MessageBoxImage.Question);
			if (pick != MessageBoxResult.Yes)
			{
				return;
			}
			var dlg = new Microsoft.Win32.OpenFileDialog
			{
				Title = "选择要同步到局域网电脑的单文件 LanRemote.exe",
				Filter = "邻控单文件安装包 (LanRemote.exe)|LanRemote.exe|可执行文件 (*.exe)|*.exe",
				CheckFileExists = true
			};
			if (dlg.ShowDialog(this) != true)
			{
				return;
			}
			if (!AppUpdateService.TryInspectPackageFile(dlg.FileName, out package, out string? inspectErr) || package == null)
			{
				MessageBox.Show(this, inspectErr ?? "所选文件不是有效的邻控单文件安装包。", "文件无效", MessageBoxButton.OK, MessageBoxImage.Exclamation);
				return;
			}
		}

		SelectNavigation("Devices");
		_syncRunning = true;
		_syncStop = new CancellationTokenSource();
		SyncUpdatesButton.IsEnabled = false;
		SyncBannerPanel.Visibility = Visibility.Visible;
		SyncTitleText.Text = $"正在向局域网已配对设备同步 v{package.Version}（{(double)package.FileSize / 1048576.0:0.0} MB）";
		SyncDetailText.Text = "正在检测各已配对电脑当前版本与网络连通性…";
		SyncProgressBar.IsIndeterminate = true;
		SyncActionButton.Content = "取消同步";

		try
		{
			Progress<PeerSessionService.PeerSyncBatchProgress> progress = new Progress<PeerSessionService.PeerSyncBatchProgress>(p =>
			{
				SyncProgressBar.IsIndeterminate = false;
				SyncProgressBar.Value = Math.Clamp(p.OverallPercent, 0.0, 100.0);
				SyncDetailText.Text = $"[{p.CompletedCount}/{p.TotalCount}] {p.StatusText}";
			});

			IReadOnlyList<PeerSessionService.PeerSyncItemResult> outcomes = await _peerSessions.SyncVersionToPeersAsync(
				_devices.Where(d => !d.IsOffline).ToArray(),
				package,
				progress,
				_syncStop.Token);

			if (outcomes.Count == 0)
			{
				SyncProgressBar.IsIndeterminate = false;
				SyncProgressBar.Value = 0;
				SyncTitleText.Text = "没有可推送的目标设备";
				SyncDetailText.Text = "当前未发现带直连地址的已配对设备。请确认目标电脑已开启邻控并完成安全配对。";
			}
			else
			{
				int updated = outcomes.Count(o => o.Outcome.Status == RemoteControlClient.AppUpdateSyncStatus.UpdatedAndRestarting);
				int skipped = outcomes.Count(o => o.Outcome.Status == RemoteControlClient.AppUpdateSyncStatus.AlreadyUpToDate);
				int legacy = outcomes.Count(o => o.Outcome.Status == RemoteControlClient.AppUpdateSyncStatus.LegacyVersionUnsupported);
				int failed = outcomes.Count(o => o.Outcome.Status == RemoteControlClient.AppUpdateSyncStatus.Failed);

				SyncProgressBar.IsIndeterminate = false;
				SyncProgressBar.Value = 100;
				SyncTitleText.Text = $"同步完成 v{package.Version}：更新 {updated} 台 · 已最新 {skipped} 台" +
					(legacy > 0 ? $" · 旧版需手动升一次 {legacy} 台" : string.Empty) +
					(failed > 0 ? $" · 失败/离线 {failed} 台" : string.Empty);

				SyncDetailText.Text = string.Join("；", outcomes.Select(o => $"{o.DisplayName}({o.Address})：{o.Outcome.Message}"));
				ActivityHistoryStore.RecordEvent("版本同步", $"共 {outcomes.Count} 台在线设备", SyncTitleText.Text, failed > 0 || legacy > 0);

				if (updated > 0)
				{
					_ = Task.Run(async () =>
					{
						foreach (int delayMs in new[] { 2500, 3500, 4500 })
						{
							await Task.Delay(delayMs);
							if (_allowExit)
							{
								return;
							}
							try
							{
								_discovery.TriggerScan();
								_peerSessions?.TriggerRoutedScan();
							}
							catch
							{
							}
						}
					});
				}
			}
		}
		catch (OperationCanceledException)
		{
			SyncProgressBar.IsIndeterminate = false;
			SyncTitleText.Text = "已取消版本同步";
			SyncDetailText.Text = "可随时重新点击「一键同步版本」继续更新剩余设备。";
		}
		catch (Exception ex)
		{
			SyncProgressBar.IsIndeterminate = false;
			SyncTitleText.Text = "同步过程异常";
			SyncDetailText.Text = ex.Message;
		}
		finally
		{
			_syncRunning = false;
			SyncUpdatesButton.IsEnabled = true;
			SyncActionButton.Content = "关闭提示";
			_syncStop?.Dispose();
			_syncStop = null;
		}
	}

	private void CancelOrCloseSync_Click(object sender, RoutedEventArgs e)
	{
		if (_syncRunning)
		{
			_syncStop?.Cancel();
			SyncActionButton.Content = "正在取消…";
		}
		else
		{
			SyncBannerPanel.Visibility = Visibility.Collapsed;
		}
	}

	private void OnAppUpdateRestartRequested(PeerSessionService.PendingAppUpdate pending)
	{
		((DispatcherObject)this).Dispatcher.BeginInvoke((Action)(() =>
		{
			try
			{
				bool restartMinimized = !IsVisible || WindowState == WindowState.Minimized;
				AppUpdateService.LaunchSelfReplaceAndRestart(
					pending.StagedPath,
					pending.TargetExePath,
					Environment.ProcessId,
					restartMinimized);
				_allowExit = true;
				Close();
				Application.Current?.Shutdown();
				_ = Task.Run(async () =>
				{
					// 确保若网络/Socket 资源销毁慢于预期，3 秒后强制退出进程让更新器接管唤醒新版
					await Task.Delay(3000);
					Environment.Exit(0);
				});
			}
			catch (Exception ex)
			{
				PairingDiagnosticLog.Write("app-update-restart", pending.NewVersion, ex);
				_allowExit = false;
			}
		}));
	}

	protected override void OnClosing(CancelEventArgs e)
	{
		if (!_allowExit)
		{
			e.Cancel = true;
			HideToTray();
		}
		else
		{
			base.OnClosing(e);
		}
	}

	private void OnAutoStartChangedExternally(bool enabled)
	{
		if (Dispatcher.HasShutdownStarted)
		{
			return;
		}
		Dispatcher.BeginInvoke((Action)(() =>
		{
			if (_settingsAutoStartBox != null && _settingsAutoStartBox.IsChecked != enabled)
			{
				_updatingAutoStartUi = true;
				_settingsAutoStartBox.IsChecked = enabled;
				_updatingAutoStartUi = false;
			}
			UpdateAutoStartStatusText(enabled);
		}));
	}

	private void UpdateAutoStartStatusText(bool enabled)
	{
		if (_settingsAutoStartStatusText == null)
		{
			return;
		}
		if (enabled)
		{
			string cmd = AppPreferencesStore.GetAutoStartCommand() ?? "已写入当前用户启动项";
			_settingsAutoStartStatusText.Text = $"✓ 已启用开机静默自启（启动命令：{cmd}）";
			_settingsAutoStartStatusText.Foreground = new SolidColorBrush(Color.FromRgb(39, 139, 103));
		}
		else
		{
			_settingsAutoStartStatusText.Text = "○ 当前未开启开机自动启动（点击上方复选框可立即注册）";
			_settingsAutoStartStatusText.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
		}
	}

	protected override async void OnClosed(EventArgs e)
	{
		_hwndSource?.RemoveHook(WndProcHook);
		_hwndSource = null;
		AppPreferencesStore.AutoStartChanged -= OnAutoStartChangedExternally;
		ActivityHistoryStore.HistoryUpdated -= OnHistoryStoreUpdated;
		_syncStop?.Cancel();
		_syncStop?.Dispose();
		_syncStop = null;
		RemoteControlWindow[] array = _remoteWindows.Values.ToArray();
		for (int i = 0; i < array.Length; i++)
		{
			array[i].Close();
		}
		_trayIcon.Dispose();
		if (_peerSessions != null)
		{
			await _peerSessions.DisposeAsync();
		}
		_certificateStore?.Dispose();
		await _discovery.DisposeAsync();
		base.OnClosed(e);
	}
}
