using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using LanRemote.Models;

namespace LanRemote.Services;

public sealed class PeerSessionService : IAsyncDisposable
{
	private sealed record PeerHello(int Protocol, string Operation, string DeviceId, string DisplayName, string CertificateSha256, string ClientNonceBase64, bool SupportsAudio = false, bool SupportsReverseFileTransfer = false, bool SupportsGpuVideo = false, string? AppVersion = null, string? MacAddress = null, string? GpuSummary = null);

	private sealed record PeerProof(string ProofBase64);

	private sealed record PeerReply(string Status, string? TargetDeviceId = null, string? TargetDisplayName = null, string? TargetCertificateSha256 = null, string? TargetNonceBase64 = null, string? TargetProofBase64 = null, string? Message = null, string? SessionId = null, long LeaseEpoch = 0L, string? ScreenDeviceName = null, string? ScreenDisplayName = null, int ScreenX = 0, int ScreenY = 0, int ScreenWidth = 0, int ScreenHeight = 0, bool SupportsAudio = false, bool SupportsReverseFileTransfer = false, bool SupportsGpuVideo = false, string? TargetGpuName = null, int ScreenRefreshHz = 0, string? AppVersion = null, List<RemoteScreenInfo>? AllScreens = null, bool SupportsPrivacyShield = false, string? MacAddress = null, string? GpuSummary = null);

	internal sealed record PendingAppUpdate(string StagedPath, string TargetExePath, string NewVersion);

	private sealed record AppUpdatePeerState(string Status, string Version, string? CurrentExeSha256, bool CanSelfUpdate, string? Message);

	private sealed record AppUpdateOffer(string Action, string? Version = null, long FileSize = 0L, string? Sha256Hex = null);

	private sealed record AppUpdateResult(string Status, string? Version = null, string? Message = null);

	/// <summary>
	/// 维护当前会话中被控端剪贴板已通告的文件白名单，防止控制端越权拉取未复制的本地路径。
	/// </summary>
	private sealed class ReverseClipboardOfferState
	{
		private readonly object _gate = new object();

		private Guid _currentBatchId;

		private IReadOnlyList<ClipboardFileCollector.CollectedItem> _items = Array.Empty<ClipboardFileCollector.CollectedItem>();

		public Guid UpdateOffer(IReadOnlyList<ClipboardFileCollector.CollectedItem> items)
		{
			Guid batchId = Guid.NewGuid();
			lock (_gate)
			{
				_currentBatchId = batchId;
				_items = items;
			}
			return batchId;
		}

		public void Clear()
		{
			lock (_gate)
			{
				_currentBatchId = Guid.Empty;
				_items = Array.Empty<ClipboardFileCollector.CollectedItem>();
			}
		}

		public bool TryGetItem(Guid batchId, int itemIndex, out ClipboardFileCollector.CollectedItem? item)
		{
			lock (_gate)
			{
				if (batchId != Guid.Empty && batchId == _currentBatchId && itemIndex >= 0 && itemIndex < _items.Count)
				{
					item = _items[itemIndex];
					return true;
				}
			}
			item = null;
			return false;
		}
	}

	private sealed class AudioSendState
	{
		public volatile bool MutedByController;
	}

	private sealed class VideoStreamState
	{
		private readonly object _gate = new object();
		private int _maxWidth = 1920;
		private int _maxHeight = 1080;
		private int _targetFps = 120;
		private int _preferredQuality = 92;
		private int _profileVersion;
		private string? _desiredScreenDeviceName;
		private int _screenVersion;
		public volatile bool IsDxgiActive;

		public void ApplyProfile(int maxWidth, int maxHeight, int fps, int preferredQuality)
		{
			int w = Math.Clamp(maxWidth > 0 ? maxWidth : 1920, 640, 7680);
			int h = Math.Clamp(maxHeight > 0 ? maxHeight : 1080, 480, 4320);
			int clampedFps = Math.Clamp(fps > 0 ? fps : 120, 15, 144);
			int q = Math.Clamp(preferredQuality > 0 ? preferredQuality : 92, 75, 96);
			lock (_gate)
			{
				bool videoParamChanged = _maxWidth != w || _maxHeight != h || _preferredQuality != q;
				_maxWidth = w;
				_maxHeight = h;
				_targetFps = clampedFps;
				_preferredQuality = q;
				if (videoParamChanged)
				{
					_profileVersion++;
				}
			}
		}

		public void RequestScreenSwitch(string? deviceName)
		{
			lock (_gate)
			{
				if (!string.Equals(_desiredScreenDeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
				{
					_desiredScreenDeviceName = deviceName;
					_screenVersion++;
				}
			}
		}

		public void ReadSnapshot(out int maxWidth, out int maxHeight, out int targetFps, out int preferredQuality, out int profileVersion)
		{
			lock (_gate)
			{
				maxWidth = _maxWidth;
				maxHeight = _maxHeight;
				targetFps = _targetFps;
				preferredQuality = _preferredQuality;
				profileVersion = _profileVersion;
			}
		}

		public void ReadScreenTarget(out string? desiredDeviceName, out int screenVersion)
		{
			lock (_gate)
			{
				desiredDeviceName = _desiredScreenDeviceName;
				screenVersion = _screenVersion;
			}
		}
	}

	private sealed class ReverseOffer(TcpClient tcp, SslStream tls) : IDisposable
	{
		private int _state;

		public SslStream Tls { get; } = tls;

		public TaskCompletionSource Claimed { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		public TaskCompletionSource Finished { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		public bool TryClaim()
		{
			if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
			{
				return false;
			}
			Claimed.TrySetResult();
			return true;
		}

		public bool TryExpire()
		{
			return Interlocked.CompareExchange(ref _state, 2, 0) == 0;
		}

		public void Dispose()
		{
			Interlocked.Exchange(ref _state, 2);
			tcp.Dispose();
			Claimed.TrySetResult();
			Finished.TrySetResult();
		}
	}

	private sealed class RouteWorker(IPAddress address, CancellationTokenSource stop)
	{
		public volatile bool Online;

		public IPAddress Address { get; } = address;

		public CancellationTokenSource Stop { get; } = stop;

		public Task Task { get; set; } = System.Threading.Tasks.Task.CompletedTask;
	}

	public const int ControlPort = 39518;

	private const int MaximumActiveConnections = 8;

	private const int MaximumHandshakeMessageBytes = 16384;

	private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(20L);

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true,
		MaxDepth = 12
	};

	private readonly DeviceIdentity _identity;

	private readonly DeviceCertificateStore _certificate;

	private readonly PairedPeerStore _pairedPeers;

	private readonly PairingInviteStore _pairingInvites;

	private readonly RemoteSessionManager _remoteSessions = new RemoteSessionManager();

	private readonly SemaphoreSlim _targetInputGate = new SemaphoreSlim(1, 1);

	private readonly SemaphoreSlim _appUpdateGate = new SemaphoreSlim(1, 1);

	private readonly SemaphoreSlim _connectionSlots = new SemaphoreSlim(8, 8);

	private readonly ConcurrentDictionary<long, Task> _activeConnections = new ConcurrentDictionary<long, Task>();

	private TcpListener? _listener;

	private CancellationTokenSource? _stop;

	private Task? _acceptTask;

	private long _connectionId;

	private int _disposeStarted;

	private readonly Dispatcher? _dispatcher;

	private readonly SemaphoreSlim _routedScanSignal;

	private readonly ConcurrentDictionary<string, PeerDevice> _routedDiscoveries;

	private readonly ConcurrentDictionary<string, PeerDevice> _incomingDiscoveries;

	private Task _routedDiscovery;

	private readonly ConcurrentDictionary<string, ReverseOffer> _reverseOffers;

	private readonly Dictionary<string, RouteWorker> _routes;

	private readonly object _routeGate;

	public bool IsRunning => _listener != null;

	public event Action<string>? StatusChanged;

	public event Action<string>? FileReceived;

	public event Action<PeerDevice>? LinkAvailable;

	public event Action<string>? LinkUnavailable;

	internal event Action<PendingAppUpdate>? AppUpdateRestartRequested;

	public PeerSessionService(DeviceIdentity identity, DeviceCertificateStore certificate, PairedPeerStore pairedPeers, PairingInviteStore pairingInvites)
	{
		Application current = Application.Current;
		_dispatcher = ((current != null) ? ((DispatcherObject)current).Dispatcher : null);
		_routedScanSignal = new SemaphoreSlim(0, 1);
		_routedDiscoveries = new ConcurrentDictionary<string, PeerDevice>(StringComparer.OrdinalIgnoreCase);
		_incomingDiscoveries = new ConcurrentDictionary<string, PeerDevice>(StringComparer.OrdinalIgnoreCase);
		_routedDiscovery = Task.CompletedTask;
		_reverseOffers = new ConcurrentDictionary<string, ReverseOffer>(StringComparer.OrdinalIgnoreCase);
		_routes = new Dictionary<string, RouteWorker>(StringComparer.OrdinalIgnoreCase);
		_routeGate = new object();
		_identity = identity;
		_certificate = certificate;
		_pairedPeers = pairedPeers;
		_pairingInvites = pairingInvites;
	}

	public void Start()
	{
		Start(IPAddress.Any);
	}

	internal void Start(IPAddress bindAddress)
	{
		if (_listener != null)
		{
			return;
		}
		TcpListener listener = new TcpListener(bindAddress, 39518);
		listener.Start(32);
		_listener = listener;
		_stop = new CancellationTokenSource();
		CancellationToken stop = _stop.Token;
		_acceptTask = Task.Run(() => AcceptLoopAsync(listener, stop));
		StartSavedRoutes();
		if (bindAddress.Equals(IPAddress.Any))
		{
			_routedDiscovery = Task.Run(() => DiscoverRoutedPeersAsync(stop));
		}
		StatusChanged?.Invoke($"安全会话服务已启动 · TCP {39518}");
	}

	public async Task PairAsync(PeerDevice peer, string pairingCode, CancellationToken cancellationToken = default(CancellationToken))
	{
		PeerDevice peerDevice = await PairCoreAsync(peer, pairingCode, cancellationToken);
		if (peerDevice.UsesSavedAddress && IPAddress.TryParse(peerDevice.Address, out IPAddress address))
		{
			StartRoute(peerDevice.DeviceId, address);
		}
	}

	private async Task<PeerDevice> PairCoreAsync(PeerDevice peer, string pairingCode, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(peer, "peer");
		PairedPeerInfo pairedPeerInfo = _pairedPeers.Find(peer.DeviceId);
		if ((object)pairedPeerInfo != null)
		{
			CryptographicOperations.ZeroMemory(pairedPeerInfo.PairSecret);
			throw new InvalidOperationException("这台设备已经配对；请先在设置中取消配对后再重新建立信任。");
		}
		if (!PairingCodeProtocol.IsValidCode(pairingCode))
		{
			throw new ArgumentException("请输入对方显示的完整 16 位配对码。", "pairingCode");
		}
		if (!IPAddress.TryParse(peer.Address, out IPAddress address) || !(peer.UsesSavedAddress ? LanNetworkPolicy.IsPrivateIpv4(address) : LanNetworkPolicy.IsSameLocalSubnet(address)))
		{
			throw new InvalidOperationException("目标设备不在本机的局域网子网内。");
		}
		if (peer.ControlPort != 39518)
		{
			throw new InvalidOperationException("目标设备的安全会话端口不受支持，请确认两端使用相同版本。");
		}
		using TcpClient client = new TcpClient(AddressFamily.InterNetwork)
		{
			NoDelay = true
		};
		await ConnectForPairingAsync(client, address, peer.ControlPort, cancellationToken);
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(HandshakeTimeout);
		string remoteCertificateSha256 = null;
		string targetId = peer.DeviceId;
		using SslStream tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (object _, X509Certificate? remoteCertificate, X509Chain? _, SslPolicyErrors _) =>
		{
			if (!DeviceCertificateStore.IsValidDeviceCertificate(remoteCertificate, out string deviceId) || deviceId.Equals(_identity.DeviceId, StringComparison.OrdinalIgnoreCase) || (peer.DeviceId.Length != 0 && !deviceId.Equals(peer.DeviceId, StringComparison.OrdinalIgnoreCase)))
			{
				return false;
			}
			string certHashString = remoteCertificate.GetCertHashString(HashAlgorithmName.SHA256);
			string expectedCertificateSha = peer.ExpectedCertificateSha256;
			if (expectedCertificateSha != null && !certHashString.Equals(expectedCertificateSha, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			PairedPeerInfo pairedPeerInfo2 = _pairedPeers.Find(deviceId);
			if ((object)pairedPeerInfo2 != null)
			{
				CryptographicOperations.ZeroMemory(pairedPeerInfo2.PairSecret);
				if (!certHashString.Equals(pairedPeerInfo2.CertificateSha256, StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
			}
			targetId = deviceId;
			remoteCertificateSha256 = certHashString;
			return true;
		});
		X509CertificateCollection x509CertificateCollection = new X509CertificateCollection();
		x509CertificateCollection.Add(_certificate.Certificate);
		X509CertificateCollection clientCertificates = x509CertificateCollection;
		try
		{
			await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
			{
				TargetHost = peer.DeviceId,
				ClientCertificates = clientCertificates,
				EnabledSslProtocols = (SslProtocols.Tls12 | SslProtocols.Tls13),
				CertificateRevocationCheckMode = X509RevocationMode.NoCheck
			}, timeout.Token);
		}
		catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
		{
			PairingDiagnosticLog.Write("pair-client-tls-timeout", peer.Address, ex);
			throw new IOException("已连到 " + peer.Address + "，但安全握手超时。请确认对方运行的是邻控新版，并查看对方的 diagnostics.log。", ex);
		}
		catch (Exception ex2) when ((ex2 is IOException || ex2 is AuthenticationException) ? true : false)
		{
			PairingDiagnosticLog.Write("pair-client-tls", peer.DeviceId + "@" + peer.Address, ex2);
			throw new IOException("已连接到目标电脑，但未能建立 TLS 安全连接。请确认两端均已更新。若重试仍失败，请查看目标电脑的 diagnostics.log；本机日志：" + PairingDiagnosticLog.PathOnDisk, ex2);
		}
		if (string.IsNullOrWhiteSpace(remoteCertificateSha256))
		{
			throw new AuthenticationException("目标设备没有提供有效的邻控设备证书。");
		}
		byte[] clientNonce = RandomNumberGenerator.GetBytes(32);
		byte[] targetNonce = null;
		byte[] targetProof = null;
		byte[] controllerProof = null;
		try
		{
			PeerHello message = new PeerHello(1, "pair", _identity.DeviceId, _identity.Alias, _certificate.Sha256, Convert.ToBase64String(clientNonce));
			await WriteMessageAsync(tls, message, timeout.Token);
			PeerReply peerReply = await ReadPairingResponseAsync<PeerReply>(tls, "等待目标电脑返回配对挑战", peer, timeout.Token);
			if (!string.Equals(peerReply.Status, "challenge", StringComparison.Ordinal))
			{
				throw new InvalidOperationException(peerReply.Message ?? "目标设备当前不能配对。");
			}
			if (!string.Equals(peerReply.TargetDeviceId, targetId, StringComparison.OrdinalIgnoreCase) || !string.Equals(peerReply.TargetCertificateSha256, remoteCertificateSha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new AuthenticationException("配对目标的网络身份与目标设备列表不一致。");
			}
			targetNonce = DecodeNonce(peerReply.TargetNonceBase64);
			PairingExchange exchange = new PairingExchange(_identity.DeviceId, targetId, _certificate.Sha256, remoteCertificateSha256, clientNonce, targetNonce);
			targetProof = DecodeProof(peerReply.TargetProofBase64);
			if (!PairingCodeProtocol.VerifyProof(pairingCode, exchange, "target", targetProof))
			{
				throw new AuthenticationException("配对码不匹配或目标电脑已重新生成配对码；请确认目标电脑当前显示的配对码后重试。");
			}
			controllerProof = PairingCodeProtocol.ComputeProof(pairingCode, exchange, "controller");
			await WriteMessageAsync(tls, new PeerProof(Convert.ToBase64String(controllerProof)), timeout.Token);
			PeerReply peerReply2 = await ReadPairingResponseAsync<PeerReply>(tls, "等待目标电脑确认配对", peer, timeout.Token);
			if (!string.Equals(peerReply2.Status, "paired", StringComparison.Ordinal))
			{
				throw new InvalidOperationException(peerReply2.Message ?? "目标设备没有完成配对。");
			}
			byte[] array = PairingCodeProtocol.DerivePairSecret(pairingCode, exchange);
			try
			{
				string text = SafeDisplayName(peerReply2.TargetDisplayName, peer.Alias);
				bool isRoutedAddress = peer.UsesSavedAddress || !LanNetworkPolicy.IsSameLocalSubnet(address);
				_pairedPeers.Pair(new PairedPeerInfo(targetId, text, remoteCertificateSha256, array, DateTime.UtcNow, isRoutedAddress ? address.ToString() : null));
				return new PeerDevice
				{
					DeviceId = targetId,
					Alias = text,
					HostName = text,
					Address = address.ToString(),
					ControlPort = 39518,
					UsesSavedAddress = isRoutedAddress,
					IsPaired = true,
					LastSeenUtc = DateTime.UtcNow,
					ExpectedCertificateSha256 = remoteCertificateSha256
				};
			}
			finally
			{
				CryptographicOperations.ZeroMemory(array);
			}
		}
		catch (OperationCanceledException ex3) when (!cancellationToken.IsCancellationRequested)
		{
			PairingDiagnosticLog.Write("pair-client-proof-timeout", peer.Address, ex3);
			throw new IOException("已与 " + peer.Address + " 建立安全连接，但等待配对确认超时。请确认对方在线后重试。", ex3);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(clientNonce);
			if (targetNonce != null)
			{
				CryptographicOperations.ZeroMemory(targetNonce);
			}
			if (targetProof != null)
			{
				CryptographicOperations.ZeroMemory(targetProof);
			}
			if (controllerProof != null)
			{
				CryptographicOperations.ZeroMemory(controllerProof);
			}
		}
	}

	private static async Task ConnectForPairingAsync(TcpClient client, IPAddress address, int port, CancellationToken cancellationToken)
	{
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(TimeSpan.FromSeconds(6L));
		try
		{
			await client.ConnectAsync(address, port, deadline.Token);
		}
		catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
		{
			PairingDiagnosticLog.Write("pair-client-connect-timeout", address.ToString(), ex);
			throw new IOException($"连不到 {address}:{port}，尚未验证配对码。跨楼时，请在能访问对方的一侧发起配对。", ex);
		}
		catch (SocketException ex2) when (!cancellationToken.IsCancellationRequested)
		{
			PairingDiagnosticLog.Write("pair-client-connect", address.ToString(), ex2);
			throw new IOException($"连不到 {address}:{port}。请确认对方邻控已启动且地址正确。跨楼配对请从网络可达的一侧发起。", ex2);
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
		{
			return;
		}
		CancellationTokenSource stop = _stop;
		TcpListener listener = _listener;
		if (stop != null && listener != null)
		{
			stop.Cancel();
			listener.Stop();
			await StopRoutesAsync();
			await _routedDiscovery;
			if (_acceptTask != null)
			{
				try
				{
					await _acceptTask;
				}
				catch (OperationCanceledException)
				{
				}
				catch (SocketException)
				{
				}
			}
			Task[] tasks = _activeConnections.Values.ToArray();
			try
			{
				await Task.WhenAll(tasks);
			}
			catch (OperationCanceledException)
			{
			}
		}
		await _remoteSessions.DisposeAsync();
		_targetInputGate.Dispose();
		_appUpdateGate.Dispose();
		_routedScanSignal.Dispose();
		stop?.Dispose();
		_stop = null;
		_listener = null;
	}

	private async Task AcceptLoopAsync(TcpListener listener, CancellationToken stopToken)
	{
		while (!stopToken.IsCancellationRequested)
		{
			TcpClient tcpClient;
			try
			{
				tcpClient = await listener.AcceptTcpClientAsync(stopToken);
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch (ObjectDisposedException)
			{
				break;
			}
			catch (SocketException) when (stopToken.IsCancellationRequested)
			{
				break;
			}
			catch (SocketException)
			{
				continue;
			}
			if (!(tcpClient.Client.RemoteEndPoint is IPEndPoint iPEndPoint) || !LanNetworkPolicy.IsPrivateIpv4(iPEndPoint.Address) || !_connectionSlots.Wait(0))
			{
				tcpClient.Dispose();
				continue;
			}
			try
			{
				tcpClient.NoDelay = true;
			}
			catch
			{
			}
			long num = Interlocked.Increment(ref _connectionId);
			TaskCompletionSource taskCompletionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_activeConnections[num] = taskCompletionSource.Task;
			HandleConnectionTrackedAsync(num, tcpClient, stopToken, taskCompletionSource);
		}
	}

	private async Task HandleConnectionTrackedAsync(long id, TcpClient client, CancellationToken stopToken, TaskCompletionSource completion)
	{
		string remoteEndpoint = client.Client.RemoteEndPoint?.ToString();
		try
		{
			await HandleConnectionAsync(client, stopToken);
		}
		catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
		{
		}
		catch (Exception exception)
		{
			PairingDiagnosticLog.Write("peer-session-server", remoteEndpoint, exception);
		}
		finally
		{
			client.Dispose();
			_connectionSlots.Release();
			_activeConnections.TryRemove(id, out Task _);
			completion.TrySetResult();
		}
	}

	private async Task HandleConnectionAsync(TcpClient client, CancellationToken stopToken)
	{
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
		timeout.CancelAfter(HandshakeTimeout);
		using SslStream tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (object _, X509Certificate? remoteCertificate, X509Chain? _, SslPolicyErrors _) => DeviceCertificateStore.IsValidDeviceCertificate(remoteCertificate, out string _));
		await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
		{
			ServerCertificate = _certificate.Certificate,
			ClientCertificateRequired = true,
			EnabledSslProtocols = (SslProtocols.Tls12 | SslProtocols.Tls13),
			CertificateRevocationCheckMode = X509RevocationMode.NoCheck
		}, timeout.Token);
		await HandleAuthenticatedRequestAsync(client, tls, timeout, stopToken);
	}

	private async Task HandleAuthenticatedRequestAsync(TcpClient client, SslStream tls, CancellationTokenSource timeout, CancellationToken stopToken, bool reverseTarget = false)
	{
		X509Certificate remoteCertificate = tls.RemoteCertificate;
		if (!DeviceCertificateStore.IsValidDeviceCertificate(remoteCertificate, out string controllerId))
		{
			await WriteFailureAsync(tls, "invalid-certificate", "控制端设备证书无效；请在两台电脑都更新到同一版本后重试。", timeout.Token);
			return;
		}
		string controllerFingerprint = remoteCertificate.GetCertHashString(HashAlgorithmName.SHA256);
		PeerHello hello = await ReadMessageAsync<PeerHello>(tls, timeout.Token);
		if (hello.Protocol != 1)
		{
			await WriteFailureAsync(tls, "protocol-mismatch", "两台电脑运行的邻控版本不一致。请在两台电脑安装同一版本后重试。", timeout.Token);
			return;
		}
		if (!string.Equals(hello.DeviceId, controllerId, StringComparison.OrdinalIgnoreCase) || !string.Equals(hello.CertificateSha256, controllerFingerprint, StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(hello.DeviceId ?? "", "N", out var _))
		{
			await WriteFailureAsync(tls, "invalid-hello", "控制端设备身份与证书不匹配。请重启两端邻控后重试；若仍失败，请查看 diagnostics.log。", timeout.Token);
			return;
		}
		if (!reverseTarget || hello.Operation == "session" || hello.Operation == "app-update")
		{
			byte[] clientNonce = DecodeNonce(hello.ClientNonceBase64);
			try
			{
				switch (hello.Operation)
				{
				case "identify":
					ObserveIncomingDiscovery(hello, controllerFingerprint);
					await WriteMessageAsync(tls, new PeerReply("identified", _identity.DeviceId, _identity.Alias, _certificate.Sha256, null, null, null, null, 0L, AppVersion: AppUpdateService.GetCurrentAppVersionString(), MacAddress: WakeOnLanService.GetLocalPrimaryMacAddress(), GpuSummary: GpuAdapterDetector.DetectPrimaryGpu()?.Description), timeout.Token);
					break;
				case "pair":
					await HandlePairingAsync(tls, hello, controllerFingerprint, clientNonce, timeout.Token);
					break;
				case "authenticate":
					await HandleAuthenticationAsync(tls, hello, controllerFingerprint, clientNonce, timeout.Token);
					break;
				case "reverse":
					if (await HandleAuthenticationAsync(tls, hello, controllerFingerprint, clientNonce, timeout.Token))
					{
						await OfferReverseConnectionAsync(client, tls, hello, stopToken);
					}
					break;
				case "session":
					await HandleRemoteSessionAsync(tls, hello, controllerFingerprint, clientNonce, timeout);
					break;
				case "app-update":
					await HandleAppUpdateAsync(tls, hello, controllerFingerprint, clientNonce, timeout);
					break;
				default:
					await WriteFailureAsync(tls, "unsupported", "请求类型不受支持。", timeout.Token);
					break;
				}
				return;
			}
			finally
			{
				CryptographicOperations.ZeroMemory(clientNonce);
			}
		}
		await WriteFailureAsync(tls, "unsupported", "回连通道仅接受已配对的控制会话。", timeout.Token);
	}

	private async Task HandlePairingAsync(SslStream tls, PeerHello hello, string controllerFingerprint, byte[] clientNonce, CancellationToken cancellationToken)
	{
		PairedPeerInfo existing = _pairedPeers.Find(hello.DeviceId);
		if ((object)existing != null && !existing.CertificateSha256.Equals(controllerFingerprint, StringComparison.OrdinalIgnoreCase))
		{
			CryptographicOperations.ZeroMemory(existing.PairSecret);
			await WriteFailureAsync(tls, "already-paired", "设备 ID 已与另一张证书建立信任。请先在目标电脑解除旧配对后再试。", cancellationToken);
			return;
		}
		if ((object)existing != null)
		{
			CryptographicOperations.ZeroMemory(existing.PairSecret);
		}
		if (_pairingInvites.TryRead(out PairingInvite invite) && (object)invite != null)
		{
			byte[] targetNonce = RandomNumberGenerator.GetBytes(32);
			byte[] targetProof = null;
			byte[] controllerProof = null;
			byte[] secret = null;
			try
			{
				PairingExchange exchange = new PairingExchange(hello.DeviceId, _identity.DeviceId, controllerFingerprint, _certificate.Sha256, clientNonce, targetNonce);
				targetProof = PairingCodeProtocol.ComputeProof(invite.Code, exchange, "target");
				PeerReply message = new PeerReply("challenge", _identity.DeviceId, _identity.Alias, _certificate.Sha256, Convert.ToBase64String(targetNonce), Convert.ToBase64String(targetProof), null, null, 0L);
				await WriteMessageAsync(tls, message, cancellationToken);
				controllerProof = DecodeProof((await ReadMessageAsync<PeerProof>(tls, cancellationToken)).ProofBase64);
				if (!PairingCodeProtocol.VerifyProof(invite.Code, exchange, "controller", controllerProof))
				{
					await WriteFailureAsync(tls, "invalid-proof", "配对验证失败。", cancellationToken);
					return;
				}
				secret = PairingCodeProtocol.DerivePairSecret(invite.Code, exchange);
				PairedPeerInfo pairedPeer = new PairedPeerInfo(hello.DeviceId, SafeDisplayName(hello.DisplayName, "邻控设备"), controllerFingerprint, secret, DateTime.UtcNow, existing?.RoutedAddress);
				if (!_pairingInvites.ExecuteIfCurrent(invite.Code, () =>
				{
					_pairedPeers.Pair(pairedPeer);
				}))
				{
					await WriteFailureAsync(tls, "invite-regenerated", "配对过程中配对码已重新生成。请在目标电脑查看当前配对码后重试。", cancellationToken);
				}
				else
				{
					await WriteMessageAsync(tls, new PeerReply("paired", _identity.DeviceId, _identity.Alias, _certificate.Sha256, null, null, null, null, 0L), cancellationToken);
				}
				return;
			}
			finally
			{
				CryptographicOperations.ZeroMemory(targetNonce);
				if (targetProof != null)
				{
					CryptographicOperations.ZeroMemory(targetProof);
				}
				if (controllerProof != null)
				{
					CryptographicOperations.ZeroMemory(controllerProof);
				}
				if (secret != null)
				{
					CryptographicOperations.ZeroMemory(secret);
				}
			}
		}
		await WriteFailureAsync(tls, "invite-required", "请先在这台电脑上生成配对码。", cancellationToken);
	}

	private async Task<bool> HandleAuthenticationAsync(SslStream tls, PeerHello hello, string controllerFingerprint, byte[] clientNonce, CancellationToken cancellationToken)
	{
		PairedPeerInfo paired = _pairedPeers.Find(hello.DeviceId);
		if ((object)paired == null || !paired.CertificateSha256.Equals(controllerFingerprint, StringComparison.OrdinalIgnoreCase))
		{
			await WriteFailureAsync(tls, "not-paired", "此设备尚未配对，或设备证书已经变化。", cancellationToken);
			return false;
		}
		byte[] targetNonce = RandomNumberGenerator.GetBytes(32);
		byte[] targetProof = null;
		byte[] controllerProof = null;
		try
		{
			PairingExchange exchange = new PairingExchange(hello.DeviceId, _identity.DeviceId, controllerFingerprint, _certificate.Sha256, clientNonce, targetNonce);
			targetProof = PairingCodeProtocol.ComputeKeyedProof(paired.PairSecret, exchange, "target");
			await WriteMessageAsync(tls, new PeerReply("auth-challenge", _identity.DeviceId, _identity.Alias, _certificate.Sha256, Convert.ToBase64String(targetNonce), Convert.ToBase64String(targetProof), null, null, 0L, AppVersion: AppUpdateService.GetCurrentAppVersionString(), MacAddress: WakeOnLanService.GetLocalPrimaryMacAddress(), GpuSummary: GpuAdapterDetector.DetectPrimaryGpu()?.Description), cancellationToken);
			controllerProof = DecodeProof((await ReadMessageAsync<PeerProof>(tls, cancellationToken)).ProofBase64);
			if (!PairingCodeProtocol.VerifyKeyedProof(paired.PairSecret, exchange, "controller", controllerProof))
			{
				await WriteFailureAsync(tls, "auth-failed", "配对设备身份验证失败。", cancellationToken);
				return false;
			}
			_pairedPeers.UpdatePeerMetadata(hello.DeviceId, hello.MacAddress, null, hello.GpuSummary, hello.AppVersion);
			await WriteMessageAsync(tls, new PeerReply("authenticated", null, null, null, null, null, null, null, 0L), cancellationToken);
			return true;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(targetNonce);
			CryptographicOperations.ZeroMemory(paired.PairSecret);
			if (targetProof != null)
			{
				CryptographicOperations.ZeroMemory(targetProof);
			}
			if (controllerProof != null)
			{
				CryptographicOperations.ZeroMemory(controllerProof);
			}
		}
	}

	private async Task<bool> VerifyPairedControllerProofAsync(SslStream tls, PeerHello hello, string controllerFingerprint, byte[] clientNonce, CancellationToken cancellationToken)
	{
		PairedPeerInfo paired = _pairedPeers.Find(hello.DeviceId);
		if ((object)paired == null || !paired.CertificateSha256.Equals(controllerFingerprint, StringComparison.OrdinalIgnoreCase))
		{
			await WriteFailureAsync(tls, "not-paired", "此设备尚未配对，或设备证书已经变化。", cancellationToken);
			return false;
		}
		byte[] targetNonce = RandomNumberGenerator.GetBytes(32);
		byte[] targetProof = null;
		byte[] controllerProof = null;
		try
		{
			PairingExchange exchange = new PairingExchange(hello.DeviceId, _identity.DeviceId, controllerFingerprint, _certificate.Sha256, clientNonce, targetNonce);
			targetProof = PairingCodeProtocol.ComputeKeyedProof(paired.PairSecret, exchange, "target");
			await WriteMessageAsync(tls, new PeerReply("auth-challenge", _identity.DeviceId, _identity.Alias, _certificate.Sha256, Convert.ToBase64String(targetNonce), Convert.ToBase64String(targetProof), null, null, 0L, AppVersion: AppUpdateService.GetCurrentAppVersionString(), MacAddress: WakeOnLanService.GetLocalPrimaryMacAddress(), GpuSummary: GpuAdapterDetector.DetectPrimaryGpu()?.Description), cancellationToken);
			controllerProof = DecodeProof((await ReadMessageAsync<PeerProof>(tls, cancellationToken)).ProofBase64);
			if (!PairingCodeProtocol.VerifyKeyedProof(paired.PairSecret, exchange, "controller", controllerProof))
			{
				await WriteFailureAsync(tls, "auth-failed", "配对设备身份验证失败。", cancellationToken);
				return false;
			}
			return true;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(paired.PairSecret);
			CryptographicOperations.ZeroMemory(targetNonce);
			if (targetProof != null)
			{
				CryptographicOperations.ZeroMemory(targetProof);
			}
			if (controllerProof != null)
			{
				CryptographicOperations.ZeroMemory(controllerProof);
			}
		}
	}

	private async Task HandleAppUpdateAsync(SslStream tls, PeerHello hello, string controllerFingerprint, byte[] clientNonce, CancellationTokenSource handshakeTimeout)
	{
		if (!await VerifyPairedControllerProofAsync(tls, hello, controllerFingerprint, clientNonce, handshakeTimeout.Token))
		{
			return;
		}
		if (!await _appUpdateGate.WaitAsync(0, handshakeTimeout.Token))
		{
			await WriteMessageAsync(tls, new AppUpdatePeerState("update-busy", AppUpdateService.GetCurrentAppVersionString(), null, CanSelfUpdate: false, "此电脑正在接收另一路版本同步，请稍后再试。"), handshakeTimeout.Token);
			return;
		}

		handshakeTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
		using CancellationTokenSource transferTimeout = CancellationTokenSource.CreateLinkedTokenSource(handshakeTimeout.Token);
		transferTimeout.CancelAfter(TimeSpan.FromMinutes(3));
		CancellationToken ct = transferTimeout.Token;
		string? stagedPath = null;
		try
		{
			bool canSelfUpdate = AppUpdateService.CanSelfUpdateCurrentProcess(out string? targetExePath, out string? currentSha256, out string? reason);
			await WriteMessageAsync(tls, new AppUpdatePeerState("update-ready", AppUpdateService.GetCurrentAppVersionString(), currentSha256, canSelfUpdate, reason), ct);

			AppUpdateOffer offer = await ReadMessageAsync<AppUpdateOffer>(tls, ct);
			if (string.Equals(offer.Action, "skip", StringComparison.OrdinalIgnoreCase))
			{
				await WriteMessageAsync(tls, new AppUpdateResult("skipped", AppUpdateService.GetCurrentAppVersionString(), "版本已一致，无需更新。"), ct);
				return;
			}
			if (!canSelfUpdate || string.IsNullOrWhiteSpace(targetExePath))
			{
				await WriteMessageAsync(tls, new AppUpdateResult("failed", null, reason ?? "目标设备当前运行模式不支持原地自更新。"), ct);
				return;
			}
			if (!string.Equals(offer.Action, "push", StringComparison.OrdinalIgnoreCase) ||
				offer.FileSize < AppUpdateService.MinimumStandaloneExeBytes ||
				offer.FileSize > AppUpdateService.MaximumUpdatePackageBytes ||
				string.IsNullOrWhiteSpace(offer.Sha256Hex))
			{
				await WriteMessageAsync(tls, new AppUpdateResult("failed", null, "更新包参数无效或超出安全限制。"), ct);
				return;
			}

			stagedPath = AppUpdateService.GetStagingFilePathForTarget(targetExePath);
			byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(131072);
			try
			{
				using FileStream fs = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.SequentialScan);
				long remaining = offer.FileSize;
				while (remaining > 0)
				{
					int toRead = (int)Math.Min(buffer.Length, remaining);
					int read = await tls.ReadAsync(buffer.AsMemory(0, toRead), ct);
					if (read <= 0)
					{
						throw new EndOfStreamException("接收更新包流提前中断。");
					}
					await fs.WriteAsync(buffer.AsMemory(0, read), ct);
					remaining -= read;
				}
				await fs.FlushAsync(ct);
			}
			finally
			{
				System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
			}

			if (!AppUpdateService.VerifyStagedExecutable(stagedPath, offer.FileSize, offer.Sha256Hex, out string? verifiedVer, out string? verifyError))
			{
				TryDeleteStagedFile(stagedPath);
				stagedPath = null;
				await WriteMessageAsync(tls, new AppUpdateResult("failed", null, verifyError ?? "更新包校验失败。"), ct);
				return;
			}

			string finalStagedPath = stagedPath;
			stagedPath = null;
			await WriteMessageAsync(tls, new AppUpdateResult("update-staged", verifiedVer, $"已通过 SHA-256 校验，正在重启切换至 v{verifiedVer}"), ct);
			await tls.FlushAsync(ct);

			StatusChanged?.Invoke($"已接收加密更新 v{verifiedVer}，正在自动重启生效…");
			_ = Task.Run(async () =>
			{
				await Task.Delay(180);
				AppUpdateRestartRequested?.Invoke(new PendingAppUpdate(finalStagedPath, targetExePath, verifiedVer ?? ""));
			});
		}
		catch (Exception ex)
		{
			if (stagedPath != null)
			{
				TryDeleteStagedFile(stagedPath);
			}
			PairingDiagnosticLog.Write("app-update-receive", hello.DeviceId, ex);
			try
			{
				await WriteMessageAsync(tls, new AppUpdateResult("failed", null, ex.Message), CancellationToken.None);
			}
			catch
			{
			}
		}
		finally
		{
			_appUpdateGate.Release();
		}
	}

	private static void TryDeleteStagedFile(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
		}
		catch
		{
		}
	}

	private async Task HandleRemoteSessionAsync(SslStream tls, PeerHello hello, string controllerFingerprint, byte[] clientNonce, CancellationTokenSource handshakeTimeout)
	{
		if (!await VerifyPairedControllerProofAsync(tls, hello, controllerFingerprint, clientNonce, handshakeTimeout.Token))
		{
			return;
		}
		handshakeTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
		ControlLease lease = _remoteSessions.RequestControl(hello.DeviceId, _identity.DeviceId);
		CancellationTokenSource sessionStop = CancellationTokenSource.CreateLinkedTokenSource(handshakeTimeout.Token, lease.Revoked);
		try
		{
			bool enteredGate = false;
			bool sessionStarted = false;
			RemoteInputInjector injector = null;
			Dictionary<Guid, FileTransferReceiver> incomingTransfers = new Dictionary<Guid, FileTransferReceiver>();
			try
			{
				try
				{
					await _targetInputGate.WaitAsync(sessionStop.Token);
					enteredGate = true;
					if (!_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
					{
						return;
					}
					IReadOnlyList<RemoteScreenInfo> allScreens = DesktopCaptureService.GetAllScreenInfos();
					RemoteScreenInfo screen = allScreens.FirstOrDefault(s => s.IsPrimary) ?? DesktopCaptureService.GetPrimaryScreenInfo();
					injector = new RemoteInputInjector();
					bool peerSupportsAudio = hello.SupportsAudio;
					bool peerSupportsReverseFiles = hello.SupportsReverseFileTransfer;
					bool peerSupportsGpuVideo = hello.SupportsGpuVideo;
					GpuAdapterDetector.GpuAdapterInfo? primaryGpu = GpuAdapterDetector.DetectPrimaryGpu();
					string? targetGpuName = primaryGpu?.Description;
					bool supportsPrivacyShield = PrivacyShieldService.IsOsSupported();
					await WriteMessageAsync(tls, new PeerReply("session-start", _identity.DeviceId, _identity.Alias, null, null, null, null, lease.SessionId.ToString("D"), lease.Epoch, screen.DeviceName, screen.DisplayName, screen.X, screen.Y, screen.Width, screen.Height, SupportsAudio: true, SupportsReverseFileTransfer: true, SupportsGpuVideo: targetGpuName != null, TargetGpuName: targetGpuName, ScreenRefreshHz: screen.RefreshHz, AllScreens: allScreens.ToList(), SupportsPrivacyShield: supportsPrivacyShield, MacAddress: WakeOnLanService.GetLocalPrimaryMacAddress(), GpuSummary: targetGpuName), sessionStop.Token);
					sessionStarted = true;
					string peerLabel = SafeDisplayName(hello.DisplayName, "局域网设备");
					StatusChanged?.Invoke(peerLabel + " 正在控制本机");
					ActivityHistoryStore.RecordEvent("被控会话", peerLabel, $"建立加密控制会话（画面 {screen.Width}×{screen.Height}）");
					_pairedPeers.UpdatePeerMetadata(hello.DeviceId, hello.MacAddress, null, hello.GpuSummary, hello.AppVersion);
					using PrioritizedStreamWriter streamWriter = new PrioritizedStreamWriter();
					ReverseClipboardOfferState clipboardOffers = new ReverseClipboardOfferState();
					AudioSendState audioState = new AudioSendState();
					VideoStreamState videoState = new VideoStreamState();
					using PrivacyShieldService privacyShield = new PrivacyShieldService();
					Channel<RemoteWirePacket> filePackets = Channel.CreateBounded<RemoteWirePacket>(new BoundedChannelOptions(8)
					{
						SingleReader = true,
						SingleWriter = true
					});
					Channel<RemoteWirePacket> reverseFilePackets = Channel.CreateBounded<RemoteWirePacket>(new BoundedChannelOptions(16)
					{
						SingleReader = true,
						SingleWriter = true
					});
					using SessionFileDestination fileDestination = new SessionFileDestination(_dispatcher);
					Task sendFrames = Task.Run(() => SendDesktopFramesAsync(tls, screen, lease, streamWriter, peerSupportsGpuVideo, videoState, privacyShield, sessionStop.Token));
					Task sendAudio = peerSupportsAudio
						? Task.Run(() => SendAudioFramesAsync(tls, lease, streamWriter, audioState, sessionStop.Token))
						: Task.CompletedTask;
					Task sendCursor = Task.Run(() => MonitorCursorShapeAsync(tls, lease, streamWriter, sessionStop.Token));
					Task sendClipboard = MonitorClipboardAsync(tls, lease, streamWriter, clipboardOffers, peerSupportsReverseFiles, sessionStop.Token);
					Task receiveFiles = ReceiveFilesAsync(tls, lease, streamWriter, incomingTransfers, fileDestination, filePackets.Reader, sessionStop.Token);
					Task serveReverseFiles = ServeReverseFilesAsync(tls, lease, streamWriter, clipboardOffers, reverseFilePackets.Reader, sessionStop.Token);
					Task receiveControls = ReceiveRemoteControlsAsync(tls, injector, lease, streamWriter, fileDestination, filePackets.Writer, reverseFilePackets.Writer, audioState, videoState, privacyShield, sessionStop.Token);
					Task[] sessionTasks = new Task[]
					{
						sendFrames,
						sendClipboard,
						receiveControls,
						receiveFiles,
						serveReverseFiles
					};
					await Task.WhenAny(sessionTasks);
					sessionStop.Cancel();
					try
					{
						await Task.WhenAll(sendFrames, sendAudio, sendCursor, sendClipboard, receiveControls, receiveFiles, serveReverseFiles);
					}
					catch (OperationCanceledException) when (sessionStop.IsCancellationRequested)
					{
					}
					finally
					{
						while (filePackets.Reader.TryRead(out RemoteWirePacket item))
						{
							CryptographicOperations.ZeroMemory(item.Payload);
						}
						while (reverseFilePackets.Reader.TryRead(out RemoteWirePacket reverseItem))
						{
							CryptographicOperations.ZeroMemory(reverseItem.Payload);
						}
					}
				}
				catch (OperationCanceledException) when (sessionStop.IsCancellationRequested)
				{
				}
			}
			finally
			{
				foreach (FileTransferReceiver value in incomingTransfers.Values)
				{
					try
					{
						await value.DisposeAsync();
					}
					catch
					{
					}
				}
				injector?.Dispose();
				if (enteredGate)
				{
					_targetInputGate.Release();
				}
				_remoteSessions.Leases.Release(_identity.DeviceId, lease.SessionId, (!lease.IsEnded) ? ControlLeaseEndReason.ControllerDisconnected : ControlLeaseEndReason.TakenOver);
				try
				{
					if (sessionStarted)
					{
						using CancellationTokenSource endTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(350L));
						await RemoteWireProtocol.WriteSessionEndAsync(tls, endTimeout.Token);
					}
				}
				catch
				{
				}
			}
		}
		finally
		{
			if (sessionStop != null)
			{
				((IDisposable)sessionStop).Dispose();
			}
		}
	}

	[DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
	private static extern uint TimeBeginPeriod(uint uPeriod);

	[DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
	private static extern uint TimeEndPeriod(uint uPeriod);

	private async Task SendDesktopFramesAsync(SslStream tls, RemoteScreenInfo screen, ControlLease lease, PrioritizedStreamWriter streamWriter, bool allowPatchFrame, VideoStreamState videoState, PrivacyShieldService privacyShield, CancellationToken cancellationToken)
	{
		bool timerBoosted = false;
		try
		{
			timerBoosted = TimeBeginPeriod(1u) == 0u;
		}
		catch
		{
		}

		long sequence = 0L;
		RemoteScreenInfo activeScreen = screen;
		DesktopCaptureSession capture = DesktopCaptureService.CreateSession(activeScreen);
		videoState.IsDxgiActive = capture.IsUsingDxgiGpu;
		Channel<DesktopCaptureSession.CaptureOutput> sendChannel = Channel.CreateBounded<DesktopCaptureSession.CaptureOutput>(new BoundedChannelOptions(2)
		{
			SingleReader = true,
			SingleWriter = true,
			FullMode = BoundedChannelFullMode.Wait
		});

		Task writerTask = Task.Run(async () =>
		{
			try
			{
				await foreach (DesktopCaptureSession.CaptureOutput item in sendChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
				{
					DesktopCaptureSession? currentCap = Volatile.Read(in capture);
					if (item.FullFrame != null)
					{
						RemoteVideoFrame frame = item.FullFrame;
						await streamWriter.RunAsync(2, async (CancellationToken token) =>
						{
							long writeStarted = Stopwatch.GetTimestamp();
							await RemoteWireProtocol.WriteFrameAsync(tls, frame, token).ConfigureAwait(false);
							videoState.ReadSnapshot(out _, out _, out int fpsSnap, out _, out _);
							currentCap?.ReportWriteDuration(Stopwatch.GetElapsedTime(writeStarted), 1000.0 / Math.Clamp(fpsSnap, 15, 144));
						}, cancellationToken).ConfigureAwait(false);
					}
					else if (item.PatchFrame != null)
					{
						RemoteVideoPatchFrame patch = item.PatchFrame;
						await streamWriter.RunAsync(2, async (CancellationToken token) =>
						{
							long writeStarted = Stopwatch.GetTimestamp();
							await RemoteWireProtocol.WriteVideoPatchAsync(tls, patch, token).ConfigureAwait(false);
							videoState.ReadSnapshot(out _, out _, out int fpsSnap, out _, out _);
							currentCap?.ReportWriteDuration(Stopwatch.GetElapsedTime(writeStarted), 1000.0 / Math.Clamp(fpsSnap, 15, 144));
						}, cancellationToken).ConfigureAwait(false);
					}
				}
			}
			finally
			{
				while (sendChannel.Reader.TryRead(out _))
				{
				}
			}
		}, cancellationToken);

		string lastWarning = null;
		long blackSince = 0L;
		int appliedProfileVersion = 0;
		int appliedScreenVersion = 0;
		try
		{
			while (!cancellationToken.IsCancellationRequested && _remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
			{
				long frameStart = Stopwatch.GetTimestamp();
				videoState.ReadScreenTarget(out string? desiredDeviceName, out int currentScreenVersion);
				bool rebuildProfile = false;
				if (currentScreenVersion != appliedScreenVersion)
				{
					appliedScreenVersion = currentScreenVersion;
					RemoteScreenInfo nextScreen = DesktopCaptureService.ResolveScreenInfo(desiredDeviceName);
					DesktopCaptureSession oldCapture = capture;
					DesktopCaptureSession nextCapture = DesktopCaptureService.CreateSession(nextScreen);
					videoState.ReadSnapshot(out int initW, out int initH, out _, out int initQ, out int initVer);
					appliedProfileVersion = initVer;
					nextCapture.UpdateUserProfile(initW, initH, initQ);
					Volatile.Write(ref capture, nextCapture);
					activeScreen = nextScreen;
					oldCapture.Dispose();
					videoState.IsDxgiActive = nextCapture.IsUsingDxgiGpu;
					if (!nextCapture.IsUsingDxgiGpu && privacyShield.IsActive)
					{
						privacyShield.Disable();
						await SendSessionStatusAsync(tls, lease, "privacy-status", "off:切至全部拼屏模式未走 DXGI，已自动退出隐私黑屏", streamWriter, cancellationToken).ConfigureAwait(false);
					}
					await SendSessionStatusAsync(tls, lease, "screen-changed", JsonSerializer.Serialize(nextScreen), streamWriter, cancellationToken).ConfigureAwait(false);
					rebuildProfile = true;
				}

				videoState.ReadSnapshot(out int maxW, out int maxH, out int targetFps, out int prefQuality, out int currentVersion);
				if (currentVersion != appliedProfileVersion)
				{
					appliedProfileVersion = currentVersion;
					rebuildProfile = capture.UpdateUserProfile(maxW, maxH, prefQuality) || rebuildProfile;
				}

				string warning = null;
				DesktopCaptureSession.CaptureOutput output;
				double requestedIntervalMs = 1000.0 / Math.Clamp(targetFps, 15, 144);
				int acquireTimeoutMs = Math.Clamp((int)Math.Floor(requestedIntervalMs), 6, 16);
				try
				{
					long num = sequence + 1;
					sequence = num;
					output = capture.CaptureAdaptive(num, DateTime.UtcNow.Ticks, allowPatchFrame, rebuildProfile, acquireTimeoutMs);
					videoState.IsDxgiActive = capture.IsUsingDxgiGpu;
				}
				catch (Exception ex) when (ex is Win32Exception || ex is ExternalException || ex is InvalidOperationException)
				{
					if (lastWarning == null)
					{
						PairingDiagnosticLog.Write("desktop-capture", null, ex);
					}
					warning = "暂时无法读取远程桌面。请确认远程电脑已登录，且显示器可用。";
					if (warning != lastWarning)
					{
						await SendSessionStatusAsync(tls, lease, "capture-status", warning, streamWriter, cancellationToken).ConfigureAwait(false);
					}
					lastWarning = warning;
					blackSince = 0L;
					await Task.Delay(700, cancellationToken).ConfigureAwait(false);
					continue;
				}
				if (capture.IsBlack)
				{
					if (blackSince == 0L)
					{
						blackSince = frameStart;
					}
					if (Stopwatch.GetElapsedTime(blackSince) >= TimeSpan.FromSeconds(2L))
					{
						warning = "远程画面持续全黑。请确认目标电脑已登录、显示器已开启，且未停留在 Windows 安全桌面。";
					}
				}
				else
				{
					blackSince = 0L;
				}
				if (warning != lastWarning)
				{
					await SendSessionStatusAsync(tls, lease, "capture-status", warning, streamWriter, cancellationToken).ConfigureAwait(false);
					lastWarning = warning;
				}
				if (output.FullFrame == null && output.PatchFrame == null)
				{
					// DXGI 已在 AcquireNextFrame(acquireTimeoutMs) 中完成内核等待且无新变化，直接进入下一轮监听避免双倍睡眠错拍
					if (!capture.IsUsingDxgiGpu)
					{
						await Task.Delay(Math.Max(2, (int)Math.Round(requestedIntervalMs)), cancellationToken).ConfigureAwait(false);
					}
					continue;
				}
				await sendChannel.Writer.WriteAsync(output, cancellationToken).ConfigureAwait(false);

				// 严格按选定的目标帧率（30 / 60 / 90 / 120 FPS）节拍对齐，不再被 12ms 轻微波动砍半帧率
				double targetIntervalMs = (!capture.HasHardwareGpu && targetFps > 60)
					? Math.Max(requestedIntervalMs, 16.666666666666668)
					: requestedIntervalMs;
				if (capture.LastWriteMilliseconds > Math.Max(36.0, targetIntervalMs * 2.5))
				{
					targetIntervalMs = Math.Max(targetIntervalMs, 16.666666666666668);
				}
				TimeSpan frameInterval = TimeSpan.FromMilliseconds(targetIntervalMs);
				TimeSpan remaining = frameInterval - Stopwatch.GetElapsedTime(frameStart);
				if (remaining > TimeSpan.Zero)
				{
					int sleepMs = (int)Math.Floor(remaining.TotalMilliseconds) - 1;
					if (sleepMs >= 1)
					{
						await Task.Delay(sleepMs, cancellationToken).ConfigureAwait(false);
					}
					// 用微短 SpinWait 对齐余下 <1.5ms，防止系统切片超睡导致跌出 120 FPS 节拍
					while (!cancellationToken.IsCancellationRequested && Stopwatch.GetElapsedTime(frameStart) < frameInterval)
					{
						Thread.SpinWait(64);
					}
				}
			}
		}
		finally
		{
			sendChannel.Writer.TryComplete();
			try
			{
				await writerTask.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
			}
			try
			{
				Volatile.Read(in capture)?.Dispose();
			}
			catch
			{
			}
			if (timerBoosted)
			{
				try
				{
					TimeEndPeriod(1u);
				}
				catch
				{
				}
			}
		}
	}

	/// <summary>
	/// 低开销探测被控端系统鼠标指针形态并在变化时同步到控制端。
	/// </summary>
	private async Task MonitorCursorShapeAsync(SslStream tls, ControlLease lease, PrioritizedStreamWriter streamWriter, CancellationToken cancellationToken)
	{
		string lastShape = "arrow";
		try
		{
			while (!cancellationToken.IsCancellationRequested && _remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
			{
				await Task.Delay(65, cancellationToken).ConfigureAwait(false);
				string shape = RemoteCursorMonitor.SampleCurrentShapeName();
				if (!string.Equals(shape, lastShape, StringComparison.Ordinal))
				{
					lastShape = shape;
					await streamWriter.RunAsync(1, (CancellationToken token) => RemoteWireProtocol.WriteControlAsync(tls, new RemoteControlCommand(lease.SessionId, "cursor-shape", 0, 0, 0, 0, null, Pressed: false, 0L, shape), token), cancellationToken).ConfigureAwait(false);
				}
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch
		{
		}
	}

	/// <summary>
	/// 采集本机系统声音并通过最高优先级通道低延迟推流至控制端。
	/// </summary>
	private async Task SendAudioFramesAsync(SslStream tls, ControlLease lease, PrioritizedStreamWriter streamWriter, AudioSendState audioState, CancellationToken cancellationToken)
	{
		Channel<RemoteAudioFrame> channel = Channel.CreateBounded<RemoteAudioFrame>(new BoundedChannelOptions(8)
		{
			SingleReader = true,
			SingleWriter = true,
			FullMode = BoundedChannelFullMode.DropOldest
		});
		try
		{
			using WasapiLoopbackCapture capture = new WasapiLoopbackCapture(
				(RemoteAudioFrame frame) =>
				{
					if (!audioState.MutedByController)
					{
						channel.Writer.TryWrite(frame);
					}
				},
				(string? audioStatus) =>
				{
					_ = Task.Run(async () =>
					{
						try
						{
							if (!cancellationToken.IsCancellationRequested && _remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
							{
								await SendSessionStatusAsync(tls, lease, "audio-status", audioStatus, streamWriter, cancellationToken).ConfigureAwait(false);
							}
						}
						catch
						{
						}
					}, cancellationToken);
				});
			await foreach (RemoteAudioFrame frame in channel.Reader.ReadAllAsync(cancellationToken))
			{
				if (!_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
				{
					break;
				}
				if (audioState.MutedByController)
				{
					continue;
				}
				await streamWriter.RunAsync(0, (CancellationToken token) => RemoteWireProtocol.WriteAudioFrameAsync(tls, frame, token), cancellationToken);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch (Exception ex)
		{
			PairingDiagnosticLog.Write("audio-capture", null, ex);
		}
	}

	private async Task MonitorClipboardAsync(SslStream tls, ControlLease lease, PrioritizedStreamWriter streamWriter, ReverseClipboardOfferState clipboardOffers, bool peerSupportsReverseFiles, CancellationToken cancellationToken)
	{
		(string? Text, ClipboardFileCollector.CollectionResult? Files, uint Seq) initial = await ReadWindowsClipboardSnapshotAsync(peerSupportsReverseFiles, cancellationToken);
		string previousText = initial.Text;
		string? previousFileSignature = null;
		uint lastSeq = initial.Seq;
		long sequence = 0L;
		while (!cancellationToken.IsCancellationRequested && _remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
		{
			await Task.Delay(TimeSpan.FromMilliseconds(300L), cancellationToken);
			uint currentSeq = ClipboardFileCollector.GetClipboardSequenceNumber();
			if (currentSeq == lastSeq && currentSeq != 0)
			{
				continue;
			}
			(string? text, ClipboardFileCollector.CollectionResult? files, uint seq) = await ReadWindowsClipboardSnapshotAsync(peerSupportsReverseFiles, cancellationToken);
			lastSeq = seq;
			if (peerSupportsReverseFiles && files != null)
			{
				if (!string.Equals(files.Signature, previousFileSignature, StringComparison.Ordinal))
				{
					previousFileSignature = files.Signature;
					Guid batchId = clipboardOffers.UpdateOffer(files.Items);
					RemoteReverseFileMessage offer = new RemoteReverseFileMessage("clipboard-files-offer", batchId, Guid.Empty, TotalBytes: files.TotalBytes, Items: files.Entries);
					await streamWriter.RunAsync(1, async (CancellationToken token) =>
					{
						if (_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
						{
							await RemoteWireProtocol.WriteReverseFileControlAsync(tls, offer, token);
						}
					}, cancellationToken);
				}
				continue;
			}
			previousFileSignature = null;
			if (text == null || string.Equals(text, previousText, StringComparison.Ordinal))
			{
				continue;
			}
			previousText = text;
			if (Encoding.UTF8.GetByteCount(text) > 1048576 || (_remoteSessions.TryReadClipboard(lease, out ClipboardSnapshot snapshot) && (object)snapshot != null && snapshot.SourceDeviceId.Equals(lease.ControllerDeviceId, StringComparison.OrdinalIgnoreCase) && string.Equals(snapshot.Text, text, StringComparison.Ordinal)))
			{
				continue;
			}
			long nextSequence = ++sequence;
			if (!_remoteSessions.PublishClipboard(lease, _identity.DeviceId, nextSequence, text))
			{
				continue;
			}
			await streamWriter.RunAsync(1, async (CancellationToken token) =>
			{
				if (_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
				{
					await RemoteWireProtocol.WriteControlAsync(tls, new RemoteControlCommand(lease.SessionId, "clipboard-publish", 0, 0, 0, 0, null, Pressed: false, nextSequence, text), token);
				}
			}, cancellationToken);
		}
	}

	private async Task ReceiveRemoteControlsAsync(SslStream tls, RemoteInputInjector injector, ControlLease lease, PrioritizedStreamWriter streamWriter, SessionFileDestination fileDestination, ChannelWriter<RemoteWirePacket> filePackets, ChannelWriter<RemoteWirePacket> reverseFilePackets, AudioSendState audioState, VideoStreamState videoState, PrivacyShieldService privacyShield, CancellationToken cancellationToken)
	{
		bool inputBlocked = false;
		while (!cancellationToken.IsCancellationRequested)
		{
			RemoteWirePacket remoteWirePacket = await RemoteWireProtocol.ReadPacketAsync(tls, cancellationToken);
			byte kind = remoteWirePacket.Kind;
			if ((uint)(kind - 4) <= 2u)
			{
				if (!filePackets.TryWrite(remoteWirePacket))
				{
					CryptographicOperations.ZeroMemory(remoteWirePacket.Payload);
					throw new InvalidDataException("待处理的文件数据包数量超出上限。");
				}
				continue;
			}
			if (kind == RemoteWireProtocol.ReverseFileControlPacket)
			{
				if (!reverseFilePackets.TryWrite(remoteWirePacket))
				{
					CryptographicOperations.ZeroMemory(remoteWirePacket.Payload);
					throw new InvalidDataException("待处理的反向文件控制消息数量超出上限。");
				}
				continue;
			}
			if (remoteWirePacket.Kind != 1)
			{
				CryptographicOperations.ZeroMemory(remoteWirePacket.Payload);
				throw new InvalidDataException("控制端发送了不支持的远程数据包。");
			}
			RemoteControlCommand remoteControlCommand = RemoteWireProtocol.DecodeControl(remoteWirePacket);
			if (remoteControlCommand.SessionId != lease.SessionId || !_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
			{
				continue;
			}
			if (remoteControlCommand.Type == "heartbeat")
			{
				if (!_remoteSessions.Leases.Renew(_identity.DeviceId, lease.SessionId))
				{
					break;
				}
				long echoSeq = remoteControlCommand.Sequence;
				if (echoSeq != 0L)
				{
					await streamWriter.RunAsync(1, (CancellationToken token) => RemoteWireProtocol.WriteControlAsync(tls, new RemoteControlCommand(lease.SessionId, "heartbeat-ack", 0, 0, 0, 0, null, Pressed: false, echoSeq), token), cancellationToken);
				}
				continue;
			}
			if (remoteControlCommand.Type == "stop")
			{
				_remoteSessions.Leases.Release(_identity.DeviceId, lease.SessionId);
				break;
			}
			if (remoteControlCommand.Type == "clipboard-publish")
			{
				if (remoteControlCommand.Text != null && remoteControlCommand.Sequence >= 1 && Encoding.UTF8.GetByteCount(remoteControlCommand.Text) <= 1048576 && _remoteSessions.PublishClipboard(lease, lease.ControllerDeviceId, remoteControlCommand.Sequence, remoteControlCommand.Text))
				{
					await WriteWindowsClipboardTextAsync(remoteControlCommand.Text, cancellationToken);
				}
				continue;
			}
			if (remoteControlCommand.Type == "file-destination-cancel")
			{
				if (Guid.TryParse(remoteControlCommand.Text, out var result))
				{
					fileDestination.Cancel(result);
				}
				continue;
			}
			if (remoteControlCommand.Type == "audio-mute")
			{
				audioState.MutedByController = remoteControlCommand.Pressed;
				continue;
			}
			if (remoteControlCommand.Type == "video-profile")
			{
				videoState.ApplyProfile(remoteControlCommand.X, remoteControlCommand.Y, remoteControlCommand.Code, remoteControlCommand.Delta);
				continue;
			}
			if (remoteControlCommand.Type == "switch-screen")
			{
				videoState.RequestScreenSwitch(remoteControlCommand.Text);
				continue;
			}
			if (remoteControlCommand.Type == "privacy-shield")
			{
				(bool ok, string msg) = await privacyShield.SetEnabledAsync(remoteControlCommand.Pressed, videoState.IsDxgiActive);
				string stateText = (privacyShield.IsActive ? "on:" : "off:") + msg;
				await SendSessionStatusAsync(tls, lease, "privacy-status", stateText, streamWriter, cancellationToken);
				if (!ok)
				{
					await SendSessionStatusAsync(tls, lease, "capture-status", msg, streamWriter, cancellationToken);
				}
				continue;
			}
			try
			{
				injector.Apply(remoteControlCommand);
			}
			catch (Win32Exception exception)
			{
				if (!inputBlocked)
				{
					inputBlocked = true;
					PairingDiagnosticLog.Write("remote-input", null, exception);
					await SendSessionStatusAsync(tls, lease, "input-status", "目标 Windows 暂停接收键鼠。请确认已解锁，并离开管理员窗口或系统授权弹窗。", streamWriter, cancellationToken);
				}
				continue;
			}
			if (inputBlocked)
			{
				inputBlocked = false;
				await SendSessionStatusAsync(tls, lease, "input-status", null, streamWriter, cancellationToken);
			}
		}
	}

	private static Task SendSessionStatusAsync(SslStream tls, ControlLease lease, string type, string? message, PrioritizedStreamWriter streamWriter, CancellationToken cancellationToken)
	{
		return streamWriter.RunAsync(1, (CancellationToken token) => RemoteWireProtocol.WriteControlAsync(tls, new RemoteControlCommand(lease.SessionId, type, 0, 0, 0, 0, null, Pressed: false, 0L, message), token), cancellationToken);
	}

	private async Task ReceiveFilesAsync(SslStream tls, ControlLease lease, PrioritizedStreamWriter streamWriter, Dictionary<Guid, FileTransferReceiver> incomingTransfers, SessionFileDestination fileDestination, ChannelReader<RemoteWirePacket> filePackets, CancellationToken cancellationToken)
	{
		await foreach (RemoteWirePacket item in filePackets.ReadAllAsync(cancellationToken))
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (item.Kind == 4)
			{
				await HandleFileStartAsync(tls, item, lease, streamWriter, incomingTransfers, fileDestination, cancellationToken);
			}
			else if (item.Kind == 5)
			{
				await HandleFileChunkAsync(tls, item, lease, streamWriter, incomingTransfers, cancellationToken);
			}
			else
			{
				await HandleFileControlAsync(tls, item, lease, streamWriter, incomingTransfers, fileDestination, cancellationToken);
			}
		}
	}

	private async Task HandleFileStartAsync(SslStream tls, RemoteWirePacket packet, ControlLease lease, PrioritizedStreamWriter streamWriter, Dictionary<Guid, FileTransferReceiver> incomingTransfers, SessionFileDestination fileDestination, CancellationToken cancellationToken)
	{
		FileTransferManifest manifest = null;
		try
		{
			manifest = RemoteWireProtocol.DecodeFileStart(packet);
			if (!manifest.SourceDeviceId.Equals(lease.ControllerDeviceId, StringComparison.OrdinalIgnoreCase) || !manifest.TargetDeviceId.Equals(_identity.DeviceId, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidDataException("文件清单来源或目标设备不匹配。");
			}
			string receiveRoot = fileDestination.Resolve(manifest.DestinationToken);
			manifest = manifest with
			{
				DestinationToken = null
			};
			string text = await FileTransferReceiver.FindCompletedDestinationAsync(receiveRoot, manifest, cancellationToken);
			if (text != null)
			{
				await WriteFileControlWithGateAsync(tls, new RemoteFileTransferMessage("completed", manifest.TransferId, -1L, 0, manifest.Length, null, null, text), streamWriter, cancellationToken);
				return;
			}
			if (!incomingTransfers.TryGetValue(manifest.TransferId, out FileTransferReceiver value))
			{
				if (incomingTransfers.Count >= 8)
				{
					throw new InvalidOperationException("当前会话的未完成传输数已达上限，请先完成或续传旧任务。");
				}
				value = await FileTransferReceiver.OpenAsync(receiveRoot, manifest, cancellationToken);
				incomingTransfers.Add(manifest.TransferId, value);
			}
			else if (!value.ReceiveRoot.Equals(receiveRoot, StringComparison.OrdinalIgnoreCase) || value.Manifest.Length != manifest.Length || !value.Manifest.Sha256Hex.Equals(manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase) || !value.Manifest.RelativePath.Equals(manifest.RelativePath, StringComparison.Ordinal))
			{
				throw new InvalidDataException("重复的文件清单与当前传输不匹配。");
			}
			FileTransferResumeState resumeState = value.GetResumeState();
			await WriteFileControlWithGateAsync(tls, new RemoteFileTransferMessage("resume", manifest.TransferId, -1L, resumeState.TotalChunks, value.ReceivedBytes, Convert.ToBase64String(resumeState.ReceivedBitmap)), streamWriter, cancellationToken);
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			Guid transferId = manifest?.TransferId ?? Guid.Empty;
			await WriteFileControlWithGateAsync(tls, new RemoteFileTransferMessage("error", transferId, -1L, 0, 0L, null, ex.Message), streamWriter, cancellationToken);
		}
	}

	private async Task HandleFileChunkAsync(SslStream tls, RemoteWirePacket packet, ControlLease lease, PrioritizedStreamWriter streamWriter, Dictionary<Guid, FileTransferReceiver> incomingTransfers, CancellationToken cancellationToken)
	{
		Guid transferId = Guid.Empty;
		FileTransferChunk chunk = null;
		try
		{
			(transferId, chunk) = RemoteWireProtocol.DecodeFileChunk(packet);
			if (!_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
			{
				return;
			}
			if (!incomingTransfers.TryGetValue(transferId, out FileTransferReceiver receiver))
			{
				throw new InvalidOperationException("文件传输已过期，请重新发起。");
			}
			await receiver.ReceiveChunkAsync(chunk, cancellationToken);
			await WriteFileControlWithGateAsync(tls, new RemoteFileTransferMessage("chunk-ack", transferId, chunk.Index, 0, receiver.ReceivedBytes), streamWriter, cancellationToken);
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			await WriteFileControlWithGateAsync(tls, new RemoteFileTransferMessage("error", transferId, chunk?.Index ?? (-1), 0, 0L, null, ex.Message), streamWriter, cancellationToken);
		}
		finally
		{
			if ((object)chunk != null)
			{
				CryptographicOperations.ZeroMemory(chunk.Payload);
				CryptographicOperations.ZeroMemory(chunk.Sha256);
			}
		}
	}

	private async Task HandleFileControlAsync(SslStream tls, RemoteWirePacket packet, ControlLease lease, PrioritizedStreamWriter streamWriter, Dictionary<Guid, FileTransferReceiver> incomingTransfers, SessionFileDestination fileDestination, CancellationToken cancellationToken)
	{
		RemoteFileTransferMessage request = null;
		try
		{
			request = RemoteWireProtocol.DecodeFileControl(packet);
			if (request.TransferId == Guid.Empty)
			{
				throw new InvalidDataException("文件传输请求缺少 ID。");
			}
			if (!_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
			{
				return;
			}
			string type = request.Type;
			if ((type == "choose-destination" || type == "paste-destination") ? true : false)
			{
				string destinationPath = await fileDestination.SelectAsync(request.TransferId, request.Type == "paste-destination", cancellationToken);
				await WriteFileControlWithGateAsync(tls, new RemoteFileTransferMessage("destination-selected", request.TransferId, -1L, 0, 0L, null, null, destinationPath), streamWriter, cancellationToken);
				return;
			}
			if (request.Type == "cancel-file")
			{
				if (incomingTransfers.Remove(request.TransferId, out FileTransferReceiver value))
				{
					await value.DisposeAsync();
				}
				return;
			}
			if (request.Type != "complete")
			{
				throw new InvalidDataException("文件传输操作不受支持。");
			}
			if (!incomingTransfers.TryGetValue(request.TransferId, out FileTransferReceiver receiver))
			{
				throw new InvalidOperationException("文件传输已过期，请重新发起。");
			}
			if (!_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
			{
				return;
			}
			string destination = await receiver.CompleteAsync(cancellationToken);
			await receiver.DisposeAsync();
			incomingTransfers.Remove(request.TransferId);
			try
			{
				ActivityHistoryStore.RecordTransfer("接收", _pairedPeers.Find(lease.ControllerDeviceId)?.DisplayName ?? "远程控制端", Path.GetFileName(destination), receiver.TotalBytes, destination, "已接收保存", isSuccess: true);
				FileReceived?.Invoke(destination);
			}
			catch
			{
			}
			await WriteFileControlWithGateAsync(tls, new RemoteFileTransferMessage("completed", request.TransferId, -1L, 0, receiver.TotalBytes, null, null, destination), streamWriter, cancellationToken);
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			await WriteFileControlWithGateAsync(tls, new RemoteFileTransferMessage("error", request?.TransferId ?? Guid.Empty, -1L, 0, 0L, null, ex.Message), streamWriter, cancellationToken);
		}
	}

	private static Task WriteFileControlWithGateAsync(SslStream tls, RemoteFileTransferMessage message, PrioritizedStreamWriter streamWriter, CancellationToken cancellationToken)
	{
		return streamWriter.RunAsync(1, (CancellationToken token) => RemoteWireProtocol.WriteFileControlAsync(tls, message, token), cancellationToken);
	}

	/// <summary>
	/// 响应控制端对被控端已复制文件的按需拉取请求（流式发送 128 KiB 分块以防止阻塞实时音频）。
	/// </summary>
	private async Task ServeReverseFilesAsync(SslStream tls, ControlLease lease, PrioritizedStreamWriter streamWriter, ReverseClipboardOfferState clipboardOffers, ChannelReader<RemoteWirePacket> reverseFilePackets, CancellationToken cancellationToken)
	{
		Dictionary<Guid, FileTransferSource> preparedSources = new Dictionary<Guid, FileTransferSource>();
		CancellationTokenSource? activePushStop = null;
		Task? activePushTask = null;
		try
		{
			await foreach (RemoteWirePacket packet in reverseFilePackets.ReadAllAsync(cancellationToken))
			{
				RemoteReverseFileMessage? request = null;
				try
				{
					request = RemoteWireProtocol.DecodeReverseFileControl(packet);
					if (!_remoteSessions.Leases.IsCurrent(_identity.DeviceId, lease.SessionId))
					{
						break;
					}
					if (request.Type == "pull-file-start")
					{
						if (!clipboardOffers.TryGetItem(request.BatchId, request.ItemIndex, out ClipboardFileCollector.CollectedItem? item) || item == null)
						{
							throw new InvalidOperationException("远程剪贴板中的文件清单已过期，请在目标电脑重新复制。");
						}
						if (preparedSources.Count >= 4)
						{
							foreach (FileTransferSource stale in preparedSources.Values)
							{
								await stale.DisposeAsync();
							}
							preparedSources.Clear();
						}
						FileTransferSource source = await FileTransferSource.CreateAsync(item.FullPath, item.RelativePath, _identity.DeviceId, lease.ControllerDeviceId, cancellationToken, FileTransferManifest.ReverseChunkSize);
						preparedSources[source.Manifest.TransferId] = source;
						RemoteReverseFileMessage reply = new RemoteReverseFileMessage("pull-file-manifest", request.BatchId, source.Manifest.TransferId, request.ItemIndex, Manifest: source.Manifest);
						await WriteReverseFileControlWithGateAsync(tls, reply, streamWriter, cancellationToken);
					}
					else if (request.Type == "pull-file-resume")
					{
						if (activePushStop != null)
						{
							activePushStop.Cancel();
							if (activePushTask != null)
							{
								try
								{
									await activePushTask;
								}
								catch
								{
								}
							}
							activePushStop.Dispose();
							activePushStop = null;
							activePushTask = null;
						}
						if (!preparedSources.Remove(request.TransferId, out FileTransferSource? source))
						{
							throw new InvalidOperationException("文件拉取会话不存在或已结束。");
						}
						FileTransferResumeState resumeState;
						if (string.IsNullOrEmpty(request.ResumeBitmapBase64))
						{
							int chunkCount = checked((int)source.Manifest.ChunkCount);
							resumeState = new FileTransferResumeState(chunkCount, new byte[(chunkCount + 7) / 8]);
						}
						else
						{
							byte[] bitmap = Convert.FromBase64String(request.ResumeBitmapBase64);
							resumeState = new FileTransferResumeState(request.TotalChunks, bitmap);
							CryptographicOperations.ZeroMemory(bitmap);
						}
						activePushStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
						CancellationToken pushToken = activePushStop.Token;
						Guid batchId = request.BatchId;
						int itemIndex = request.ItemIndex;
						activePushTask = Task.Run(async () =>
						{
							await using (source)
							{
								try
								{
									foreach (int chunkIndex in resumeState.MissingChunks())
									{
										pushToken.ThrowIfCancellationRequested();
										FileTransferChunk chunk = await source.ReadChunkAsync(chunkIndex, pushToken);
										try
										{
											await streamWriter.RunAsync(3, (CancellationToken token) => RemoteWireProtocol.WriteReverseFileChunkAsync(tls, source.Manifest.TransferId, chunk, token), pushToken);
										}
										finally
										{
											CryptographicOperations.ZeroMemory(chunk.Payload);
											CryptographicOperations.ZeroMemory(chunk.Sha256);
										}
									}
									await WriteReverseFileControlWithGateAsync(tls, new RemoteReverseFileMessage("pull-file-eof", batchId, source.Manifest.TransferId, itemIndex, TotalBytes: source.Manifest.Length), streamWriter, pushToken);
								}
								catch (OperationCanceledException) when (pushToken.IsCancellationRequested)
								{
								}
								catch (Exception ex)
								{
									if (!cancellationToken.IsCancellationRequested)
									{
										try
										{
											await WriteReverseFileControlWithGateAsync(tls, new RemoteReverseFileMessage("pull-file-error", batchId, source.Manifest.TransferId, itemIndex, Message: ex.Message), streamWriter, cancellationToken);
										}
										catch
										{
										}
									}
								}
							}
						}, CancellationToken.None);
					}
					else if (request.Type == "pull-file-cancel")
					{
						if (activePushStop != null)
						{
							activePushStop.Cancel();
							if (activePushTask != null)
							{
								try
								{
									await activePushTask;
								}
								catch
								{
								}
							}
							activePushStop.Dispose();
							activePushStop = null;
							activePushTask = null;
						}
						if (request.TransferId != Guid.Empty && preparedSources.Remove(request.TransferId, out FileTransferSource? cancelledSource))
						{
							await cancelledSource.DisposeAsync();
						}
					}
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					await WriteReverseFileControlWithGateAsync(tls, new RemoteReverseFileMessage("pull-file-error", request?.BatchId ?? Guid.Empty, request?.TransferId ?? Guid.Empty, request?.ItemIndex ?? (-1), Message: ex.Message), streamWriter, cancellationToken);
				}
			}
		}
		finally
		{
			if (activePushStop != null)
			{
				activePushStop.Cancel();
				if (activePushTask != null)
				{
					try
					{
						await activePushTask;
					}
					catch
					{
					}
				}
				activePushStop.Dispose();
			}
			foreach (FileTransferSource remaining in preparedSources.Values)
			{
				try
				{
					await remaining.DisposeAsync();
				}
				catch
				{
				}
			}
		}
	}

	private static Task WriteReverseFileControlWithGateAsync(SslStream tls, RemoteReverseFileMessage message, PrioritizedStreamWriter streamWriter, CancellationToken cancellationToken)
	{
		return streamWriter.RunAsync(1, (CancellationToken token) => RemoteWireProtocol.WriteReverseFileControlAsync(tls, message, token), cancellationToken);
	}

	private static async Task<(string? Text, ClipboardFileCollector.CollectionResult? Files, uint Seq)> ReadWindowsClipboardSnapshotAsync(bool includeFiles, CancellationToken cancellationToken)
	{
		uint seq = ClipboardFileCollector.GetClipboardSequenceNumber();
		Application current = Application.Current;
		Dispatcher val = ((current != null) ? ((DispatcherObject)current).Dispatcher : null);
		if (val == null || val.HasShutdownStarted)
		{
			return (null, null, seq);
		}
		try
		{
			return await val.InvokeAsync(() =>
			{
				try
				{
					uint currentSeq = ClipboardFileCollector.GetClipboardSequenceNumber();
					if (includeFiles)
					{
						ClipboardFileCollector.CollectionResult? files = ClipboardFileCollector.TryCollectFromClipboardOnStaThread();
						if (files != null)
						{
							return ((string?)null, files, currentSeq);
						}
					}
					if (!Clipboard.ContainsText(TextDataFormat.UnicodeText))
					{
						return ((string?)null, (ClipboardFileCollector.CollectionResult?)null, currentSeq);
					}
					string text = Clipboard.GetText(TextDataFormat.UnicodeText);
					return (Encoding.UTF8.GetByteCount(text) <= 1048576 ? text : null, (ClipboardFileCollector.CollectionResult?)null, currentSeq);
				}
				catch
				{
					return ((string?)null, (ClipboardFileCollector.CollectionResult?)null, ClipboardFileCollector.GetClipboardSequenceNumber());
				}
			}, (DispatcherPriority)4, cancellationToken).Task;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch
		{
			return (null, null, seq);
		}
	}

	private static async Task<string?> ReadWindowsClipboardTextAsync(CancellationToken cancellationToken)
	{
		Application current = Application.Current;
		Dispatcher val = ((current != null) ? ((DispatcherObject)current).Dispatcher : null);
		if (val == null || val.HasShutdownStarted)
		{
			return null;
		}
		try
		{
			return await val.InvokeAsync<string>((Func<string>)(() =>
			{
				try
				{
					if (!Clipboard.ContainsText(TextDataFormat.UnicodeText))
					{
						return (string)null;
					}
					string text = Clipboard.GetText(TextDataFormat.UnicodeText);
					return (Encoding.UTF8.GetByteCount(text) <= 1048576) ? text : null;
				}
				catch
				{
					return (string)null;
				}
			}), (DispatcherPriority)4, cancellationToken).Task;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch
		{
			return null;
		}
	}

	private static async Task WriteWindowsClipboardTextAsync(string text, CancellationToken cancellationToken)
	{
		Application current = Application.Current;
		Dispatcher val = ((current != null) ? ((DispatcherObject)current).Dispatcher : null);
		if (val == null || val.HasShutdownStarted)
		{
			return;
		}
		await val.InvokeAsync((Action)(() =>
		{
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
			}
			catch
			{
			}
		}), (DispatcherPriority)4, cancellationToken).Task;
	}

	private static async Task WriteFailureAsync(SslStream stream, string status, string message, CancellationToken cancellationToken)
	{
		await WriteMessageAsync(stream, new PeerReply(status, null, null, null, null, null, message, null, 0L), cancellationToken);
	}

	private static async Task<T> ReadPairingResponseAsync<T>(Stream stream, string stage, PeerDevice peer, CancellationToken cancellationToken)
	{
		try
		{
			return await ReadMessageAsync<T>(stream, cancellationToken);
		}
		catch (Exception ex) when (IsUnexpectedEndOfStream(ex))
		{
			PairingDiagnosticLog.Write("pair-client", peer.DeviceId + "@" + peer.Address, ex);
			throw new IOException(stage + "时目标电脑提前关闭了连接。请确认两台电脑都运行同一版本邻控，目标电脑的安全会话服务和防火墙 TCP 39518 已就绪；若之前曾中断配对，可直接用当前配对码重试。诊断日志：" + PairingDiagnosticLog.PathOnDisk, ex);
		}
	}

	private static bool IsUnexpectedEndOfStream(Exception exception)
	{
		for (Exception ex = exception; ex != null; ex = ex.InnerException)
		{
			if (ex is EndOfStreamException)
			{
				return true;
			}
			if (ex.Message.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("0 bytes from the transport stream", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	private static async Task WriteMessageAsync<T>(Stream stream, T message, CancellationToken cancellationToken)
	{
		byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
		try
		{
			int num = payload.Length;
			if ((num < 2 || num > 16384) ? true : false)
			{
				throw new InvalidDataException("邻控握手数据长度超出限制。");
			}
			byte[] array = new byte[4];
			BinaryPrimitives.WriteInt32BigEndian(array, payload.Length);
			await stream.WriteAsync(array, cancellationToken);
			await stream.WriteAsync(payload, cancellationToken);
			await stream.FlushAsync(cancellationToken);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(payload);
		}
	}

	private static async Task<T> ReadMessageAsync<T>(Stream stream, CancellationToken cancellationToken)
	{
		byte[] header = new byte[4];
		await stream.ReadExactlyAsync(header, cancellationToken);
		int num = BinaryPrimitives.ReadInt32BigEndian(header);
		if ((num < 2 || num > 16384) ? true : false)
		{
			throw new InvalidDataException("邻控握手数据长度无效。");
		}
		byte[] payload = new byte[num];
		try
		{
			await stream.ReadExactlyAsync(payload, cancellationToken);
			T val = JsonSerializer.Deserialize<T>(payload, JsonOptions);
			if (val == null)
			{
				throw new InvalidDataException("邻控握手数据为空。");
			}
			return val;
		}
		catch (JsonException innerException)
		{
			throw new InvalidDataException("邻控握手数据格式无效。", innerException);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(payload);
		}
	}

	private static byte[] DecodeNonce(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			throw new InvalidDataException("配对随机数缺失。");
		}
		byte[] array;
		try
		{
			array = Convert.FromBase64String(value);
		}
		catch (FormatException innerException)
		{
			throw new InvalidDataException("配对随机数格式无效。", innerException);
		}
		if (array.Length != 32)
		{
			CryptographicOperations.ZeroMemory(array);
			throw new InvalidDataException("配对随机数长度无效。");
		}
		return array;
	}

	private static byte[] DecodeProof(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			throw new InvalidDataException("设备身份证明缺失。");
		}
		byte[] array;
		try
		{
			array = Convert.FromBase64String(value);
		}
		catch (FormatException innerException)
		{
			throw new InvalidDataException("设备身份证明格式无效。", innerException);
		}
		if (array.Length != 32)
		{
			CryptographicOperations.ZeroMemory(array);
			throw new InvalidDataException("设备身份证明长度无效。");
		}
		return array;
	}

	private static string SafeDisplayName(string? value, string fallback)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return fallback;
		}
		string text = new string(value.Where((char character) => !char.IsControl(character)).Take(32).ToArray()).Trim();
		if (text.Length != 0)
		{
			return text;
		}
		return fallback;
	}

	internal const int MaxRoutedProbeConcurrency = 12;

	internal const int MaxManualDeepSweepHosts = 256;

	internal static readonly TimeSpan RoutedScanBackgroundInterval = TimeSpan.FromSeconds(60L);

	internal static readonly TimeSpan DeepSweepCooldown = TimeSpan.FromMinutes(3L);

	private volatile bool _manualDeepSweepRequested;

	private long _lastDeepSweepTicks;

	private int _routedScanRound;

	private readonly ConcurrentDictionary<string, DateTime> _recentRoutedHints = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

	internal void EnqueueRoutedHint(IPAddress address)
	{
		CancellationTokenSource stop = _stop;
		if (stop == null)
		{
			return;
		}
		CancellationToken token;
		try
		{
			if (stop.IsCancellationRequested)
			{
				return;
			}
			token = stop.Token;
		}
		catch (ObjectDisposedException)
		{
			return;
		}
		if (!LanNetworkPolicy.IsPrivateIpv4(address) || LanNetworkPolicy.IsSameLocalSubnet(address))
		{
			return;
		}
		string key = address.ToString();
		DateTime now = DateTime.UtcNow;
		if (_recentRoutedHints.TryGetValue(key, out DateTime lastAttempt) && (now - lastAttempt) < TimeSpan.FromSeconds(5L))
		{
			return;
		}
		if (_recentRoutedHints.Count >= 128)
		{
			_recentRoutedHints.Clear();
		}
		_recentRoutedHints[key] = now;
		_ = Task.Run(() => ProbeRoutedPeerAsync(address, connectTimeoutMs: 650, token));
	}

	internal void TriggerRoutedScan(bool includeDeepSweep = false)
	{
		if (includeDeepSweep)
		{
			long nowTicks = Environment.TickCount64;
			long last = Volatile.Read(ref _lastDeepSweepTicks);
			if (last == 0L || nowTicks - last >= (long)DeepSweepCooldown.TotalMilliseconds)
			{
				_manualDeepSweepRequested = true;
			}
		}
		CancellationTokenSource stop = _stop;
		if (stop == null || stop.IsCancellationRequested)
		{
			return;
		}
		try
		{
			_routedScanSignal.Release();
		}
		catch (SemaphoreFullException)
		{
		}
		catch (ObjectDisposedException)
		{
		}
	}

	private async Task DiscoverRoutedPeersAsync(CancellationToken stop)
	{
		try
		{
			while (!stop.IsCancellationRequested)
			{
				try
				{
					DateTime scanStarted = DateTime.UtcNow;
					int round = Interlocked.Increment(ref _routedScanRound);
					bool runDeepSweep = _manualDeepSweepRequested;
					_manualDeepSweepRequested = false;
					if (runDeepSweep)
					{
						Volatile.Write(ref _lastDeepSweepTicks, Environment.TickCount64);
					}

					// 后台默认（每 60 秒）只精准生成真实出现过的主机线索，绝不生成数千个跨网段黑洞 IP 冲击家用路由器 NAT 状态表
					List<IPAddress> knownHosts = CollectKnownRoutedAddresses();
					RoutedScanPlan plan = await GatewayDiscovery.BuildRoutedScanPlanAsync(knownHosts, includeCommonSubnets: runDeepSweep, stop).ConfigureAwait(false);
					if (round == 1)
					{
						StatusChanged?.Invoke($"安全会话服务已就绪 · TCP {39518} · 跨网段精准探测（已发现 {plan.PriorityHosts.Length} 台线索主机）");
					}

					// 1. 默认永远只精准探测历史已配对、活跃 TCP、ARP 邻居与单机路由表里真实出现过的主机（限流并发 <= 12 + 微间隔平滑）
					if (plan.PriorityHosts.Length > 0)
					{
						await ProbeAddressBatchSmoothlyAsync(plan.PriorityHosts, connectTimeoutMs: 550, throttleDelayMs: 12, stop).ConfigureAwait(false);
					}

					// 2. 仅当用户手动点击「重新扫描」且满足 3 分钟冷却保护时，按 <= 12 并发和总量上限温和扩扫热点跨网段候选，绝不洪泛盲扫
					if (runDeepSweep)
					{
						IPAddress[] cappedSweep = plan.TopologySubnetHosts
							.Concat(plan.CommonSubnetHosts)
							.Take(MaxManualDeepSweepHosts)
							.ToArray();
						if (cappedSweep.Length > 0)
						{
							await ProbeAddressBatchSmoothlyAsync(cappedSweep, connectTimeoutMs: 260, throttleDelayMs: 18, stop).ConfigureAwait(false);
						}
					}

					ExpireDiscoveries(_routedDiscoveries, scanStarted);
					ExpireDiscoveries(_incomingDiscoveries, scanStarted.AddSeconds(-65.0));
				}
				catch (Exception ex) when (ex is IOException || ex is SocketException || ex is NetworkInformationException)
				{
					PairingDiagnosticLog.Write("routed-discovery", null, ex);
				}
				await _routedScanSignal.WaitAsync(RoutedScanBackgroundInterval, stop).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (stop.IsCancellationRequested)
		{
		}
	}

	private async Task ProbeAddressBatchSmoothlyAsync(IPAddress[] hosts, int connectTimeoutMs, int throttleDelayMs, CancellationToken stop)
	{
		if (hosts.Length == 0)
		{
			return;
		}
		await Parallel.ForEachAsync(hosts, new ParallelOptions
		{
			CancellationToken = stop,
			MaxDegreeOfParallelism = MaxRoutedProbeConcurrency
		}, async (address, ct) =>
		{
			await ProbeRoutedPeerAsync(address, connectTimeoutMs, ct).ConfigureAwait(false);
			if (throttleDelayMs > 0 && !ct.IsCancellationRequested)
			{
				try
				{
					await Task.Delay(throttleDelayMs, ct).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
				}
			}
		}).ConfigureAwait(false);
	}

	private List<IPAddress> CollectKnownRoutedAddresses()
	{
		List<IPAddress> list = new List<IPAddress>();
		foreach (PairedPeerInfo item in _pairedPeers.GetAll())
		{
			CryptographicOperations.ZeroMemory(item.PairSecret);
			if (!string.IsNullOrWhiteSpace(item.RoutedAddress) && IPAddress.TryParse(item.RoutedAddress, out IPAddress? addr))
			{
				list.Add(addr);
			}
		}
		foreach (PeerDevice discovered in _routedDiscoveries.Values)
		{
			if (!string.IsNullOrWhiteSpace(discovered.Address) && IPAddress.TryParse(discovered.Address, out IPAddress? addr))
			{
				list.Add(addr);
			}
		}
		return list;
	}

	private void ExpireDiscoveries(ConcurrentDictionary<string, PeerDevice> discoveries, DateTime cutoff)
	{
		foreach (KeyValuePair<string, PeerDevice> discovery in discoveries)
		{
			if (!(discovery.Value.LastSeenUtc >= cutoff) && discoveries.TryRemove(discovery))
			{
				LinkUnavailable?.Invoke(discovery.Key);
			}
		}
	}

	private void ObserveIncomingDiscovery(PeerHello hello, string fingerprint)
	{
		if (string.IsNullOrWhiteSpace(hello.DisplayName) || hello.DeviceId.Equals(_identity.DeviceId, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		PairedPeerInfo pairedPeerInfo = _pairedPeers.Find(hello.DeviceId);
		if ((object)pairedPeerInfo != null)
		{
			_pairedPeers.UpdatePeerMetadata(hello.DeviceId, hello.MacAddress, null, hello.GpuSummary, hello.AppVersion);
			CryptographicOperations.ZeroMemory(pairedPeerInfo.PairSecret);
		}
		else if (_incomingDiscoveries.Count < 128 || _incomingDiscoveries.ContainsKey(hello.DeviceId))
		{
			string text = SafeDisplayName(hello.DisplayName, "邻控设备");
			PeerDevice peerDevice = new PeerDevice
			{
				DeviceId = hello.DeviceId,
				Alias = text,
				HostName = text,
				Address = "",
				ControlPort = 39518,
				AwaitsPeerPairing = true,
				AppVersion = SafeVersionOrEmpty(hello.AppVersion),
				MacAddress = WakeOnLanService.TryNormalizeMac(hello.MacAddress, out string cleanMac) ? cleanMac : null,
				GpuSummary = hello.GpuSummary,
				LastSeenUtc = DateTime.UtcNow,
				ExpectedCertificateSha256 = fingerprint
			};
			_incomingDiscoveries[peerDevice.DeviceId] = peerDevice;
			if (!_routedDiscoveries.ContainsKey(peerDevice.DeviceId))
			{
				LinkAvailable?.Invoke(peerDevice);
			}
		}
	}

	private async ValueTask ProbeRoutedPeerAsync(IPAddress address, int connectTimeoutMs, CancellationToken stop)
	{
		try
		{
			PeerDevice peerDevice = await IdentifyRoutedPeerAsync(address, connectTimeoutMs, stop).ConfigureAwait(false);
			PairedPeerInfo pairedPeerInfo = _pairedPeers.Find(peerDevice.DeviceId);
			if ((object)pairedPeerInfo != null)
			{
				try
				{
					if (!pairedPeerInfo.CertificateSha256.Equals(peerDevice.ExpectedCertificateSha256, StringComparison.OrdinalIgnoreCase))
					{
						return;
					}
					lock (_routeGate)
					{
						if ((!_routes.TryGetValue(peerDevice.DeviceId, out RouteWorker value) || !value.Online) && (string.Equals(pairedPeerInfo.RoutedAddress, peerDevice.Address, StringComparison.Ordinal) || _pairedPeers.SaveDiscoveredAddress(peerDevice.DeviceId, pairedPeerInfo.CertificateSha256, peerDevice.Address, pairedPeerInfo.RoutedAddress)))
						{
							StartRoute(peerDevice.DeviceId, address);
						}
					}
					PeerDevice pairedCard = new PeerDevice
					{
						DeviceId = peerDevice.DeviceId,
						Alias = peerDevice.Alias,
						HostName = peerDevice.HostName,
						Address = peerDevice.Address,
						ControlPort = peerDevice.ControlPort,
						UsesSavedAddress = true,
						IsPaired = true,
						AppVersion = peerDevice.AppVersion,
						LastSeenUtc = peerDevice.LastSeenUtc,
						ExpectedCertificateSha256 = peerDevice.ExpectedCertificateSha256
					};
					if (_routedDiscoveries.Count < 128 || _routedDiscoveries.ContainsKey(pairedCard.DeviceId))
					{
						_routedDiscoveries[pairedCard.DeviceId] = pairedCard;
						if (!_reverseOffers.ContainsKey(pairedCard.DeviceId))
						{
							LinkAvailable?.Invoke(pairedCard);
						}
					}
					return;
				}
				finally
				{
					CryptographicOperations.ZeroMemory(pairedPeerInfo.PairSecret);
				}
			}
			if (_routedDiscoveries.Count < 128 || _routedDiscoveries.ContainsKey(peerDevice.DeviceId))
			{
				_routedDiscoveries[peerDevice.DeviceId] = peerDevice;
				LinkAvailable?.Invoke(peerDevice);
			}
		}
		catch (Exception ex) when (ex is IOException || ex is SocketException || ex is AuthenticationException || ex is OperationCanceledException || ex is JsonException)
		{
		}
	}

	private async Task<PeerDevice> IdentifyRoutedPeerAsync(IPAddress address, int connectTimeoutMs, CancellationToken stop)
	{
		using TcpClient tcp = new TcpClient(AddressFamily.InterNetwork)
		{
			NoDelay = true
		};
		using (CancellationTokenSource connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
		{
			connectTimeout.CancelAfter(connectTimeoutMs);
			await tcp.ConnectAsync(address, 39518, connectTimeout.Token).ConfigureAwait(false);
		}
		using CancellationTokenSource handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
		handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(3L));
		string deviceId = null;
		string fingerprint = null;
		using SslStream tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (object _, X509Certificate? remote, X509Chain? _, SslPolicyErrors _) =>
		{
			if (!DeviceCertificateStore.IsValidDeviceCertificate(remote, out string deviceId2) || deviceId2.Equals(_identity.DeviceId, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			deviceId = deviceId2;
			fingerprint = remote.GetCertHashString(HashAlgorithmName.SHA256);
			return true;
		});
		SslClientAuthenticationOptions sslClientAuthenticationOptions = new SslClientAuthenticationOptions
		{
			TargetHost = address.ToString()
		};
		X509CertificateCollection x509CertificateCollection = new X509CertificateCollection();
		x509CertificateCollection.Add(_certificate.Certificate);
		sslClientAuthenticationOptions.ClientCertificates = x509CertificateCollection;
		sslClientAuthenticationOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
		sslClientAuthenticationOptions.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;
		await tls.AuthenticateAsClientAsync(sslClientAuthenticationOptions, handshakeTimeout.Token).ConfigureAwait(false);
		byte[] nonce = RandomNumberGenerator.GetBytes(32);
		try
		{
			await WriteMessageAsync(tls, new PeerHello(1, "identify", _identity.DeviceId, _identity.Alias, _certificate.Sha256, Convert.ToBase64String(nonce)), handshakeTimeout.Token).ConfigureAwait(false);
			PeerReply peerReply = await ReadMessageAsync<PeerReply>(tls, handshakeTimeout.Token).ConfigureAwait(false);
			if (deviceId == null || fingerprint == null || peerReply.Status != "identified" || !deviceId.Equals(peerReply.TargetDeviceId, StringComparison.OrdinalIgnoreCase) || !fingerprint.Equals(peerReply.TargetCertificateSha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new AuthenticationException("发现响应与设备证书不一致。");
			}
			string text = SafeDisplayName(peerReply.TargetDisplayName, address.ToString());
			string peerVer = AppUpdateService.TryParseNormalizedVersion(peerReply.AppVersion, out Version? pv) && pv != null
				? pv.ToString(4)
				: "";
			return new PeerDevice
			{
				DeviceId = deviceId,
				Alias = text,
				HostName = text,
				Address = address.ToString(),
				ControlPort = 39518,
				UsesSavedAddress = true,
				AppVersion = peerVer,
				MacAddress = WakeOnLanService.TryNormalizeMac(peerReply.MacAddress, out string? normMac) ? normMac : null,
				GpuSummary = string.IsNullOrWhiteSpace(peerReply.GpuSummary) ? null : peerReply.GpuSummary.Trim(),
				LastSeenUtc = DateTime.UtcNow,
				ExpectedCertificateSha256 = fingerprint
			};
		}
		finally
		{
			CryptographicOperations.ZeroMemory(nonce);
		}
	}

	public async Task<PeerDevice> PairAtAddressAsync(IPAddress address, string code, CancellationToken token = default(CancellationToken))
	{
		if (!IsRunning)
		{
			throw new InvalidOperationException("请先完成一键配置。");
		}
		if (!LanNetworkPolicy.IsPrivateIpv4(address))
		{
			throw new ArgumentException("请输入局域网 IPv4 地址。", "address");
		}
		PeerDevice peerDevice = await PairCoreAsync(new PeerDevice
		{
			DeviceId = "",
			Alias = address.ToString(),
			HostName = address.ToString(),
			Address = address.ToString(),
			ControlPort = 39518,
			UsesSavedAddress = true
		}, code, token);
		StartRoute(peerDevice.DeviceId, address);
		return peerDevice;
	}

	public Task<RemoteControlClient> OpenRemoteAsync(PeerDevice peer, CancellationToken token = default(CancellationToken))
	{
		if (!peer.IsReverse)
		{
			return RemoteControlClient.ConnectAsync(peer, _identity, _certificate, _pairedPeers, token);
		}
		if (!_reverseOffers.TryGetValue(peer.DeviceId, out ReverseOffer value) || !value.TryClaim())
		{
			throw new InvalidOperationException("设备正在重连，请稍后双击重试。");
		}
		return RemoteControlClient.ConnectOnReverseAsync(value, value.Tls, peer, _identity, _certificate, _pairedPeers, token);
	}

	internal bool HasUsableLink(string deviceId)
	{
		if (_reverseOffers.ContainsKey(deviceId) || _routedDiscoveries.ContainsKey(deviceId))
		{
			return true;
		}
		lock (_routeGate)
		{
			RouteWorker value;
			return _routes.TryGetValue(deviceId, out value) && value.Online;
		}
	}

	internal PeerDevice? GetIncomingDiscovery(string deviceId)
	{
		return _incomingDiscoveries.GetValueOrDefault(deviceId);
	}

	private void StartSavedRoutes()
	{
		foreach (PairedPeerInfo item in _pairedPeers.GetAll())
		{
			CryptographicOperations.ZeroMemory(item.PairSecret);
			if (IPAddress.TryParse(item.RoutedAddress, out IPAddress address) && LanNetworkPolicy.IsPrivateIpv4(address))
			{
				StartRoute(item.DeviceId, address);
			}
		}
	}

	private void StartRoute(string deviceId, IPAddress address)
	{
		lock (_routeGate)
		{
			if (_stop == null || _stop.IsCancellationRequested)
			{
				return;
			}
			if (_routes.TryGetValue(deviceId, out RouteWorker value))
			{
				if (value.Address.Equals(address) && !value.Task.IsCompleted)
				{
					return;
				}
				value.Stop.Cancel();
			}
			RouteWorker worker = new RouteWorker(address, CancellationTokenSource.CreateLinkedTokenSource(_stop.Token));
			Task previous = value?.Task ?? Task.CompletedTask;
			_routes[deviceId] = worker;
			worker.Task = Task.Run(async () =>
			{
				_ = 1;
				try
				{
					await previous.ConfigureAwait(continueOnCapturedContext: false);
					await RunRouteAsync(deviceId, worker).ConfigureAwait(continueOnCapturedContext: false);
				}
				finally
				{
					lock (_routeGate)
					{
						if (_routes.TryGetValue(deviceId, out RouteWorker value2) && value2 == worker)
						{
							_routes.Remove(deviceId);
						}
					}
					worker.Stop.Dispose();
				}
			});
		}
	}

	private async Task StopRoutesAsync()
	{
		Task[] tasks;
		lock (_routeGate)
		{
			tasks = _routes.Values.Select((RouteWorker worker) => worker.Task).ToArray();
		}
		await Task.WhenAll(tasks).ConfigureAwait(continueOnCapturedContext: false);
	}

	private async Task RunRouteAsync(string deviceId, RouteWorker worker)
	{
		CancellationToken token = worker.Stop.Token;
		int backoff = 1;
		try
		{
			while (!token.IsCancellationRequested)
			{
				PairedPeerInfo peer = _pairedPeers.Find(deviceId);
				if ((object)peer == null)
				{
					break;
				}
				try
				{
					await WaitForReverseSessionAsync(peer, worker, token).ConfigureAwait(continueOnCapturedContext: false);
					backoff = 1;
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested)
				{
					break;
				}
				catch (Exception ex2) when ((ex2 is IOException || ex2 is SocketException || ex2 is AuthenticationException || ex2 is OperationCanceledException) ? true : false)
				{
					if (worker.Online)
					{
						PairingDiagnosticLog.Write("reverse-link", worker.Address.ToString(), ex2);
					}
					worker.Online = false;
					LinkUnavailable?.Invoke(deviceId);
					backoff = Math.Min(backoff * 2, 15);
				}
				finally
				{
					CryptographicOperations.ZeroMemory(peer.PairSecret);
				}
				await Task.Delay(TimeSpan.FromSeconds(backoff), token).ConfigureAwait(continueOnCapturedContext: false);
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
		}
		finally
		{
			worker.Online = false;
			LinkUnavailable?.Invoke(deviceId);
		}
	}

	private async Task WaitForReverseSessionAsync(PairedPeerInfo peer, RouteWorker worker, CancellationToken stop)
	{
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
		timeout.CancelAfter(HandshakeTimeout);
		using TcpClient tcp = new TcpClient(AddressFamily.InterNetwork)
		{
			NoDelay = true
		};
		await tcp.ConnectAsync(worker.Address, 39518, timeout.Token).ConfigureAwait(continueOnCapturedContext: false);
		using SslStream tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (object _, X509Certificate? remote, X509Chain? _, SslPolicyErrors _) => DeviceCertificateStore.IsValidDeviceCertificate(remote, out string deviceId) && deviceId.Equals(peer.DeviceId, StringComparison.OrdinalIgnoreCase) && peer.CertificateSha256.Equals(remote.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase));
		SslClientAuthenticationOptions sslClientAuthenticationOptions = new SslClientAuthenticationOptions
		{
			TargetHost = peer.DeviceId
		};
		X509CertificateCollection x509CertificateCollection = new X509CertificateCollection();
		x509CertificateCollection.Add(_certificate.Certificate);
		sslClientAuthenticationOptions.ClientCertificates = x509CertificateCollection;
		sslClientAuthenticationOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
		sslClientAuthenticationOptions.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;
		await tls.AuthenticateAsClientAsync(sslClientAuthenticationOptions, timeout.Token).ConfigureAwait(continueOnCapturedContext: false);
		byte[] nonce = RandomNumberGenerator.GetBytes(32);
		byte[] remoteNonce = null;
		byte[] remoteProof = null;
		byte[] proof = null;
		try
		{
			await WriteMessageAsync(tls, new PeerHello(1, "reverse", _identity.DeviceId, _identity.Alias, _certificate.Sha256, Convert.ToBase64String(nonce), SupportsAudio: true, SupportsReverseFileTransfer: true, SupportsGpuVideo: true, AppVersion: AppUpdateService.GetCurrentAppVersionString(), MacAddress: WakeOnLanService.GetLocalPrimaryMacAddress(), GpuSummary: GpuAdapterDetector.DetectPrimaryGpu()?.Description), timeout.Token).ConfigureAwait(continueOnCapturedContext: false);
			PeerReply reply = await ReadMessageAsync<PeerReply>(tls, timeout.Token).ConfigureAwait(continueOnCapturedContext: false);
			if (reply.Status != "auth-challenge" || !peer.DeviceId.Equals(reply.TargetDeviceId, StringComparison.OrdinalIgnoreCase) || !peer.CertificateSha256.Equals(reply.TargetCertificateSha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new AuthenticationException(reply.Message ?? "回连身份校验失败，请确认两端使用相同版本。");
			}
			remoteNonce = DecodeNonce(reply.TargetNonceBase64);
			remoteProof = DecodeProof(reply.TargetProofBase64);
			PairingExchange exchange = new PairingExchange(_identity.DeviceId, peer.DeviceId, _certificate.Sha256, peer.CertificateSha256, nonce, remoteNonce);
			if (!PairingCodeProtocol.VerifyKeyedProof(peer.PairSecret, exchange, "target", remoteProof))
			{
				throw new AuthenticationException("回连设备未通过配对验证。");
			}
			proof = PairingCodeProtocol.ComputeKeyedProof(peer.PairSecret, exchange, "controller");
			await WriteMessageAsync(tls, new PeerProof(Convert.ToBase64String(proof)), timeout.Token).ConfigureAwait(continueOnCapturedContext: false);
			PeerReply peerReply = await ReadMessageAsync<PeerReply>(tls, timeout.Token).ConfigureAwait(continueOnCapturedContext: false);
			if (peerReply.Status != "authenticated")
			{
				throw new AuthenticationException(peerReply.Message ?? "对方未接受回连。");
			}
			string? normRevMac = WakeOnLanService.TryNormalizeMac(reply.MacAddress, out string? nm) ? nm : peer.MacAddress;
			string? revGpu = string.IsNullOrWhiteSpace(reply.GpuSummary) ? peer.GpuSummary : reply.GpuSummary.Trim();
			string revVer = AppUpdateService.TryParseNormalizedVersion(reply.AppVersion, out Version? rv) && rv != null ? rv.ToString(4) : (peer.AppVersion ?? "");
			_pairedPeers.UpdatePeerMetadata(peer.DeviceId, normRevMac, worker.Address.ToString(), revGpu, revVer);
			worker.Online = true;
			LinkAvailable?.Invoke(new PeerDevice
			{
				DeviceId = peer.DeviceId,
				HostName = peer.DisplayName,
				Alias = SafeDisplayName(reply.TargetDisplayName, peer.DisplayName),
				Address = worker.Address.ToString(),
				ControlPort = 39518,
				UsesSavedAddress = true,
				IsPaired = true,
				AppVersion = revVer,
				MacAddress = normRevMac,
				GpuSummary = revGpu,
				LastSeenUtc = DateTime.UtcNow
			});
		}
		finally
		{
			CryptographicOperations.ZeroMemory(nonce);
			if (remoteNonce != null)
			{
				CryptographicOperations.ZeroMemory(remoteNonce);
			}
			if (remoteProof != null)
			{
				CryptographicOperations.ZeroMemory(remoteProof);
			}
			if (proof != null)
			{
				CryptographicOperations.ZeroMemory(proof);
			}
		}
		try
		{
			timeout.CancelAfter(TimeSpan.FromSeconds(47L));
			await HandleAuthenticatedRequestAsync(tcp, tls, timeout, stop, reverseTarget: true).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (EndOfStreamException) when (!stop.IsCancellationRequested)
		{
		}
	}

	private async Task OfferReverseConnectionAsync(TcpClient client, SslStream tls, PeerHello hello, CancellationToken stop)
	{
		ReverseOffer offer = new ReverseOffer(client, tls);
		while (!_reverseOffers.TryAdd(hello.DeviceId, offer))
		{
			if (_reverseOffers.TryGetValue(hello.DeviceId, out ReverseOffer value))
			{
				if (!value.TryExpire())
				{
					return;
				}
				bool flag = _reverseOffers.TryUpdate(hello.DeviceId, offer, value);
				value.Dispose();
				if (flag)
				{
					break;
				}
			}
		}
		try
		{
			_incomingDiscoveries.TryRemove(hello.DeviceId, out PeerDevice _);
			string text = SafeDisplayName(hello.DisplayName, "回连设备");
			LinkAvailable?.Invoke(new PeerDevice
			{
				DeviceId = hello.DeviceId,
				HostName = text,
				Alias = text,
				Address = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString(),
				ControlPort = 39518,
				IsReverse = true,
				IsPaired = true,
				AppVersion = SafeVersionOrEmpty(hello.AppVersion),
				LastSeenUtc = DateTime.UtcNow
			});
			try
			{
				await offer.Claimed.Task.WaitAsync(TimeSpan.FromSeconds(38L), stop).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (TimeoutException)
			{
				if (offer.TryExpire())
				{
					return;
				}
			}
			await offer.Finished.Task.WaitAsync(stop).ConfigureAwait(continueOnCapturedContext: false);
		}
		finally
		{
			offer.Dispose();
			_reverseOffers.TryRemove(new KeyValuePair<string, ReverseOffer>(hello.DeviceId, offer));
			if (_routedDiscoveries.TryGetValue(hello.DeviceId, out PeerDevice? fallbackCard))
			{
				LinkAvailable?.Invoke(fallbackCard);
			}
			else
			{
				LinkUnavailable?.Invoke(hello.DeviceId);
			}
		}
	}

	private static string SafeVersionOrEmpty(string? raw)
	{
		return AppUpdateService.TryParseNormalizedVersion(raw, out Version? v) && v != null ? v.ToString(4) : "";
	}

	private async Task<ReverseOffer?> TryWaitClaimReverseOfferAsync(string deviceId, CancellationToken cancellationToken)
	{
		DateTime deadline = DateTime.UtcNow.AddSeconds(6);
		while (!cancellationToken.IsCancellationRequested)
		{
			if (_reverseOffers.TryGetValue(deviceId, out ReverseOffer? offer) && offer.TryClaim())
			{
				return offer;
			}
			if (DateTime.UtcNow >= deadline)
			{
				return null;
			}
			await Task.Delay(250, cancellationToken).ConfigureAwait(false);
		}
		return null;
	}

	internal sealed record PeerSyncItemResult(
		string DeviceId,
		string DisplayName,
		string Address,
		RemoteControlClient.AppUpdateSyncOutcome Outcome);

	internal sealed record PeerSyncBatchProgress(
		int TotalCount,
		int CompletedCount,
		string CurrentDeviceName,
		double OverallPercent,
		string StatusText);

	internal async Task<IReadOnlyList<PeerSyncItemResult>> SyncVersionToPeersAsync(
		IEnumerable<PeerDevice> knownDevices,
		AppUpdateService.UpdatePackageInfo package,
		IProgress<PeerSyncBatchProgress>? progress,
		CancellationToken cancellationToken)
	{
		Dictionary<string, PeerDevice> targets = new Dictionary<string, PeerDevice>(StringComparer.OrdinalIgnoreCase);
		foreach (PeerDevice dev in knownDevices)
		{
			if (!dev.IsPaired || dev.DeviceId.Equals(_identity.DeviceId, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			string? addr = dev.Address;
			if (string.IsNullOrWhiteSpace(addr))
			{
				PairedPeerInfo? stored = _pairedPeers.Find(dev.DeviceId);
				if ((object?)stored != null)
				{
					addr = stored.RoutedAddress;
					CryptographicOperations.ZeroMemory(stored.PairSecret);
				}
			}
			if (string.IsNullOrWhiteSpace(addr))
			{
				continue;
			}
			targets[dev.DeviceId] = new PeerDevice
			{
				DeviceId = dev.DeviceId,
				Alias = string.IsNullOrWhiteSpace(dev.Alias) ? dev.HostName : dev.Alias,
				HostName = dev.HostName,
				Address = addr,
				ControlPort = dev.ControlPort > 0 ? dev.ControlPort : ControlPort,
				UsesSavedAddress = dev.UsesSavedAddress,
				IsReverse = dev.IsReverse || _reverseOffers.ContainsKey(dev.DeviceId),
				IsPaired = true,
				AppVersion = dev.AppVersion,
				ExpectedCertificateSha256 = dev.ExpectedCertificateSha256
			};
		}

		// 补充 PairedPeerStore 中记住过路由 IP 且当前暂未在首页广播出现过的已配对设备
		foreach (PairedPeerInfo paired in _pairedPeers.GetAll())
		{
			try
			{
				if (paired.DeviceId.Equals(_identity.DeviceId, StringComparison.OrdinalIgnoreCase) ||
					targets.ContainsKey(paired.DeviceId) ||
					string.IsNullOrWhiteSpace(paired.RoutedAddress))
				{
					continue;
				}
				targets[paired.DeviceId] = new PeerDevice
				{
					DeviceId = paired.DeviceId,
					Alias = paired.DisplayName,
					HostName = paired.DisplayName,
					Address = paired.RoutedAddress,
					ControlPort = ControlPort,
					UsesSavedAddress = true,
					IsPaired = true,
					ExpectedCertificateSha256 = paired.CertificateSha256
				};
			}
			finally
			{
				CryptographicOperations.ZeroMemory(paired.PairSecret);
			}
		}

		List<PeerDevice> targetList = targets.Values.ToList();
		if (targetList.Count == 0)
		{
			return Array.Empty<PeerSyncItemResult>();
		}

		int completed = 0;
		ConcurrentBag<PeerSyncItemResult> results = new ConcurrentBag<PeerSyncItemResult>();
		ConcurrentDictionary<string, double> perPeerPercent = new ConcurrentDictionary<string, double>(StringComparer.OrdinalIgnoreCase);
		using SemaphoreSlim concurrency = new SemaphoreSlim(3, 3);

		double ComputeOverallPercent()
		{
			if (targetList.Count == 0)
			{
				return 100.0;
			}
			double sum = 0.0;
			foreach (double pct in perPeerPercent.Values)
			{
				sum += pct;
			}
			return Math.Clamp(sum / targetList.Count, 0.0, 100.0);
		}

		Task[] tasks = targetList.Select(async target =>
		{
			await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				string displayName = string.IsNullOrWhiteSpace(target.Alias) ? target.Address : target.Alias;
				perPeerPercent[target.DeviceId] = 0.0;
				progress?.Report(new PeerSyncBatchProgress(targetList.Count, Volatile.Read(ref completed), displayName, ComputeOverallPercent(), $"正在连接 {displayName}（{target.Address}）…"));

				IProgress<(long SentBytes, long TotalBytes)> itemProgress = new Progress<(long SentBytes, long TotalBytes)>(p =>
				{
					double pct = p.TotalBytes > 0 ? Math.Clamp((double)p.SentBytes * 100.0 / p.TotalBytes, 0.0, 100.0) : 0.0;
					perPeerPercent[target.DeviceId] = pct;
					progress?.Report(new PeerSyncBatchProgress(targetList.Count, Volatile.Read(ref completed), displayName, ComputeOverallPercent(), $"正在推送 v{package.Version} 至 {displayName}：{pct:0}%"));
				});

				RemoteControlClient.AppUpdateSyncOutcome outcome;
				if (target.IsReverse || _reverseOffers.ContainsKey(target.DeviceId))
				{
					ReverseOffer? reverseOffer = await TryWaitClaimReverseOfferAsync(target.DeviceId, cancellationToken).ConfigureAwait(false);
					if (reverseOffer != null)
					{
						outcome = await RemoteControlClient.PushAppUpdateOnReverseAsync(
							reverseOffer,
							reverseOffer.Tls,
							target,
							_identity,
							_certificate,
							_pairedPeers,
							package,
							itemProgress,
							cancellationToken).ConfigureAwait(false);
					}
					else
					{
						outcome = new RemoteControlClient.AppUpdateSyncOutcome(
							RemoteControlClient.AppUpdateSyncStatus.Failed,
							target.AppVersion,
							"回连通道正在重连中，请稍等几秒后重试。");
					}
				}
				else
				{
					outcome = await RemoteControlClient.PushAppUpdateAsync(
						target,
						_identity,
						_certificate,
						_pairedPeers,
						package,
						itemProgress,
						cancellationToken).ConfigureAwait(false);
				}

				perPeerPercent[target.DeviceId] = 100.0;
				results.Add(new PeerSyncItemResult(target.DeviceId, displayName, target.Address, outcome));
				int done = Interlocked.Increment(ref completed);
				progress?.Report(new PeerSyncBatchProgress(targetList.Count, done, displayName, ComputeOverallPercent(), $"{displayName}：{outcome.Message}"));
			}
			finally
			{
				concurrency.Release();
			}
		}).ToArray();

		await Task.WhenAll(tasks).ConfigureAwait(false);
		return results.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
	}
}
