using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LanRemote.Services;

internal static class LanNetworkPolicy
{
	public static bool IsSameLocalSubnet(IPAddress address)
	{
		return CreateAttachedSubnetPredicate()(address);
	}

	/// <summary>
	/// 对本机当前启用网卡的子网掩码拍摄一次轻量快照，避免批量扫描数千个 IP 时重复枚举网卡。
	/// </summary>
	internal static Func<IPAddress, bool> CreateAttachedSubnetPredicate()
	{
		List<(uint Network, uint Mask)> attached = new List<(uint, uint)>();
		try
		{
			foreach (NetworkInterface networkInterface in NetworkInterface.GetAllNetworkInterfaces())
			{
				if (networkInterface.OperationalStatus != OperationalStatus.Up || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
				{
					continue;
				}
				try
				{
					foreach (UnicastIPAddressInformation unicastAddress in networkInterface.GetIPProperties().UnicastAddresses)
					{
						if (unicastAddress.Address.AddressFamily != AddressFamily.InterNetwork || unicastAddress.IPv4Mask == null || !IsPrivateIpv4(unicastAddress.Address))
						{
							continue;
						}
						uint ip = ReadNetworkOrderUInt32(unicastAddress.Address);
						uint mask = ReadNetworkOrderUInt32(unicastAddress.IPv4Mask);
						attached.Add((ip & mask, mask));
					}
				}
				catch (NetworkInformationException)
				{
				}
			}
		}
		catch (NetworkInformationException)
		{
		}

		if (attached.Count == 0)
		{
			return static _ => false;
		}

		(uint Network, uint Mask)[] snapshot = attached.ToArray();
		return (IPAddress address) =>
		{
			if (address.IsIPv4MappedToIPv6)
			{
				address = address.MapToIPv4();
			}
			if (address.AddressFamily != AddressFamily.InterNetwork || !IsPrivateIpv4(address))
			{
				return false;
			}
			uint target = ReadNetworkOrderUInt32(address);
			for (int i = 0; i < snapshot.Length; i++)
			{
				if ((target & snapshot[i].Mask) == snapshot[i].Network)
				{
					return true;
				}
			}
			return false;
		};
	}

	private static uint ReadNetworkOrderUInt32(IPAddress address)
	{
		Span<byte> bytes = stackalloc byte[4];
		if (!address.TryWriteBytes(bytes, out int written) || written != 4)
		{
			return 0;
		}
		return (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
	}

	/// <summary>
	/// 判断 IPv4 地址是否属于可信任的本地私有网络范围（RFC 1918 私网，以及本机存在对应虚拟组网网卡时的 100.64.0.0/10）。
	/// </summary>
	internal static bool IsPrivateIpv4(IPAddress address)
	{
		if (address.IsIPv4MappedToIPv6)
		{
			address = address.MapToIPv4();
		}
		if (address.AddressFamily != AddressFamily.InterNetwork)
		{
			return false;
		}
		if (IsRfc1918PrivateIpv4(address))
		{
			return true;
		}
		// 仅当本机主动挂载了 100.64.0.0/10（如 Tailscale 等虚拟局域网接口）时，放行同虚拟大网段地址
		return IsCarrierGradeNatRange(address) && HasLocalCgnatAdapter();
	}

	internal static bool IsRfc1918PrivateIpv4(IPAddress address)
	{
		if (address.AddressFamily != AddressFamily.InterNetwork)
		{
			return false;
		}
		byte[] bytes = address.GetAddressBytes();
		if (bytes[0] == 10)
		{
			return true;
		}
		if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
		{
			return true;
		}
		return bytes[0] == 192 && bytes[1] == 168;
	}

	internal static bool IsCarrierGradeNatRange(IPAddress address)
	{
		if (address.AddressFamily != AddressFamily.InterNetwork)
		{
			return false;
		}
		byte[] bytes = address.GetAddressBytes();
		return bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127;
	}

	private static bool HasLocalCgnatAdapter()
	{
		try
		{
			foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
			{
				if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
				{
					continue;
				}
				foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
				{
					if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && IsCarrierGradeNatRange(unicast.Address))
					{
						return true;
					}
				}
			}
		}
		catch (NetworkInformationException)
		{
		}
		return false;
	}
}
