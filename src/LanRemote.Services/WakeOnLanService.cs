using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace LanRemote.Services;

/// <summary>
/// 局域网 Wake-on-LAN (WOL) 远程唤醒与物理 MAC 地址探测服务。
/// </summary>
internal static class WakeOnLanService
{
	private static readonly Lazy<string?> LocalPrimaryMac = new Lazy<string?>(DetectLocalPrimaryMacAddress);

	/// <summary>
	/// 获取本机首选活跃私网物理网卡 MAC（格式 AA:BB:CC:DD:EE:FF）。
	/// </summary>
	public static string? GetLocalPrimaryMacAddress()
	{
		return LocalPrimaryMac.Value;
	}

	private static string? DetectLocalPrimaryMacAddress()
	{
		try
		{
			NetworkInterface? candidate = NetworkInterface.GetAllNetworkInterfaces()
				.Where(n => n.OperationalStatus == OperationalStatus.Up
					&& n.NetworkInterfaceType != NetworkInterfaceType.Loopback
					&& n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
				.OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
				.ThenByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
				.FirstOrDefault(n =>
				{
					byte[] bytes = n.GetPhysicalAddress().GetAddressBytes();
					return bytes.Length == 6 && n.GetIPProperties().UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork && LanNetworkPolicy.IsPrivateIpv4(u.Address));
				});

			if (candidate == null)
			{
				return null;
			}
			byte[] mac = candidate.GetPhysicalAddress().GetAddressBytes();
			return string.Join(":", mac.Select(b => b.ToString("X2")));
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// 校验并规范化 MAC 地址为 AA:BB:CC:DD:EE:FF 格式。
	/// </summary>
	public static bool TryNormalizeMac(string? input, out string normalized)
	{
		normalized = string.Empty;
		if (string.IsNullOrWhiteSpace(input))
		{
			return false;
		}
		Span<char> hex = stackalloc char[12];
		int count = 0;
		foreach (char c in input)
		{
			if (c == ':' || c == '-' || c == '.' || char.IsWhiteSpace(c))
			{
				continue;
			}
			if (!Uri.IsHexDigit(c) || count >= 12)
			{
				return false;
			}
			hex[count++] = char.ToUpperInvariant(c);
		}
		if (count != 12)
		{
			return false;
		}
		normalized = $"{hex[0]}{hex[1]}:{hex[2]}{hex[3]}:{hex[4]}{hex[5]}:{hex[6]}{hex[7]}:{hex[8]}{hex[9]}:{hex[10]}{hex[11]}";
		return true;
	}

	/// <summary>
	/// 构造标准 102 字节 Wake-on-LAN 魔术包（6 字节 0xFF + 16 次重复 6 字节 MAC）。
	/// </summary>
	public static byte[] BuildMagicPacket(string macAddress)
	{
		if (!TryNormalizeMac(macAddress, out string normalized))
		{
			throw new FormatException("MAC 地址格式无效。");
		}
		byte[] macBytes = Convert.FromHexString(normalized.Replace(":", "", StringComparison.Ordinal));
		byte[] packet = new byte[6 + 16 * 6];
		for (int i = 0; i < 6; i++)
		{
			packet[i] = 0xFF;
		}
		for (int i = 0; i < 16; i++)
		{
			Buffer.BlockCopy(macBytes, 0, packet, 6 + i * 6, 6);
		}
		return packet;
	}

	/// <summary>
	/// 向局域网全网及已知设备所在子网广播发送 WOL 魔术包。
	/// </summary>
	public static async Task<int> SendWakePacketAsync(string macAddress, string? lastKnownAddress = null)
	{
		byte[] magic = BuildMagicPacket(macAddress);
		HashSet<IPAddress> targets = new HashSet<IPAddress>
		{
			IPAddress.Broadcast
		};

		if (!string.IsNullOrWhiteSpace(lastKnownAddress) && IPAddress.TryParse(lastKnownAddress, out IPAddress? ip) && LanNetworkPolicy.IsPrivateIpv4(ip))
		{
			byte[] b = ip.GetAddressBytes();
			targets.Add(new IPAddress(new byte[] { b[0], b[1], b[2], 255 }));
		}

		List<IPAddress> bindLocals = new List<IPAddress>();
		try
		{
			foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
			{
				if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
				{
					continue;
				}
				foreach (UnicastIPAddressInformation uni in nic.GetIPProperties().UnicastAddresses)
				{
					if (uni.Address.AddressFamily == AddressFamily.InterNetwork && LanNetworkPolicy.IsPrivateIpv4(uni.Address))
					{
						bindLocals.Add(uni.Address);
						byte[] addrBytes = uni.Address.GetAddressBytes();
						byte[] maskBytes = uni.IPv4Mask?.GetAddressBytes() ?? new byte[] { 255, 255, 255, 0 };
						if (maskBytes.Length == 4)
						{
							targets.Add(new IPAddress(new byte[]
							{
								(byte)(addrBytes[0] | ~maskBytes[0]),
								(byte)(addrBytes[1] | ~maskBytes[1]),
								(byte)(addrBytes[2] | ~maskBytes[2]),
								(byte)(addrBytes[3] | ~maskBytes[3])
							}));
						}
					}
				}
			}
		}
		catch
		{
		}

		int sentPackets = 0;
		int[] ports = new[] { 9, 7 };
		foreach (IPAddress target in targets)
		{
			foreach (int port in ports)
			{
				try
				{
					using UdpClient client = new UdpClient(AddressFamily.InterNetwork);
					client.EnableBroadcast = true;
					await client.SendAsync(magic, magic.Length, new IPEndPoint(target, port)).ConfigureAwait(false);
					sentPackets++;
				}
				catch
				{
				}
			}
		}

		foreach (IPAddress local in bindLocals)
		{
			try
			{
				using UdpClient client = new UdpClient(new IPEndPoint(local, 0));
				client.EnableBroadcast = true;
				await client.SendAsync(magic, magic.Length, new IPEndPoint(IPAddress.Broadcast, 9)).ConfigureAwait(false);
				sentPackets++;
			}
			catch
			{
			}
		}

		return sentPackets;
	}
}
