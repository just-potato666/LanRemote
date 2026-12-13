using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LanRemote.Models;

namespace LanRemote.Services;

public sealed class RemoteControlClient : IAsyncDisposable
{
	internal enum AppUpdateSyncStatus
	{
		UpdatedAndRestarting,
		AlreadyUpToDate,
		LegacyVersionUnsupported,
		Failed
	}

	internal sealed record AppUpdateSyncOutcome(AppUpdateSyncStatus Status, string? RemoteVersion, string Message);

	private sealed record PeerHello(int Protocol, string Operation, string DeviceId, string DisplayName, string CertificateSha256, string ClientNonceBase64, bool SupportsAudio = false, bool SupportsReverseFileTransfer = false, bool SupportsGpuVideo = false, string? AppVersion = null, string? MacAddress = null, string? GpuSummary = null);

	private sealed record PeerProof(string ProofBase64);

	private sealed record PeerReply(string Status, string? TargetDeviceId = null, string? TargetDisplayName = null, string? TargetCertificateSha256 = null, string? TargetNonceBase64 = null, string? TargetProofBase64 = null, string? Message = null, string? SessionId = null, long LeaseEpoch = 0L, string? ScreenDeviceName = null, string? ScreenDisplayName = null, int ScreenX = 0, int ScreenY = 0, int ScreenWidth = 0, int ScreenHeight = 0, bool SupportsAudio = false, bool SupportsReverseFileTransfer = false, bool SupportsGpuVideo = false, string? TargetGpuName = null, int ScreenRefreshHz = 0, string? AppVersion = null, List<RemoteScreenInfo>? AllScreens = null, bool SupportsPrivacyShield = false, string? MacAddress = null, string? GpuSummary = null);

	private sealed record AppUpdatePeerState(string Status, string? Version, string? CurrentExeSha256, bool CanSelfUpdate, string? Message);

	private sealed record AppUpdateOffer(string Action, string? Version = null, long FileSize = 0L, string? Sha256Hex = null);

	private sealed record AppUpdateResult(string Status, string? Version = null, string? Message = null);

	private sealed record ReversePullStreamItem(RemoteReverseFileMessage? Control, Guid TransferId, FileTransferChunk? Chunk);

	private const int MaximumHandshakeBytes = 16384;

	private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(20L);

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true,
		MaxDepth = 8
	};

	private readonly IDisposable _client;

	private readonly SslStream _tls;

	private readonly string _selfDeviceId;

	private readonly string _peerDeviceId;

	private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);

	private readonly SemaphoreSlim _transferGate = new SemaphoreSlim(1, 1);

	private readonly SemaphoreSlim _reverseTransferGate = new SemaphoreSlim(1, 1);

	private readonly CancellationTokenSource _stop = new CancellationTokenSource();

	private Channel<RemoteFileTransferMessage>? _transferReplies;

	private Channel<RemoteReverseFileMessage>? _reverseManifestReplies;

	private Channel<ReversePullStreamItem>? _reverseStreamItems;

	private Task? _runTask;

	private int _runStarted;

	private int _connectionEnded;

	private long _rxBytesWindow;

	private long _rxWindowStartTicks = Stopwatch.GetTimestamp();

	private volatile int _pingRttMs;

	private double _currentBandwidthMbps;

	public int PingRttMs => _pingRttMs;

	public double CurrentBandwidthMbps => Volatile.Read(ref _currentBandwidthMbps);

	public RemoteSessionInfo Session { get; }

	public bool IsConnected
	{
		get
		{
			if (!_stop.IsCancellationRequested)
			{
				return Volatile.Read(in _connectionEnded) == 0;
			}
			return false;
		}
	}

	public event Action<RemoteVideoFrame>? FrameReceived;

	public event Action<RemoteVideoPatchFrame>? VideoPatchReceived;

	public event Action<RemoteAudioFrame>? AudioFrameReceived;

	public event Action<RemoteControlCommand>? ClipboardTextReceived;

	public event Action<RemoteReverseFileMessage>? ClipboardFilesOffered;

	public event Action<RemoteControlCommand>? SessionStatusChanged;

	public event Action<string>? CursorShapeChanged;

	public event Action<RemoteScreenInfo>? ScreenChanged;

	public event Action<bool, string>? PrivacyStatusChanged;

	public event Action<string>? Disconnected;

	private RemoteControlClient(IDisposable client, SslStream tls, RemoteSessionInfo session, string selfDeviceId, string peerDeviceId)
	{
		_client = client;
		_tls = tls;
		Session = session;
		_selfDeviceId = selfDeviceId;
		_peerDeviceId = peerDeviceId;
	}

	private static async Task<(TcpClient Client, SslStream Tls, PairedPeerInfo Paired, string RemoteCertSha256)> OpenPairedTlsAsync(
		PeerDevice peer,
		DeviceIdentity identity,
		DeviceCertificateStore certificate,
		PairedPeerStore pairedPeers,
		CancellationToken handshakeCancellation)
	{
		ArgumentNullException.ThrowIfNull(peer, "peer");
		if (peer.ControlPort != 39518)
		{
			throw new InvalidOperationException("目标设备的安全会话端口不受支持，请确认两端使用相同版本。");
		}
		PairedPeerInfo paired = pairedPeers.Find(peer.DeviceId) ?? throw new AuthenticationException("此设备尚未配对。请先完成安全配对。");
		TcpClient client = new TcpClient(AddressFamily.InterNetwork)
		{
			NoDelay = true
		};
		SslStream tls = null;
		string remoteCertificateSha256 = null;
		try
		{
			if (!IPAddress.TryParse(peer.Address, out IPAddress address))
			{
				throw new InvalidOperationException("目标设备没有有效的局域网地址。");
			}
			bool isSameSubnet = LanNetworkPolicy.IsSameLocalSubnet(address);
			bool isPrivate = LanNetworkPolicy.IsPrivateIpv4(address);
			bool isKnownRouted = string.Equals(paired.RoutedAddress, address.ToString(), StringComparison.Ordinal);
			bool isVerifiedCrossSubnet = peer.UsesSavedAddress &&
				!string.IsNullOrWhiteSpace(peer.ExpectedCertificateSha256) &&
				peer.ExpectedCertificateSha256.Equals(paired.CertificateSha256, StringComparison.OrdinalIgnoreCase);
			if (!isSameSubnet && (!isPrivate || (!isKnownRouted && !isVerifiedCrossSubnet)))
			{
				throw new InvalidOperationException("目标设备不在可连接的局域网内。");
			}
			if (!isSameSubnet && isPrivate && !isKnownRouted && isVerifiedCrossSubnet)
			{
				pairedPeers.SaveDiscoveredAddress(peer.DeviceId, paired.CertificateSha256, address.ToString(), paired.RoutedAddress);
			}
			await client.ConnectAsync(address, peer.ControlPort, handshakeCancellation);
			tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (object _, X509Certificate? remoteCertificate, X509Chain? _, SslPolicyErrors _) =>
			{
				if (!DeviceCertificateStore.IsValidDeviceCertificate(remoteCertificate, out string deviceId) || !deviceId.Equals(peer.DeviceId, StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
				string certHashString = remoteCertificate.GetCertHashString(HashAlgorithmName.SHA256);
				if (!certHashString.Equals(paired.CertificateSha256, StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
				remoteCertificateSha256 = certHashString;
				return true;
			});
			X509CertificateCollection clientCertificates = new X509CertificateCollection { certificate.Certificate };
			await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
			{
				TargetHost = peer.DeviceId,
				ClientCertificates = clientCertificates,
				EnabledSslProtocols = (SslProtocols.Tls12 | SslProtocols.Tls13),
				CertificateRevocationCheckMode = X509RevocationMode.NoCheck
			}, handshakeCancellation);
			if (string.IsNullOrWhiteSpace(remoteCertificateSha256))
			{
				throw new AuthenticationException("目标电脑的证书指纹不匹配。请取消配对后重新配对。");
			}
			return (client, tls, paired, remoteCertificateSha256);
		}
		catch
		{
			CryptographicOperations.ZeroMemory(paired.PairSecret);
			tls?.Dispose();
			client?.Dispose();
			throw;
		}
	}

	private static async Task PerformPairedChallengeProofAsync(
		SslStream tls,
		string operation,
		PeerDevice peer,
		DeviceIdentity identity,
		DeviceCertificateStore certificate,
		PairedPeerInfo paired,
		string remoteCertificateSha256,
		CancellationToken cancellationToken)
	{
		byte[] clientNonce = RandomNumberGenerator.GetBytes(32);
		byte[] targetNonce = null;
		byte[] targetProof = null;
		byte[] controllerProof = null;
		try
		{
			await WriteHandshakeAsync(tls, new PeerHello(1, operation, identity.DeviceId, identity.Alias, certificate.Sha256, Convert.ToBase64String(clientNonce), SupportsAudio: true, SupportsReverseFileTransfer: true, SupportsGpuVideo: true), cancellationToken);
			PeerReply peerReply = await ReadHandshakeAsync<PeerReply>(tls, cancellationToken);
			if (!string.Equals(peerReply.Status, "auth-challenge", StringComparison.Ordinal))
			{
				if (string.Equals(peerReply.Status, "unsupported", StringComparison.OrdinalIgnoreCase))
				{
					throw new NotSupportedException(peerReply.Message ?? "对方版本过旧，不支持此操作。");
				}
				throw new InvalidOperationException(peerReply.Message ?? "目标设备拒绝连接。");
			}
			if (!string.Equals(peerReply.TargetDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase) || !string.Equals(peerReply.TargetCertificateSha256, remoteCertificateSha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new AuthenticationException("目标设备身份验证失败。");
			}
			targetNonce = Decode32(peerReply.TargetNonceBase64, "目标随机数");
			targetProof = Decode32(peerReply.TargetProofBase64, "目标设备证明");
			PairingExchange exchange = new PairingExchange(identity.DeviceId, peer.DeviceId, certificate.Sha256, remoteCertificateSha256, clientNonce, targetNonce);
			if (!PairingCodeProtocol.VerifyKeyedProof(paired.PairSecret, exchange, "target", targetProof))
			{
				throw new AuthenticationException("目标设备的加密配对证明无效。");
			}
			controllerProof = PairingCodeProtocol.ComputeKeyedProof(paired.PairSecret, exchange, "controller");
			await WriteHandshakeAsync(tls, new PeerProof(Convert.ToBase64String(controllerProof)), cancellationToken);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(clientNonce);
			if (targetNonce != null) CryptographicOperations.ZeroMemory(targetNonce);
			if (targetProof != null) CryptographicOperations.ZeroMemory(targetProof);
			if (controllerProof != null) CryptographicOperations.ZeroMemory(controllerProof);
		}
	}

	internal static async Task<AppUpdateSyncOutcome> PushAppUpdateAsync(
		PeerDevice peer,
		DeviceIdentity identity,
		DeviceCertificateStore certificate,
		PairedPeerStore pairedPeers,
		AppUpdateService.UpdatePackageInfo package,
		IProgress<(long SentBytes, long TotalBytes)>? progress,
		CancellationToken cancellationToken)
	{
		using CancellationTokenSource handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		handshakeTimeout.CancelAfter(HandshakeTimeout);
		TcpClient? client = null;
		SslStream? tls = null;
		PairedPeerInfo? paired = null;
		try
		{
			(client, tls, paired, string remoteCertSha256) = await OpenPairedTlsAsync(peer, identity, certificate, pairedPeers, handshakeTimeout.Token);
			return await PushAppUpdateCoreAsync(tls, peer, identity, certificate, paired, remoteCertSha256, package, progress, isReverse: false, handshakeTimeout, cancellationToken);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return new AppUpdateSyncOutcome(AppUpdateSyncStatus.Failed, peer.AppVersion, ex.Message);
		}
		finally
		{
			if ((object?)paired != null)
			{
				CryptographicOperations.ZeroMemory(paired.PairSecret);
			}
			tls?.Dispose();
			client?.Dispose();
		}
	}

	internal static async Task<AppUpdateSyncOutcome> PushAppUpdateOnReverseAsync(
		IDisposable transport,
		SslStream tls,
		PeerDevice peer,
		DeviceIdentity identity,
		DeviceCertificateStore certificate,
		PairedPeerStore pairedPeers,
		AppUpdateService.UpdatePackageInfo package,
		IProgress<(long SentBytes, long TotalBytes)>? progress,
		CancellationToken cancellationToken)
	{
		using CancellationTokenSource handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		handshakeTimeout.CancelAfter(HandshakeTimeout);
		PairedPeerInfo? paired = null;
		try
		{
			paired = pairedPeers.Find(peer.DeviceId) ?? throw new AuthenticationException("此设备已取消配对。");
			X509Certificate? remoteCertificate = tls.RemoteCertificate;
			if (!DeviceCertificateStore.IsValidDeviceCertificate(remoteCertificate, out string deviceId) ||
				!deviceId.Equals(peer.DeviceId, StringComparison.OrdinalIgnoreCase) ||
				!paired.CertificateSha256.Equals(remoteCertificate.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase))
			{
				throw new AuthenticationException("回连设备的身份已变化。");
			}
			return await PushAppUpdateCoreAsync(tls, peer, identity, certificate, paired, paired.CertificateSha256, package, progress, isReverse: true, handshakeTimeout, cancellationToken);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return new AppUpdateSyncOutcome(AppUpdateSyncStatus.Failed, peer.AppVersion, ex.Message);
		}
		finally
		{
			if ((object?)paired != null)
			{
				CryptographicOperations.ZeroMemory(paired.PairSecret);
			}
			transport.Dispose();
		}
	}

	private static async Task<AppUpdateSyncOutcome> PushAppUpdateCoreAsync(
		SslStream tls,
		PeerDevice peer,
		DeviceIdentity identity,
		DeviceCertificateStore certificate,
		PairedPeerInfo paired,
		string remoteCertSha256,
		AppUpdateService.UpdatePackageInfo package,
		IProgress<(long SentBytes, long TotalBytes)>? progress,
		bool isReverse,
		CancellationTokenSource handshakeTimeout,
		CancellationToken cancellationToken)
	{
		try
		{
			await PerformPairedChallengeProofAsync(tls, "app-update", peer, identity, certificate, paired, remoteCertSha256, handshakeTimeout.Token);
		}
		catch (NotSupportedException)
		{
			string verLabel = isReverse ? "0.5.8.0 及更早版本" : "0.5.4.0 及更早版本";
			string routeHint = isReverse ? "跨网段回连通道" : "局域网直连";
			return new AppUpdateSyncOutcome(AppUpdateSyncStatus.LegacyVersionUnsupported, peer.AppVersion, $"对方为 {verLabel}，尚不支持通过{routeHint}远程自动同步，请先手动更新该设备这一次。");
		}

		AppUpdatePeerState peerState = await ReadHandshakeAsync<AppUpdatePeerState>(tls, handshakeTimeout.Token);
		if (string.Equals(peerState.Status, "update-busy", StringComparison.OrdinalIgnoreCase))
		{
			return new AppUpdateSyncOutcome(AppUpdateSyncStatus.Failed, peerState.Version, peerState.Message ?? "目标电脑正在进行另一路更新。");
		}

		int versionCmp = AppUpdateService.CompareVersions(peerState.Version, package.Version);
		if (versionCmp >= 0 ||
			(!string.IsNullOrWhiteSpace(peerState.CurrentExeSha256) &&
			 peerState.CurrentExeSha256.Equals(package.Sha256Hex, StringComparison.OrdinalIgnoreCase)))
		{
			await WriteHandshakeAsync(tls, new AppUpdateOffer("skip"), handshakeTimeout.Token);
			await ReadHandshakeAsync<AppUpdateResult>(tls, handshakeTimeout.Token);
			string skipMessage = versionCmp > 0
				? $"对方版本更高 (v{peerState.Version})，无需同步"
				: $"版本一致 (v{peerState.Version})，无需同步";
			return new AppUpdateSyncOutcome(AppUpdateSyncStatus.AlreadyUpToDate, peerState.Version, skipMessage);
		}

		if (!peerState.CanSelfUpdate)
		{
			await WriteHandshakeAsync(tls, new AppUpdateOffer("skip"), handshakeTimeout.Token);
			return new AppUpdateSyncOutcome(AppUpdateSyncStatus.Failed, peerState.Version, peerState.Message ?? "目标电脑不支持原地更新。");
		}

		handshakeTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
		using CancellationTokenSource transferTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		transferTimeout.CancelAfter(TimeSpan.FromMinutes(3));

		await WriteHandshakeAsync(tls, new AppUpdateOffer("push", package.Version, package.FileSize, package.Sha256Hex), transferTimeout.Token);

		byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(131072);
		try
		{
			using FileStream fs = new FileStream(package.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan);
			long sent = 0;
			while (sent < package.FileSize)
			{
				int read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), transferTimeout.Token);
				if (read <= 0)
				{
					break;
				}
				await tls.WriteAsync(buffer.AsMemory(0, read), transferTimeout.Token);
				sent += read;
				progress?.Report((sent, package.FileSize));
			}
			await tls.FlushAsync(transferTimeout.Token);
		}
		finally
		{
			System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
		}

		AppUpdateResult result = await ReadHandshakeAsync<AppUpdateResult>(tls, transferTimeout.Token);
		if (string.Equals(result.Status, "update-staged", StringComparison.OrdinalIgnoreCase))
		{
			return new AppUpdateSyncOutcome(AppUpdateSyncStatus.UpdatedAndRestarting, package.Version, result.Message ?? $"已推送并正在重启至 v{package.Version}");
		}
		return new AppUpdateSyncOutcome(AppUpdateSyncStatus.Failed, peerState.Version, result.Message ?? "目标设备校验更新失败。");
	}

	public static async Task<RemoteControlClient> ConnectAsync(PeerDevice peer, DeviceIdentity identity, DeviceCertificateStore certificate, PairedPeerStore pairedPeers, CancellationToken cancellationToken = default(CancellationToken))
	{
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(HandshakeTimeout);
		(TcpClient client, SslStream tls, PairedPeerInfo paired, string remoteCertificateSha256) = await OpenPairedTlsAsync(peer, identity, certificate, pairedPeers, timeout.Token);
		try
		{
			RemoteControlClient result = await StartSessionAsync(client, tls, peer, identity, certificate, paired, pairedPeers, remoteCertificateSha256, timeout.Token);
			return result;
		}
		catch
		{
			tls.Dispose();
			client.Dispose();
			throw;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(paired.PairSecret);
		}
	}

	internal static async Task<RemoteControlClient> ConnectOnReverseAsync(IDisposable transport, SslStream tls, PeerDevice peer, DeviceIdentity identity, DeviceCertificateStore certificate, PairedPeerStore pairedPeers, CancellationToken cancellationToken)
	{
		PairedPeerInfo paired = null;
		try
		{
			paired = pairedPeers.Find(peer.DeviceId) ?? throw new AuthenticationException("此设备已取消配对。");
			X509Certificate remoteCertificate = tls.RemoteCertificate;
			if (!DeviceCertificateStore.IsValidDeviceCertificate(remoteCertificate, out string deviceId) || !deviceId.Equals(peer.DeviceId, StringComparison.OrdinalIgnoreCase) || !paired.CertificateSha256.Equals(remoteCertificate.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase))
			{
				throw new AuthenticationException("回连设备的身份已变化。");
			}
			using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(HandshakeTimeout);
			return await StartSessionAsync(transport, tls, peer, identity, certificate, paired, pairedPeers, paired.CertificateSha256, timeout.Token);
		}
		catch
		{
			transport.Dispose();
			throw;
		}
		finally
		{
			if ((object)paired != null)
			{
				CryptographicOperations.ZeroMemory(paired.PairSecret);
			}
		}
	}

	private static async Task<RemoteControlClient> StartSessionAsync(IDisposable transport, SslStream tls, PeerDevice peer, DeviceIdentity identity, DeviceCertificateStore certificate, PairedPeerInfo paired, PairedPeerStore pairedPeers, string remoteCertificateSha256, CancellationToken cancellationToken)
	{
		byte[] clientNonce = RandomNumberGenerator.GetBytes(32);
		byte[] targetNonce = null;
		byte[] targetProof = null;
		byte[] controllerProof = null;
		try
		{
			await WriteHandshakeAsync(tls, new PeerHello(1, "session", identity.DeviceId, identity.Alias, certificate.Sha256, Convert.ToBase64String(clientNonce), SupportsAudio: true, SupportsReverseFileTransfer: true, SupportsGpuVideo: true, AppVersion: AppUpdateService.GetCurrentAppVersionString(), MacAddress: WakeOnLanService.GetLocalPrimaryMacAddress(), GpuSummary: GpuAdapterDetector.DetectPrimaryGpu()?.Description), cancellationToken);
			PeerReply peerReply = await ReadHandshakeAsync<PeerReply>(tls, cancellationToken);
			if (!string.Equals(peerReply.Status, "auth-challenge", StringComparison.Ordinal))
			{
				throw new InvalidOperationException(peerReply.Message ?? "目标设备拒绝建立远程会话。");
			}
			if (!string.Equals(peerReply.TargetDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase) || !string.Equals(peerReply.TargetCertificateSha256, remoteCertificateSha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new AuthenticationException("目标设备身份验证失败。");
			}
			targetNonce = Decode32(peerReply.TargetNonceBase64, "目标随机数");
			targetProof = Decode32(peerReply.TargetProofBase64, "目标设备证明");
			PairingExchange exchange = new PairingExchange(identity.DeviceId, peer.DeviceId, certificate.Sha256, remoteCertificateSha256, clientNonce, targetNonce);
			if (!PairingCodeProtocol.VerifyKeyedProof(paired.PairSecret, exchange, "target", targetProof))
			{
				throw new AuthenticationException("目标设备的加密配对证明无效。");
			}
			controllerProof = PairingCodeProtocol.ComputeKeyedProof(paired.PairSecret, exchange, "controller");
			await WriteHandshakeAsync(tls, new PeerProof(Convert.ToBase64String(controllerProof)), cancellationToken);
			PeerReply peerReply2 = await ReadHandshakeAsync<PeerReply>(tls, cancellationToken);
			if (!string.Equals(peerReply2.Status, "session-start", StringComparison.Ordinal))
			{
				throw new InvalidOperationException(peerReply2.Message ?? "目标设备未能启动远程会话。");
			}
			bool flag = !Guid.TryParse(peerReply2.SessionId, out var result) || result == Guid.Empty;
			if (!flag)
			{
				int screenWidth = peerReply2.ScreenWidth;
				bool flag2 = ((screenWidth < 1 || screenWidth > 16384) ? true : false);
				flag = flag2;
			}
			bool flag3 = flag;
			if (!flag3)
			{
				int screenWidth = peerReply2.ScreenHeight;
				bool flag2 = ((screenWidth < 1 || screenWidth > 16384) ? true : false);
				flag3 = flag2;
			}
			if (flag3)
			{
				throw new InvalidDataException("目标设备返回的画面参数无效。");
			}
			RemoteScreenInfo primaryScreen = new RemoteScreenInfo(peerReply2.ScreenDeviceName ?? "Primary", peerReply2.ScreenDisplayName ?? "主显示器", peerReply2.ScreenX, peerReply2.ScreenY, peerReply2.ScreenWidth, peerReply2.ScreenHeight, peerReply2.ScreenRefreshHz, IsPrimary: true);
			IReadOnlyList<RemoteScreenInfo> allScreens = (peerReply2.AllScreens != null && peerReply2.AllScreens.Count > 0)
				? peerReply2.AllScreens
				: new[] { primaryScreen };
			RemoteSessionInfo session = new RemoteSessionInfo(result, peerReply2.LeaseEpoch, peerReply2.TargetDisplayName ?? peer.Alias, primaryScreen, peerReply2.SupportsAudio, peerReply2.SupportsReverseFileTransfer, peerReply2.SupportsGpuVideo, peerReply2.TargetGpuName, allScreens, peerReply2.SupportsPrivacyShield);
			pairedPeers.UpdatePeerMetadata(peer.DeviceId, peerReply2.MacAddress, peer.Address, peerReply2.TargetGpuName ?? peerReply2.GpuSummary, peerReply2.AppVersion);
			return new RemoteControlClient(transport, tls, session, identity.DeviceId, peer.DeviceId);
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

	public Task RunAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
		if (Interlocked.Exchange(ref _runStarted, 1) != 0)
		{
			throw new InvalidOperationException("远程会话已经启动。");
		}
		_runTask = Task.Run(() => RunCoreAsync(cancellationToken));
		return _runTask;
	}

	public async Task SendInputAsync(RemoteControlCommand command, CancellationToken cancellationToken = default(CancellationToken))
	{
		if (_stop.IsCancellationRequested)
		{
			return;
		}
		RemoteControlCommand normalized = command with
		{
			SessionId = Session.SessionId
		};
		if (!(normalized.Type == "move"))
		{
			await _writeGate.WaitAsync(cancellationToken);
		}
		else if (!(await _writeGate.WaitAsync(0, cancellationToken)))
		{
			return;
		}
		try
		{
			using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
			if (normalized.Type == "button-at")
			{
				await RemoteWireProtocol.WriteControlAsync(_tls, normalized with
				{
					Type = "move"
				}, linked.Token);
				normalized = normalized with
				{
					Type = "button"
				};
			}
			await RemoteWireProtocol.WriteControlAsync(_tls, normalized, linked.Token);
		}
		finally
		{
			_writeGate.Release();
		}
	}

	public async Task<(Guid Token, string Directory)> SelectFileDestinationAsync(bool paste, CancellationToken cancellationToken)
	{
		if (!IsConnected)
		{
			throw new IOException("远程会话已断开，无法选择目标文件夹。");
		}
		using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
		await _transferGate.WaitAsync(linked.Token);
		Channel<RemoteFileTransferMessage> channel = BeginTransferReplies();
		Guid id = Guid.NewGuid();
		try
		{
			RemoteFileTransferMessage request = new RemoteFileTransferMessage(paste ? "paste-destination" : "choose-destination", id, -1L, 0, 0L);
			await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteFileControlAsync(_tls, request, token), linked.Token);
			RemoteFileTransferMessage remoteFileTransferMessage = await ReadTransferReplyAsync(channel, id, TimeSpan.FromSeconds(100L), "等待目标电脑选择文件夹", linked.Token);
			EnsureTransferReply(remoteFileTransferMessage, id, "destination-selected");
			if (string.IsNullOrWhiteSpace(remoteFileTransferMessage.DestinationPath))
			{
				throw new InvalidDataException("目标电脑未返回选定的文件夹。");
			}
			return (Token: id, Directory: remoteFileTransferMessage.DestinationPath);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			if (IsConnected)
			{
				using CancellationTokenSource abort = new CancellationTokenSource(TimeSpan.FromSeconds(2L));
				_ = 3;
				try
				{
					await SendInputAsync(new RemoteControlCommand(Session.SessionId, "file-destination-cancel", 0, 0, 0, 0, null, Pressed: false, 0L, id.ToString()), abort.Token);
				}
				catch (Exception ex2) when ((ex2 is IOException || ex2 is OperationCanceledException || ex2 is ObjectDisposedException) ? true : false)
				{
				}
			}
			throw;
		}
		finally
		{
			EndTransferReplies(channel);
		}
	}

	public async Task<string> SendFileAsync(string sourcePath, string sourceDeviceId, string targetDeviceId, IProgress<RemoteFileTransferProgress>? progress = null, CancellationToken cancellationToken = default(CancellationToken), Guid? destinationToken = null)
	{
		if (!IsConnected)
		{
			throw new IOException("远程会话已断开，无法发送文件。");
		}
		using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
		await _transferGate.WaitAsync(linked.Token);
		Channel<RemoteFileTransferMessage> channel = BeginTransferReplies();
		Guid transferId = Guid.Empty;
		try
		{
			TransferJobStore jobs = TransferJobStore.Shared;
			FileTransferSource source = await OpenOrResumeSourceAsync(sourcePath, sourceDeviceId, targetDeviceId, jobs, linked.Token);
			string result;
			await using (source)
			{
				FileTransferManifest manifest = source.Manifest;
				transferId = manifest.TransferId;
				jobs.Save(sourcePath, targetDeviceId, manifest);
				progress?.Report(new RemoteFileTransferProgress(manifest.TransferId, 0L, manifest.Length));
				FileTransferManifest wireManifest = manifest with
				{
					DestinationToken = destinationToken
				};
				await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteFileStartAsync(_tls, wireManifest, token), linked.Token);
				TimeSpan validationTimeout = TimeSpan.FromMinutes(1L) + TimeSpan.FromSeconds((double)manifest.Length / 16777216.0);
				RemoteFileTransferMessage remoteFileTransferMessage = await ReadTransferReplyAsync(channel, transferId, validationTimeout, "目标电脑准备接收文件", linked.Token);
				if (string.Equals(remoteFileTransferMessage.Type, "completed", StringComparison.Ordinal))
				{
					EnsureTransferReply(remoteFileTransferMessage, manifest.TransferId, "completed");
					progress?.Report(new RemoteFileTransferProgress(manifest.TransferId, manifest.Length, manifest.Length));
					jobs.Remove(sourcePath, targetDeviceId);
					result = remoteFileTransferMessage.DestinationPath ?? "";
				}
				else
				{
					EnsureTransferReply(remoteFileTransferMessage, manifest.TransferId, "resume");
					if (remoteFileTransferMessage.TotalChunks != manifest.ChunkCount || remoteFileTransferMessage.ResumeBitmapBase64 == null)
					{
						throw new InvalidDataException("目标电脑返回的续传状态与文件清单不匹配。");
					}
					byte[] array;
					try
					{
						array = Convert.FromBase64String(remoteFileTransferMessage.ResumeBitmapBase64);
					}
					catch (FormatException innerException)
					{
						throw new InvalidDataException("目标电脑返回的续传位图无效。", innerException);
					}
					FileTransferResumeState fileTransferResumeState = new FileTransferResumeState(remoteFileTransferMessage.TotalChunks, array);
					CryptographicOperations.ZeroMemory(array);
					progress?.Report(new RemoteFileTransferProgress(manifest.TransferId, remoteFileTransferMessage.ReceivedBytes, manifest.Length));
					foreach (int index in fileTransferResumeState.MissingChunks())
					{
						linked.Token.ThrowIfCancellationRequested();
						FileTransferChunk chunk = await source.ReadChunkAsync(index, linked.Token);
						try
						{
							await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteFileChunkAsync(_tls, manifest.TransferId, chunk, token), linked.Token);
						}
						finally
						{
							CryptographicOperations.ZeroMemory(chunk.Payload);
							CryptographicOperations.ZeroMemory(chunk.Sha256);
						}
						RemoteFileTransferMessage remoteFileTransferMessage2 = await ReadTransferReplyAsync(channel, transferId, TimeSpan.FromSeconds(30L), "目标电脑写入文件分块", linked.Token);
						EnsureTransferReply(remoteFileTransferMessage2, manifest.TransferId, "chunk-ack");
						if (remoteFileTransferMessage2.Index != index)
						{
							throw new InvalidDataException("目标电脑确认了错误的文件分块序号。");
						}
						progress?.Report(new RemoteFileTransferProgress(manifest.TransferId, remoteFileTransferMessage2.ReceivedBytes, manifest.Length));
					}
					await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteFileControlAsync(_tls, new RemoteFileTransferMessage("complete", manifest.TransferId, -1L, 0, 0L), token), linked.Token);
					RemoteFileTransferMessage remoteFileTransferMessage3 = await ReadTransferReplyAsync(channel, transferId, validationTimeout, "目标电脑校验并保存文件", linked.Token);
					EnsureTransferReply(remoteFileTransferMessage3, manifest.TransferId, "completed");
					progress?.Report(new RemoteFileTransferProgress(manifest.TransferId, manifest.Length, manifest.Length));
					jobs.Remove(sourcePath, targetDeviceId);
					result = remoteFileTransferMessage3.DestinationPath ?? "";
				}
			}
			return result;
		}
		catch
		{
			if (transferId != Guid.Empty && IsConnected)
			{
				using CancellationTokenSource abort = new CancellationTokenSource(TimeSpan.FromSeconds(2L));
				_ = 10;
				try
				{
					await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteFileControlAsync(_tls, new RemoteFileTransferMessage("cancel-file", transferId, -1L, 0, 0L), token), abort.Token);
				}
				catch (Exception ex) when ((ex is IOException || ex is OperationCanceledException || ex is ObjectDisposedException) ? true : false)
				{
				}
			}
			throw;
		}
		finally
		{
			EndTransferReplies(channel);
		}
	}

	private Channel<RemoteFileTransferMessage> BeginTransferReplies()
	{
		Channel<RemoteFileTransferMessage> channel = Channel.CreateBounded<RemoteFileTransferMessage>(new BoundedChannelOptions(8)
		{
			SingleReader = true,
			SingleWriter = true,
			FullMode = BoundedChannelFullMode.Wait
		});
		Volatile.Write(ref _transferReplies, channel);
		if (!IsConnected)
		{
			channel.Writer.TryComplete(new IOException("远程会话已断开，无法发送文件。"));
		}
		return channel;
	}

	private void EndTransferReplies(Channel<RemoteFileTransferMessage> channel)
	{
		Volatile.Write(ref _transferReplies, null);
		channel.Writer.TryComplete();
		_transferGate.Release();
	}

	private static async Task<FileTransferSource> OpenOrResumeSourceAsync(string sourcePath, string sourceDeviceId, string targetDeviceId, TransferJobStore jobs, CancellationToken cancellationToken)
	{
		FileTransferManifest fileTransferManifest = jobs.Find(sourcePath, targetDeviceId);
		if ((object)fileTransferManifest != null && !fileTransferManifest.SourceDeviceId.Equals(sourceDeviceId, StringComparison.OrdinalIgnoreCase))
		{
			jobs.Remove(sourcePath, targetDeviceId);
			fileTransferManifest = null;
		}
		if ((object)fileTransferManifest != null)
		{
			try
			{
				return await FileTransferSource.ResumeAsync(sourcePath, fileTransferManifest, cancellationToken);
			}
			catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) ? true : false)
			{
				jobs.Remove(sourcePath, targetDeviceId);
			}
		}
		return await FileTransferSender.OpenSourceAsync(sourcePath, Path.GetFileName(sourcePath), sourceDeviceId, targetDeviceId, cancellationToken);
	}

	/// <summary>
	/// 从被控端拉取指定已复制文件到本地目标目录（支持断点续传、分块及整文件 SHA-256 校验）。
	/// </summary>
	public async Task<string> PullClipboardFileAsync(Guid batchId, RemoteClipboardFileEntry entry, string destinationRoot, bool cleanupReceipt, IProgress<long>? progress = null, CancellationToken cancellationToken = default(CancellationToken))
	{
		if (!IsConnected)
		{
			throw new IOException("远程会话已断开，无法拉取文件。");
		}
		if (!Session.PeerSupportsReverseFileTransfer)
		{
			throw new NotSupportedException("对方邻控版本暂不支持反向文件粘贴，请更新两端程序。");
		}
		using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
		await _reverseTransferGate.WaitAsync(linked.Token);
		Channel<RemoteReverseFileMessage> manifestChannel = Channel.CreateBounded<RemoteReverseFileMessage>(new BoundedChannelOptions(8)
		{
			SingleReader = true,
			SingleWriter = true
		});
		Channel<ReversePullStreamItem> streamChannel = Channel.CreateUnbounded<ReversePullStreamItem>(new UnboundedChannelOptions
		{
			SingleReader = true,
			SingleWriter = true
		});
		Volatile.Write(ref _reverseManifestReplies, manifestChannel);
		Volatile.Write(ref _reverseStreamItems, streamChannel);
		if (!IsConnected)
		{
			manifestChannel.Writer.TryComplete(new IOException("远程会话已断开，无法拉取文件。"));
			streamChannel.Writer.TryComplete(new IOException("远程会话已断开，无法拉取文件。"));
		}
		Guid transferId = Guid.Empty;
		try
		{
			RemoteReverseFileMessage startReq = new RemoteReverseFileMessage("pull-file-start", batchId, Guid.Empty, entry.Index);
			await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteReverseFileControlAsync(_tls, startReq, token), linked.Token);

			RemoteReverseFileMessage manifestMsg = await ReadReverseReplyAsync(manifestChannel, batchId, Guid.Empty, TimeSpan.FromSeconds(120L), "等待远程电脑校验文件", linked.Token);
			if (manifestMsg.Type == "pull-file-error")
			{
				throw new IOException(manifestMsg.Message ?? "远程电脑拒绝拉取该文件。");
			}
			if (manifestMsg.Type != "pull-file-manifest" || manifestMsg.Manifest == null)
			{
				throw new InvalidDataException("远程电脑返回了无效的文件清单。");
			}
			FileTransferManifest manifest = manifestMsg.Manifest;
			manifest.Validate();
			if (!manifest.SourceDeviceId.Equals(_peerDeviceId, StringComparison.OrdinalIgnoreCase) || !manifest.TargetDeviceId.Equals(_selfDeviceId, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidDataException("拉取的文件清单设备身份不匹配。");
			}
			if (!string.Equals(manifest.RelativePath, entry.RelativePath, StringComparison.Ordinal) || manifest.Length != entry.Length)
			{
				throw new InvalidDataException("远程文件在复制后已发生变化，请重新复制。");
			}
			transferId = manifest.TransferId;

			string? existing = await FileTransferReceiver.FindCompletedDestinationAsync(destinationRoot, manifest, linked.Token);
			if (existing != null)
			{
				progress?.Report(manifest.Length);
				await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteReverseFileControlAsync(_tls, new RemoteReverseFileMessage("pull-file-cancel", batchId, transferId, entry.Index), token), linked.Token);
				return existing;
			}

			FileTransferReceiver receiver = await FileTransferReceiver.OpenAsync(destinationRoot, manifest, linked.Token);
			await using (receiver)
			{
				FileTransferResumeState resumeState = receiver.GetResumeState();
				progress?.Report(receiver.ReceivedBytes);
				RemoteReverseFileMessage resumeMsg = new RemoteReverseFileMessage("pull-file-resume", batchId, transferId, entry.Index, -1L, resumeState.TotalChunks, receiver.ReceivedBytes, manifest.Length, Convert.ToBase64String(resumeState.ReceivedBitmap));
				await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteReverseFileControlAsync(_tls, resumeMsg, token), linked.Token);

				TimeSpan idleTimeout = TimeSpan.FromSeconds(45L);
				while (true)
				{
					using CancellationTokenSource chunkTimeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
					chunkTimeout.CancelAfter(idleTimeout);
					ReversePullStreamItem item;
					try
					{
						item = await streamChannel.Reader.ReadAsync(chunkTimeout.Token);
					}
					catch (OperationCanceledException) when (!linked.Token.IsCancellationRequested)
					{
						throw new IOException("接收远程文件数据超时，请检查局域网连接。");
					}
					catch (ChannelClosedException ex2) when (ex2.InnerException != null)
					{
						throw new IOException(ex2.InnerException.Message, ex2.InnerException);
					}

					if (item.Chunk != null)
					{
						try
						{
							if (item.TransferId != transferId)
							{
								continue;
							}
							await receiver.ReceiveChunkAsync(item.Chunk, linked.Token);
							progress?.Report(receiver.ReceivedBytes);
						}
						finally
						{
							CryptographicOperations.ZeroMemory(item.Chunk.Payload);
							CryptographicOperations.ZeroMemory(item.Chunk.Sha256);
						}
						continue;
					}
					if (item.Control != null)
					{
						if (item.Control.TransferId != Guid.Empty && item.Control.TransferId != transferId)
						{
							continue;
						}
						if (item.Control.Type == "pull-file-error")
						{
							throw new IOException(item.Control.Message ?? "远程电脑发送文件失败。");
						}
						if (item.Control.Type == "pull-file-eof")
						{
							break;
						}
					}
				}
				string savedPath = await receiver.CompleteAsync(cleanupReceipt, linked.Token);
				progress?.Report(manifest.Length);
				return savedPath;
			}
		}
		catch
		{
			if (transferId != Guid.Empty && IsConnected)
			{
				using CancellationTokenSource abort = new CancellationTokenSource(TimeSpan.FromSeconds(2L));
				try
				{
					await WriteSerializedAsync((CancellationToken token) => RemoteWireProtocol.WriteReverseFileControlAsync(_tls, new RemoteReverseFileMessage("pull-file-cancel", batchId, transferId, entry.Index), token), abort.Token);
				}
				catch
				{
				}
			}
			throw;
		}
		finally
		{
			Volatile.Write(ref _reverseManifestReplies, null);
			Volatile.Write(ref _reverseStreamItems, null);
			manifestChannel.Writer.TryComplete();
			streamChannel.Writer.TryComplete();
			while (streamChannel.Reader.TryRead(out ReversePullStreamItem leftover))
			{
				if (leftover.Chunk != null)
				{
					CryptographicOperations.ZeroMemory(leftover.Chunk.Payload);
					CryptographicOperations.ZeroMemory(leftover.Chunk.Sha256);
				}
			}
			_reverseTransferGate.Release();
		}
	}

	private static async Task<RemoteReverseFileMessage> ReadReverseReplyAsync(Channel<RemoteReverseFileMessage> channel, Guid batchId, Guid transferId, TimeSpan timeout, string operation, CancellationToken cancellationToken)
	{
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(timeout);
		try
		{
			while (true)
			{
				RemoteReverseFileMessage msg = await channel.Reader.ReadAsync(deadline.Token);
				if (msg.Type == "pull-file-error" && (msg.BatchId == Guid.Empty || msg.BatchId == batchId))
				{
					return msg;
				}
				if (msg.BatchId == batchId && (transferId == Guid.Empty || msg.TransferId == transferId))
				{
					return msg;
				}
			}
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			throw new IOException(operation + "超时。");
		}
		catch (ChannelClosedException ex) when (ex.InnerException != null)
		{
			throw new IOException(ex.InnerException.Message, ex.InnerException);
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (!_stop.IsCancellationRequested && _tls.CanWrite)
		{
			try
			{
				using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200L));
				await SendInputAsync(new RemoteControlCommand(Session.SessionId, "stop", 0, 0, 0, 0, null, Pressed: false, 0L), timeout.Token);
			}
			catch
			{
			}
		}
		_stop.Cancel();
		_client.Dispose();
		if (_runTask != null)
		{
			try
			{
				await _runTask;
			}
			catch
			{
			}
		}
		_tls.Dispose();
		_writeGate.Dispose();
		_transferGate.Dispose();
		_reverseTransferGate.Dispose();
		_stop.Dispose();
	}

	private async Task RunCoreAsync(CancellationToken externalToken)
	{
		using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(externalToken, _stop.Token);
		Task heartbeat = HeartbeatLoopAsync(linked.Token);
		string disconnectReason = "远程连接已断开。";
		try
		{
			while (!linked.IsCancellationRequested)
			{
				RemoteWirePacket remoteWirePacket = await RemoteWireProtocol.ReadPacketAsync(_tls, linked.Token);
				SampleBandwidth(remoteWirePacket.Payload.Length + 5);
				switch (remoteWirePacket.Kind)
				{
				case 2:
				{
					RemoteVideoFrame obj3 = RemoteWireProtocol.DecodeFrame(remoteWirePacket);
					try
					{
						FrameReceived?.Invoke(obj3);
					}
					catch
					{
					}
					break;
				}
				case 10:
				{
					RemoteVideoPatchFrame patchFrame = RemoteWireProtocol.DecodeVideoPatch(remoteWirePacket);
					try
					{
						VideoPatchReceived?.Invoke(patchFrame);
					}
					catch
					{
					}
					break;
				}
				case 7:
				{
					RemoteAudioFrame audioFrame = RemoteWireProtocol.DecodeAudioFrame(remoteWirePacket);
					try
					{
						AudioFrameReceived?.Invoke(audioFrame);
					}
					catch
					{
					}
					break;
				}
				case 3:
					disconnectReason = "控制权已结束或被另一台电脑接管。";
					return;
				case 1:
				{
					RemoteControlCommand remoteControlCommand = RemoteWireProtocol.DecodeControl(remoteWirePacket);
					if (remoteControlCommand.SessionId != Session.SessionId)
					{
						break;
					}
					string type = remoteControlCommand.Type;
					if (type == "heartbeat-ack" && remoteControlCommand.Sequence > 0L)
					{
						double elapsedMs = Stopwatch.GetElapsedTime(remoteControlCommand.Sequence).TotalMilliseconds;
						if (elapsedMs >= 0.0 && elapsedMs < 30000.0)
						{
							_pingRttMs = Math.Max(1, (int)Math.Round(elapsedMs));
						}
					}
					else if (type == "cursor-shape" && !string.IsNullOrWhiteSpace(remoteControlCommand.Text))
					{
						try
						{
							CursorShapeChanged?.Invoke(remoteControlCommand.Text);
						}
						catch
						{
						}
					}
					else if (type == "screen-changed" && !string.IsNullOrWhiteSpace(remoteControlCommand.Text))
					{
						try
						{
							RemoteScreenInfo? nextScreen = JsonSerializer.Deserialize<RemoteScreenInfo>(remoteControlCommand.Text);
							if (nextScreen != null)
							{
								ScreenChanged?.Invoke(nextScreen);
							}
						}
						catch
						{
						}
					}
					else if (type == "privacy-status" && remoteControlCommand.Text != null)
					{
						try
						{
							bool active = remoteControlCommand.Text.StartsWith("on:", StringComparison.OrdinalIgnoreCase);
							string msg = remoteControlCommand.Text.Contains(':', StringComparison.Ordinal)
								? remoteControlCommand.Text.Substring(remoteControlCommand.Text.IndexOf(':') + 1)
								: remoteControlCommand.Text;
							PrivacyStatusChanged?.Invoke(active, msg);
						}
						catch
						{
						}
					}
					else if (type == "capture-status" || type == "input-status" || type == "audio-status")
					{
						try
						{
							SessionStatusChanged?.Invoke(remoteControlCommand);
						}
						catch
						{
						}
					}
					else if (remoteControlCommand.Type == "clipboard-publish" && remoteControlCommand.Text != null)
					{
						try
						{
							ClipboardTextReceived?.Invoke(remoteControlCommand);
						}
						catch
						{
						}
					}
					break;
				}
				case 6:
				{
					RemoteFileTransferMessage item = RemoteWireProtocol.DecodeFileControl(remoteWirePacket);
					Volatile.Read(in _transferReplies)?.Writer.TryWrite(item);
					break;
				}
				case 8:
				{
					RemoteReverseFileMessage revMsg = RemoteWireProtocol.DecodeReverseFileControl(remoteWirePacket);
					if (revMsg.Type == "clipboard-files-offer")
					{
						try
						{
							ClipboardFilesOffered?.Invoke(revMsg);
						}
						catch
						{
						}
					}
					else if (revMsg.Type == "pull-file-manifest")
					{
						Volatile.Read(in _reverseManifestReplies)?.Writer.TryWrite(revMsg);
					}
					else
					{
						Volatile.Read(in _reverseManifestReplies)?.Writer.TryWrite(revMsg);
						Volatile.Read(in _reverseStreamItems)?.Writer.TryWrite(new ReversePullStreamItem(revMsg, revMsg.TransferId, null));
					}
					break;
				}
				case 9:
				{
					(Guid transferId, FileTransferChunk chunk) = RemoteWireProtocol.DecodeReverseFileChunk(remoteWirePacket);
					Channel<ReversePullStreamItem>? streamCh = Volatile.Read(in _reverseStreamItems);
					if (streamCh == null || !streamCh.Writer.TryWrite(new ReversePullStreamItem(null, transferId, chunk)))
					{
						CryptographicOperations.ZeroMemory(chunk.Payload);
						CryptographicOperations.ZeroMemory(chunk.Sha256);
					}
					break;
				}
				default:
					CryptographicOperations.ZeroMemory(remoteWirePacket.Payload);
					throw new InvalidDataException("收到未知的远程会话数据类型。");
				}
			}
		}
		catch (OperationCanceledException) when (linked.IsCancellationRequested)
		{
		}
		catch (EndOfStreamException)
		{
			disconnectReason = "目标电脑已关闭远程会话。";
		}
		catch (IOException ex3)
		{
			disconnectReason = ex3.Message;
		}
		catch (AuthenticationException ex4)
		{
			disconnectReason = ex4.Message;
		}
		catch (InvalidDataException ex5)
		{
			disconnectReason = ex5.Message;
		}
		catch (Exception ex6)
		{
			disconnectReason = ex6.Message;
		}
		finally
		{
			linked.Cancel();
			Interlocked.Exchange(ref _connectionEnded, 1);
			Volatile.Read(in _transferReplies)?.Writer.TryComplete(new IOException(disconnectReason));
			Volatile.Read(in _reverseManifestReplies)?.Writer.TryComplete(new IOException(disconnectReason));
			Volatile.Read(in _reverseStreamItems)?.Writer.TryComplete(new IOException(disconnectReason));
			try
			{
				await heartbeat;
			}
			catch
			{
			}
			if (!externalToken.IsCancellationRequested)
			{
				try
				{
					Disconnected?.Invoke(disconnectReason);
				}
				catch
				{
				}
			}
		}
	}

	private void SampleBandwidth(int bytes)
	{
		long total = Interlocked.Add(ref _rxBytesWindow, bytes);
		long startTicks = Volatile.Read(in _rxWindowStartTicks);
		double elapsedSec = Stopwatch.GetElapsedTime(startTicks).TotalSeconds;
		if (elapsedSec >= 1.0)
		{
			if (Interlocked.CompareExchange(ref _rxWindowStartTicks, Stopwatch.GetTimestamp(), startTicks) == startTicks)
			{
				long windowBytes = Interlocked.Exchange(ref _rxBytesWindow, 0L);
				double mbps = windowBytes * 8.0 / (elapsedSec * 1_000_000.0);
				Volatile.Write(ref _currentBandwidthMbps, mbps);
			}
		}
		else if (total == 0L)
		{
			Volatile.Write(ref _currentBandwidthMbps, 0.0);
		}
	}

	public Task SwitchScreenAsync(string deviceName, CancellationToken cancellationToken = default)
	{
		return SendInputAsync(new RemoteControlCommand(Session.SessionId, "switch-screen", 0, 0, 0, 0, null, Pressed: false, 0L, deviceName), cancellationToken);
	}

	public Task SetPrivacyShieldAsync(bool enabled, CancellationToken cancellationToken = default)
	{
		return SendInputAsync(new RemoteControlCommand(Session.SessionId, "privacy-shield", 0, 0, 0, 0, null, Pressed: enabled, 0L), cancellationToken);
	}

	public Task SendActionAsync(string actionType, CancellationToken cancellationToken = default)
	{
		return SendInputAsync(new RemoteControlCommand(Session.SessionId, actionType, 0, 0, 0, 0, null, Pressed: false, 0L), cancellationToken);
	}

	private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
	{
		using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromSeconds(2L));
		while (await timer.WaitForNextTickAsync(cancellationToken))
		{
			await SendInputAsync(new RemoteControlCommand(Session.SessionId, "heartbeat", 0, 0, 0, 0, null, Pressed: false, Stopwatch.GetTimestamp()), cancellationToken);
			// 若连续超过 1.2 秒未收到任何下行包，清零带宽读数避免静止画面保留旧峰值
			if (Stopwatch.GetElapsedTime(Volatile.Read(in _rxWindowStartTicks)).TotalSeconds >= 1.5 && Interlocked.Read(in _rxBytesWindow) == 0L)
			{
				Volatile.Write(ref _currentBandwidthMbps, 0.0);
			}
		}
	}

	private async Task WriteSerializedAsync(Func<CancellationToken, Task> write, CancellationToken cancellationToken)
	{
		await _writeGate.WaitAsync(cancellationToken);
		try
		{
			using CancellationTokenSource writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
			writeTimeout.CancelAfter(TimeSpan.FromSeconds(30L));
			try
			{
				await write(writeTimeout.Token);
			}
			catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
			{
				_client.Dispose();
				throw new IOException("网络发送超时，已断开远程连接。");
			}
		}
		finally
		{
			_writeGate.Release();
		}
	}

	private static async Task<RemoteFileTransferMessage> ReadTransferReplyAsync(Channel<RemoteFileTransferMessage> channel, Guid expectedId, TimeSpan timeout, string operation, CancellationToken cancellationToken)
	{
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(timeout);
		try
		{
			RemoteFileTransferMessage remoteFileTransferMessage;
			do
			{
				remoteFileTransferMessage = await channel.Reader.ReadAsync(deadline.Token);
			}
			while (!(remoteFileTransferMessage.TransferId == expectedId) && (!(remoteFileTransferMessage.TransferId == Guid.Empty) || !(remoteFileTransferMessage.Type == "error")));
			return remoteFileTransferMessage;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			throw new IOException(operation + "超时，请确认目标电脑在线并检查可用磁盘空间。");
		}
		catch (ChannelClosedException ex2) when (ex2.InnerException != null)
		{
			throw new IOException(ex2.InnerException.Message, ex2.InnerException);
		}
	}

	private static void EnsureTransferReply(RemoteFileTransferMessage message, Guid transferId, string expectedType)
	{
		if (message.TransferId != Guid.Empty && message.TransferId != transferId)
		{
			throw new InvalidDataException("目标电脑返回的文件传输 ID 不匹配。");
		}
		if (message.Type == "error")
		{
			throw new IOException(message.Message ?? "目标电脑拒绝了文件传输。");
		}
		if (!string.Equals(message.Type, expectedType, StringComparison.Ordinal))
		{
			throw new InvalidDataException("目标电脑返回了意外的文件传输响应。");
		}
	}

	private static async Task WriteHandshakeAsync<T>(Stream stream, T message, CancellationToken cancellationToken)
	{
		byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
		try
		{
			int num = payload.Length;
			if ((num < 2 || num > 16384) ? true : false)
			{
				throw new InvalidDataException("握手数据长度无效。");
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

	private static async Task<T> ReadHandshakeAsync<T>(Stream stream, CancellationToken cancellationToken)
	{
		byte[] header = new byte[4];
		await stream.ReadExactlyAsync(header, cancellationToken);
		int num = BinaryPrimitives.ReadInt32BigEndian(header);
		if ((num < 2 || num > 16384) ? true : false)
		{
			throw new InvalidDataException("握手数据长度无效。");
		}
		byte[] payload = new byte[num];
		try
		{
			await stream.ReadExactlyAsync(payload, cancellationToken);
			T val = JsonSerializer.Deserialize<T>(payload, JsonOptions);
			if (val == null)
			{
				throw new InvalidDataException("握手数据为空。");
			}
			return val;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(payload);
		}
	}

	private static byte[] Decode32(string? base64, string name)
	{
		if (string.IsNullOrWhiteSpace(base64))
		{
			throw new InvalidDataException(name + "缺失。");
		}
		byte[] array;
		try
		{
			array = Convert.FromBase64String(base64);
		}
		catch (FormatException innerException)
		{
			throw new InvalidDataException(name + "格式无效。", innerException);
		}
		if (array.Length == 32)
		{
			return array;
		}
		CryptographicOperations.ZeroMemory(array);
		throw new InvalidDataException(name + "长度无效。");
	}
}
