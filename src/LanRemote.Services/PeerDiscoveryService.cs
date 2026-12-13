using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Models;

namespace LanRemote.Services;

public sealed class PeerDiscoveryService : IAsyncDisposable
{
	private sealed class Beacon
	{
		public int Protocol { get; set; }

		public string? Kind { get; set; }

		public string DeviceId { get; set; } = "";

		public string HostName { get; set; } = "";

		public string Alias { get; set; } = "";

		public string Address { get; set; } = "";

		public int ControlPort { get; set; }

		public string? AppVersion { get; set; }

		public string? MacAddress { get; set; }

		public string? GpuSummary { get; set; }
	}

	private sealed record LocalIpv4Network(IPAddress Address, IPAddress Mask, IPAddress Broadcast);

	public const int DiscoveryPort = 39517;

	public const int ControlPort = 39518;

	private const int MaximumPeerCount = 128;

	private const uint MaximumHostsPerSubnetProbe = 1022u;

	private const int MaximumHostsPerScan = 2048;

	private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(25L);

	private static readonly TimeSpan AdvertiseInterval = TimeSpan.FromSeconds(3L);

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true
	};

	private readonly DeviceIdentity _identity;

	private readonly ConcurrentDictionary<string, PeerDevice> _peers = new ConcurrentDictionary<string, PeerDevice>(StringComparer.OrdinalIgnoreCase);

	private readonly SemaphoreSlim _scanGate = new SemaphoreSlim(1, 1);

	private UdpClient? _udp;

	private CancellationTokenSource? _stop;

	private Task? _receiveTask;

	private Task? _advertiseTask;

	private Task? _expireTask;

	private Task? _scanTask;

	private Task? _rescanTask;

	public string StatusSummary { get; private set; } = "发现服务尚未启动";

	public event Action<PeerDevice>? PeerUpdated;

	public event Action<string>? PeerExpired;

	public event Action<string>? StatusChanged;

	internal event Action<IPAddress>? CrossSubnetPeerHint;

	public PeerDiscoveryService(DeviceIdentity identity)
	{
		_identity = identity;
	}

	public void Start()
	{
		if (_stop != null)
		{
			return;
		}
		try
		{
			_stop = new CancellationTokenSource();
			_udp = new UdpClient(AddressFamily.InterNetwork);
			_udp.EnableBroadcast = true;
			_udp.Client.ExclusiveAddressUse = false;
			_udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, optionValue: true);
			_udp.Client.Bind(new IPEndPoint(IPAddress.Any, 39517));
			_receiveTask = ReceiveLoopAsync(_stop.Token);
			_expireTask = ExpireLoopAsync(_stop.Token);
			UpdateNetworkSummary(GetLocalNetworks());
			_advertiseTask = AdvertiseLoopAsync(_stop.Token);
			_scanTask = ScanAttachedSubnetsAsync(_stop.Token);
			_rescanTask = RescanAsync(_stop.Token);
		}
		catch (Exception ex)
		{
			_udp?.Dispose();
			_udp = null;
			_stop?.Dispose();
			_stop = null;
			StatusSummary = "设备发现不可用：" + ex.Message;
			StatusChanged?.Invoke(StatusSummary);
		}
	}

	public void TriggerScan()
	{
		if (_stop != null)
		{
			Task scanTask = _scanTask;
			if (scanTask == null || scanTask.IsCompleted)
			{
				_scanTask = ScanAttachedSubnetsAsync(_stop.Token);
			}
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_stop != null)
		{
			_stop.Cancel();
			_udp?.Dispose();
			IEnumerable<Task> tasks = new Task[5] { _receiveTask, _advertiseTask, _expireTask, _scanTask, _rescanTask }.Where((Task t) => t != null).Cast<Task>();
			try
			{
				await Task.WhenAll(tasks);
			}
			catch (OperationCanceledException)
			{
			}
			catch (ObjectDisposedException)
			{
			}
			_stop.Dispose();
			_stop = null;
			_udp = null;
		}
	}

	private async Task ReceiveLoopAsync(CancellationToken token)
	{
		UdpClient udp = _udp;
		while (!token.IsCancellationRequested)
		{
			UdpReceiveResult udpReceiveResult;
			try
			{
				udpReceiveResult = await udp.ReceiveAsync(token);
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch (ObjectDisposedException)
			{
				break;
			}
			catch (SocketException) when (token.IsCancellationRequested)
			{
				break;
			}
			catch
			{
				continue;
			}
			int num = udpReceiveResult.Buffer.Length;
			if ((num > 2048 || num == 0) ? true : false)
			{
				continue;
			}
			Beacon beacon;
			try
			{
				beacon = JsonSerializer.Deserialize<Beacon>(udpReceiveResult.Buffer, JsonOptions);
			}
			catch (JsonException)
			{
				continue;
			}
			if (beacon == null || beacon.Protocol != 2 || !Guid.TryParseExact(beacon.DeviceId, "N", out var _) || beacon.DeviceId.Length > 128 || beacon.DeviceId.Any(char.IsControl) || beacon.DeviceId.Equals(_identity.DeviceId, StringComparison.OrdinalIgnoreCase) || beacon.ControlPort != 39518 || !IPAddress.TryParse(beacon.Address, out IPAddress address) || !LanNetworkPolicy.IsPrivateIpv4(address))
			{
				continue;
			}
			IPAddress address2 = udpReceiveResult.RemoteEndPoint.Address;
			if (!LanNetworkPolicy.IsPrivateIpv4(address2))
			{
				continue;
			}
			bool flag = string.Equals(beacon.Kind, "probe", StringComparison.Ordinal);
			bool isCrossSubnet = !LanNetworkPolicy.IsSameLocalSubnet(address2);
			if (isCrossSubnet)
			{
				if (flag || string.IsNullOrEmpty(beacon.Kind) || string.Equals(beacon.Kind, "announce", StringComparison.Ordinal))
				{
					CrossSubnetPeerHint?.Invoke(address2);
					if (!address.Equals(address2))
					{
						CrossSubnetPeerHint?.Invoke(address);
					}
					if (flag)
					{
						await ReplyToProbeAsync(udp, address2, token);
					}
				}
				continue;
			}
			if ((flag || string.IsNullOrEmpty(beacon.Kind) || string.Equals(beacon.Kind, "announce", StringComparison.Ordinal)) && (_peers.ContainsKey(beacon.DeviceId) || _peers.Count < 128))
			{
				IPAddress iPAddress = address2;
				PeerDevice peerDevice = new PeerDevice
				{
					DeviceId = beacon.DeviceId,
					ControlPort = beacon.ControlPort,
					HostName = SafeText(beacon.HostName, 64),
					Alias = SafeText(beacon.Alias, 32),
					Address = iPAddress.ToString(),
					AppVersion = SafeVersionText(beacon.AppVersion),
					MacAddress = WakeOnLanService.TryNormalizeMac(beacon.MacAddress, out string cleanMac) ? cleanMac : null,
					GpuSummary = string.IsNullOrWhiteSpace(beacon.GpuSummary) ? null : SafeText(beacon.GpuSummary, 48),
					LastSeenUtc = DateTime.UtcNow
				};
				_peers[peerDevice.DeviceId] = peerDevice;
				PeerUpdated?.Invoke(peerDevice);
				if (flag)
				{
					await ReplyToProbeAsync(udp, address2, token);
				}
			}
		}
	}

	private async Task AdvertiseLoopAsync(CancellationToken token)
	{
		while (!token.IsCancellationRequested)
		{
			await AdvertiseOnceAsync(token);
			try
			{
				await Task.Delay(AdvertiseInterval, token);
			}
			catch (OperationCanceledException)
			{
				break;
			}
		}
	}

	private async Task AdvertiseOnceAsync(CancellationToken token)
	{
		if (_udp == null || token.IsCancellationRequested)
		{
			return;
		}
		foreach (LocalIpv4Network localNetwork in GetLocalNetworks())
		{
			if (token.IsCancellationRequested)
			{
				return;
			}
			try
			{
				using UdpClient sender = new UdpClient(AddressFamily.InterNetwork);
				sender.EnableBroadcast = true;
				sender.Client.Bind(new IPEndPoint(localNetwork.Address, 0));
				byte[] array = CreateBeacon("announce", localNetwork.Address);
				await sender.SendAsync(array, new IPEndPoint(localNetwork.Broadcast, 39517), token);
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (SocketException)
			{
			}
			catch (ObjectDisposedException)
			{
				return;
			}
		}
	}

	private async Task ReplyToProbeAsync(UdpClient listener, IPAddress sourceAddress, CancellationToken token)
	{
		uint source = ToUInt32(sourceAddress);
		IReadOnlyList<LocalIpv4Network> localNetworks = GetLocalNetworks();
		LocalIpv4Network localIpv4Network = localNetworks.FirstOrDefault((LocalIpv4Network local) =>
		{
			uint num = ToUInt32(local.Mask);
			return (ToUInt32(local.Address) & num) == (source & num);
		}) ?? localNetworks.FirstOrDefault();
		if ((object)localIpv4Network == null)
		{
			return;
		}
		try
		{
			byte[] array = CreateBeacon("announce", localIpv4Network.Address);
			await listener.SendAsync(array, new IPEndPoint(sourceAddress, 39517), token);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
		}
		catch (SocketException)
		{
		}
		catch (ObjectDisposedException)
		{
		}
	}

	private byte[] CreateBeacon(string kind, IPAddress localAddress)
	{
		return JsonSerializer.SerializeToUtf8Bytes(new Beacon
		{
			Protocol = 2,
			Kind = kind,
			DeviceId = _identity.DeviceId,
			HostName = Environment.MachineName,
			Alias = _identity.Alias,
			Address = localAddress.ToString(),
			ControlPort = 39518,
			AppVersion = AppUpdateService.GetCurrentAppVersionString(),
			MacAddress = WakeOnLanService.GetLocalPrimaryMacAddress(),
			GpuSummary = GpuAdapterDetector.DetectPrimaryGpu()?.Description
		});
	}

	private static string SafeVersionText(string? value)
	{
		return AppUpdateService.TryParseNormalizedVersion(value, out Version? parsed) && parsed != null
			? parsed.ToString(4)
			: "";
	}

	private async Task ScanAttachedSubnetsAsync(CancellationToken token)
	{
		UdpClient udp = _udp;
		bool flag = udp == null;
		if (!flag)
		{
			flag = !(await _scanGate.WaitAsync(0, token));
		}
		if (flag)
		{
			return;
		}
		try
		{
			await AdvertiseOnceAsync(token);
			LocalIpv4Network[] networks = (from @group in GetLocalNetworks().GroupBy((LocalIpv4Network network) => GetSubnet(network.Address, network.Mask), StringComparer.Ordinal)
				select @group.First()).ToArray();
			int sent = 0;
			LocalIpv4Network[] array = networks;
			foreach (LocalIpv4Network localIpv4Network in array)
			{
				if (token.IsCancellationRequested)
				{
					return;
				}
				uint num2 = ToUInt32(localIpv4Network.Address) & ToUInt32(localIpv4Network.Mask);
				uint broadcastAddress = ToUInt32(localIpv4Network.Broadcast);
				if (broadcastAddress <= num2 + 1 || broadcastAddress - num2 - 1 > 1022)
				{
					continue;
				}
				byte[] bytes = CreateBeacon("probe", localIpv4Network.Address);
				try
				{
					uint localAddress = ToUInt32(localIpv4Network.Address);
					for (uint address = num2 + 1; address < broadcastAddress; address++)
					{
						if (token.IsCancellationRequested)
						{
							return;
						}
						if (sent >= 2048)
						{
							break;
						}
						if (address != localAddress)
						{
							await udp.SendAsync(bytes, new IPEndPoint(ToIPAddress(address), 39517), token);
							int num3 = sent + 1;
							sent = num3;
							if (num3 % 8 == 0)
							{
								await Task.Delay(TimeSpan.FromMilliseconds(10L), token);
							}
						}
					}
				}
				catch (OperationCanceledException)
				{
					return;
				}
				catch (SocketException)
				{
				}
				finally
				{
					CryptographicOperations.ZeroMemory(bytes);
				}
			}
			UpdateNetworkSummary(networks);
		}
		catch (OperationCanceledException)
		{
		}
		catch (ObjectDisposedException)
		{
		}
		finally
		{
			_scanGate.Release();
		}
	}

	private void UpdateNetworkSummary(IReadOnlyList<LocalIpv4Network> networks)
	{
		string[] array = networks.Select((LocalIpv4Network network) => GetSubnet(network.Address, network.Mask)).Distinct(StringComparer.Ordinal).Take(4)
			.ToArray();
		StatusSummary = ((array.Length != 0) ? ("自动发现 · " + string.Join("、", array) + " · 同网段与跨网段") : "未检测到可扫描的局域网 IPv4 网卡");
		StatusChanged?.Invoke(StatusSummary);
	}

	private async Task RescanAsync(CancellationToken token)
	{
		using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromSeconds(15L));
		while (await timer.WaitForNextTickAsync(token))
		{
			await ScanAttachedSubnetsAsync(token);
		}
	}

	private async Task ExpireLoopAsync(CancellationToken token)
	{
		while (!token.IsCancellationRequested)
		{
			DateTime dateTime = DateTime.UtcNow - PeerTimeout;
			foreach (KeyValuePair<string, PeerDevice> peer in _peers)
			{
				if (peer.Value.LastSeenUtc < dateTime && _peers.TryRemove(peer.Key, out PeerDevice _))
				{
					PeerExpired?.Invoke(peer.Key);
				}
			}
			try
			{
				await Task.Delay(TimeSpan.FromSeconds(2L), token);
			}
			catch (OperationCanceledException)
			{
				break;
			}
		}
	}

	private static IReadOnlyList<LocalIpv4Network> GetLocalNetworks()
	{
		List<LocalIpv4Network> list = new List<LocalIpv4Network>();
		NetworkInterface[] allNetworkInterfaces = NetworkInterface.GetAllNetworkInterfaces();
		foreach (NetworkInterface networkInterface in allNetworkInterfaces)
		{
			if (networkInterface.OperationalStatus != OperationalStatus.Up || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
			{
				continue;
			}
			try
			{
				foreach (UnicastIPAddressInformation unicastAddress in networkInterface.GetIPProperties().UnicastAddresses)
				{
					if (unicastAddress.Address.AddressFamily == AddressFamily.InterNetwork && LanNetworkPolicy.IsPrivateIpv4(unicastAddress.Address) && unicastAddress.IPv4Mask != null)
					{
						byte[] addressBytes = unicastAddress.Address.GetAddressBytes();
						byte[] addressBytes2 = unicastAddress.IPv4Mask.GetAddressBytes();
						byte[] array = new byte[4];
						for (int j = 0; j < 4; j++)
						{
							array[j] = (byte)(addressBytes[j] | (addressBytes2[j] ^ 0xFF));
						}
						LocalIpv4Network network = new LocalIpv4Network(unicastAddress.Address, unicastAddress.IPv4Mask, new IPAddress(array));
						if (!list.Any((LocalIpv4Network existing) => existing.Address.Equals(network.Address) && existing.Mask.Equals(network.Mask)))
						{
							list.Add(network);
						}
					}
				}
			}
			catch (NetworkInformationException)
			{
			}
		}
		return list;
	}

	private static string GetSubnet(IPAddress address, IPAddress mask)
	{
		byte[] addressBytes = address.GetAddressBytes();
		byte[] addressBytes2 = mask.GetAddressBytes();
		for (int i = 0; i < addressBytes.Length; i++)
		{
			addressBytes[i] &= addressBytes2[i];
		}
		return $"{new IPAddress(addressBytes)}/{CountMaskBits(addressBytes2)}";
	}

	private static int CountMaskBits(byte[] mask)
	{
		int num = 0;
		foreach (byte value in mask)
		{
			num += BitOperations.PopCount(value);
		}
		return num;
	}

	private static uint ToUInt32(IPAddress address)
	{
		byte[] addressBytes = address.GetAddressBytes();
		return (uint)((addressBytes[0] << 24) | (addressBytes[1] << 16) | (addressBytes[2] << 8) | addressBytes[3]);
	}

	private static IPAddress ToIPAddress(uint value)
	{
		return new IPAddress(new byte[4]
		{
			(byte)(value >> 24),
			(byte)(value >> 16),
			(byte)(value >> 8),
			(byte)value
		});
	}

	private static string SafeText(string? value, int maxLength)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return "未命名设备";
		}
		string text = new string(value.Where((char c) => !char.IsControl(c)).Take(maxLength).ToArray()).Trim();
		if (text.Length != 0)
		{
			return text;
		}
		return "未命名设备";
	}
}
