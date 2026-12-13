using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LanRemote.Services;

/// <summary>
/// 跨网段自动探测计划：按命中率分为直连优先主机、拓扑线索网段与常见多路由网段三层。
/// </summary>
internal sealed record RoutedScanPlan(
	IPAddress[] PriorityHosts,
	IPAddress[] TopologySubnetHosts,
	IPAddress[] CommonSubnetHosts,
	int SubnetCount,
	string Summary);

/// <summary>
/// 跨网段多线索自动发现引擎。
/// 结合系统路由表、ARP 邻居表、活跃 TCP 连接、网卡 DNS/DHCP/网关、多跳路由追踪、NAT-PMP 以及常见多路由器网段推导，
/// 自动发现跨网段设备而无需手工填写 IP。
/// </summary>
internal static class GatewayDiscovery
{
	private const int MaxTopologySubnets = 14;
	private const int MaxCommonSubnets = 16;

	private static readonly IPAddress TraceDestination = new IPAddress(new byte[] { 192, 0, 2, 1 });
	private static readonly IPAddress TracePrivate10 = new IPAddress(new byte[] { 10, 255, 255, 254 });
	private static readonly IPAddress TracePrivate172 = new IPAddress(new byte[] { 172, 31, 255, 254 });
	private static readonly IPAddress TracePrivate192 = new IPAddress(new byte[] { 192, 168, 255, 254 });

	// 常见家用/办公主副路由、Mesh、光猫、三层 VLAN 默认 /24 网段（前三字节）
	private static readonly byte[][] CommonPrivatePrefixes =
	[
		[192, 168, 0],
		[192, 168, 1],
		[192, 168, 2],
		[192, 168, 3],
		[192, 168, 4],
		[192, 168, 5],
		[192, 168, 8],
		[192, 168, 10],
		[192, 168, 11],
		[192, 168, 12],
		[192, 168, 20],
		[192, 168, 31],
		[192, 168, 50],
		[192, 168, 68],
		[192, 168, 88],
		[192, 168, 99],
		[192, 168, 100],
		[192, 168, 101],
		[192, 168, 110],
		[192, 168, 123],
		[192, 168, 124],
		[192, 168, 168],
		[192, 168, 199],
		[192, 168, 254],
		[10, 0, 0],
		[10, 0, 1],
		[10, 0, 2],
		[172, 16, 0],
		[172, 16, 1]
	];

	// 按常见 PC DHCP/静态地址分布优化的主机号扫描顺序，确保先扫最高概率主机位
	private static readonly byte[] HostScanOrder = BuildHostScanOrder();

	public static async Task<IPAddress[]> GetRoutedCandidatesAsync(CancellationToken stop)
	{
		RoutedScanPlan plan = await BuildRoutedScanPlanAsync(null, includeCommonSubnets: true, stop).ConfigureAwait(false);
		return plan.PriorityHosts
			.Concat(plan.TopologySubnetHosts)
			.Concat(plan.CommonSubnetHosts)
			.Distinct()
			.ToArray();
	}

	/// <summary>
	/// 构建分级跨网段扫描计划。
	/// </summary>
	public static async Task<RoutedScanPlan> BuildRoutedScanPlanAsync(
		IEnumerable<IPAddress>? knownRemoteHosts,
		bool includeCommonSubnets,
		CancellationToken stop)
	{
		List<IPAddress> localAddresses = CollectLocalPrivateAddresses();
		HashSet<IPAddress> localAddressSet = new HashSet<IPAddress>(localAddresses);
		Func<IPAddress, bool> isAttached = LanNetworkPolicy.CreateAttachedSubnetPredicate();

		List<IPAddress> priorityHosts = new List<IPAddress>();
		HashSet<IPAddress> prioritySet = new HashSet<IPAddress>();
		List<string> topologyPrefixes = new List<string>();
		HashSet<string> topologyPrefixSet = new HashSet<string>(StringComparer.Ordinal);

		void AddPriorityHost(IPAddress? ip)
		{
			if (ip == null)
			{
				return;
			}
			if (ip.IsIPv4MappedToIPv6)
			{
				ip = ip.MapToIPv4();
			}
			if (!LanNetworkPolicy.IsPrivateIpv4(ip) || localAddressSet.Contains(ip) || isAttached(ip))
			{
				return;
			}
			byte[] bytes = ip.GetAddressBytes();
			if (bytes[3] == 0 || bytes[3] == 255)
			{
				return;
			}
			if (prioritySet.Add(ip))
			{
				priorityHosts.Add(ip);
			}
		}

		void AddTopologyPrefix(byte b0, byte b1, byte b2, bool includeAdjacentSiblings = false)
		{
			string key = ToPrefixKey(b0, b1, b2);
			if (topologyPrefixSet.Count < MaxTopologySubnets && !IsPrefixFullyAttached(b0, b1, b2, isAttached) && topologyPrefixSet.Add(key))
			{
				topologyPrefixes.Add(key);
			}
			if (includeAdjacentSiblings && topologyPrefixSet.Count < MaxTopologySubnets)
			{
				AddSiblingPrefixes(b0, b1, b2, topologyPrefixes, topologyPrefixSet, maxAdditions: 4, isAttached);
			}
		}

		void AddTopologyHintAddress(IPAddress? ip, bool includeAdjacentSiblings = false)
		{
			if (ip == null)
			{
				return;
			}
			if (ip.IsIPv4MappedToIPv6)
			{
				ip = ip.MapToIPv4();
			}
			if (!LanNetworkPolicy.IsPrivateIpv4(ip))
			{
				return;
			}
			byte[] b = ip.GetAddressBytes();
			AddTopologyPrefix(b[0], b[1], b[2], includeAdjacentSiblings);
		}

		// 1. 历史已发现/已配对远端地址（最高优先）
		if (knownRemoteHosts != null)
		{
			foreach (IPAddress known in knownRemoteHosts)
			{
				AddPriorityHost(known);
				AddTopologyHintAddress(known, includeAdjacentSiblings: false);
			}
		}

		// 2. 活跃 TCP 连接与 Windows ARP 邻居缓存中的跨网段私有主机
		foreach (IPAddress activeIp in QueryActiveTcpPrivateRemotes())
		{
			AddPriorityHost(activeIp);
			AddTopologyHintAddress(activeIp, includeAdjacentSiblings: false);
		}
		foreach (IPAddress neighborIp in QueryArpTablePrivateAddresses())
		{
			AddPriorityHost(neighborIp);
			AddTopologyHintAddress(neighborIp, includeAdjacentSiblings: false);
		}

		// 3. Windows 路由表中的跨网段前缀与下一跳
		foreach (var routeHint in QueryRoutingTableHints())
		{
			if (routeHint.SingleHost != null)
			{
				AddPriorityHost(routeHint.SingleHost);
			}
			AddTopologyPrefix(routeHint.Prefix0, routeHint.Prefix1, routeHint.Prefix2, includeAdjacentSiblings: false);
		}

		// 4. 网卡 DNS / DHCP / WINS / 网关线索
		foreach (IPAddress infraHint in CollectInterfaceInfrastructureHints())
		{
			AddTopologyHintAddress(infraHint, includeAdjacentSiblings: true);
		}

		// 5. 并发执行 NAT-PMP 网关询问与多跳路由追踪（TTL 1..5）
		Task<IPAddress?[]> gatewayAndTraceTask = DiscoverGatewayAndTraceHopsAsync(stop);
		IPAddress?[] traceAndNatHints = await gatewayAndTraceTask.ConfigureAwait(false);
		foreach (IPAddress? hint in traceAndNatHints)
		{
			AddTopologyHintAddress(hint, includeAdjacentSiblings: true);
		}

		// 6. 本机现有私网网卡的兄弟相邻 C 段（典型跨楼层/多路由 C±1, C±2）
		foreach (IPAddress local in localAddresses)
		{
			byte[] b = local.GetAddressBytes();
			AddSiblingPrefixes(b[0], b[1], b[2], topologyPrefixes, topologyPrefixSet, maxAdditions: 6, isAttached);
		}

		// 7. 常见多路由/VLAN 默认网段兜底池
		List<string> commonPrefixes = new List<string>();
		if (includeCommonSubnets)
		{
			HashSet<string> commonSet = new HashSet<string>(topologyPrefixSet, StringComparer.Ordinal);
			foreach (byte[] p in CommonPrivatePrefixes)
			{
				if (commonPrefixes.Count >= MaxCommonSubnets)
				{
					break;
				}
				string key = ToPrefixKey(p[0], p[1], p[2]);
				if (!IsPrefixFullyAttached(p[0], p[1], p[2], isAttached) && commonSet.Add(key))
				{
					commonPrefixes.Add(key);
				}
			}
		}

		IPAddress[] topologyHosts = InterleaveSubnetHosts(topologyPrefixes, prioritySet, isAttached);
		IPAddress[] commonHosts = InterleaveSubnetHosts(commonPrefixes, prioritySet, isAttached);
		int totalSubnets = topologyPrefixes.Count + commonPrefixes.Count;
		string summary = totalSubnets > 0
			? $"已自动覆盖 {totalSubnets} 个跨网段候选区间（拓扑线索 {topologyPrefixes.Count} 个）"
			: "未发现可扫描的跨网段区间";

		return new RoutedScanPlan(priorityHosts.ToArray(), topologyHosts, commonHosts, totalSubnets, summary);
	}

	internal static IPAddress[] ExpandPrivateSubnets(IEnumerable<IPAddress?> hints, Func<IPAddress, bool> isAttached)
	{
		List<string> prefixes = hints
			.Where(ip => ip != null && LanNetworkPolicy.IsPrivateIpv4(ip) && !isAttached(ip))
			.Select(ip =>
			{
				byte[] b = ip!.GetAddressBytes();
				return ToPrefixKey(b[0], b[1], b[2]);
			})
			.Distinct(StringComparer.Ordinal)
			.Take(MaxTopologySubnets)
			.ToList();

		return InterleaveSubnetHosts(prefixes, null, isAttached);
	}

	/// <summary>
	/// 跨网段按“主机优先级切片”交错排列，避免某个空网段拖慢后面有设备的网段被发现。
	/// </summary>
	internal static IPAddress[] InterleaveSubnetHosts(
		IReadOnlyList<string> prefixKeys,
		IReadOnlySet<IPAddress>? skipAddresses,
		Func<IPAddress, bool> isAttached)
	{
		if (prefixKeys.Count == 0)
		{
			return Array.Empty<IPAddress>();
		}

		byte[][] parsedPrefixes = prefixKeys.Select(Convert.FromHexString).ToArray();
		List<IPAddress> result = new List<IPAddress>(parsedPrefixes.Length * HostScanOrder.Length);
		for (int hostIdx = 0; hostIdx < HostScanOrder.Length; hostIdx++)
		{
			byte host = HostScanOrder[hostIdx];
			for (int netIdx = 0; netIdx < parsedPrefixes.Length; netIdx++)
			{
				byte[] p = parsedPrefixes[netIdx];
				InlineArray4<byte> buf = default;
				buf[0] = p[0];
				buf[1] = p[1];
				buf[2] = p[2];
				buf[3] = host;
				IPAddress candidate = new IPAddress(buf);
				if ((skipAddresses == null || !skipAddresses.Contains(candidate)) && !isAttached(candidate))
				{
					result.Add(candidate);
				}
			}
		}
		return result.ToArray();
	}

	private static byte[] BuildHostScanOrder()
	{
		List<byte> order = new List<byte>(254);
		// 第一梯队：常见 DHCP 起始段 (.100~.150) 与固定分配前段 (.2~.50)
		for (int h = 100; h <= 150; h++) order.Add((byte)h);
		for (int h = 2; h <= 50; h++) order.Add((byte)h);
		// 第二梯队：常规静态/后续 DHCP (.51~.99, .151~.253)
		for (int h = 51; h <= 99; h++) order.Add((byte)h);
		for (int h = 151; h <= 253; h++) order.Add((byte)h);
		// 第三梯队：通常为网关保留位 (.1, .254)
		order.Add(1);
		order.Add(254);
		return order.ToArray();
	}

	private static void AddSiblingPrefixes(
		byte b0,
		byte b1,
		byte b2,
		List<string> prefixes,
		HashSet<string> prefixSet,
		int maxAdditions,
		Func<IPAddress, bool> isAttached)
	{
		int added = 0;
		// 常见相邻 C 段偏移：-1, +1, -2, +2, 0, 1
		int[] offsets = [-1, 1, -2, 2];
		foreach (int delta in offsets)
		{
			if (added >= maxAdditions || prefixSet.Count >= MaxTopologySubnets)
			{
				break;
			}
			int c = b2 + delta;
			if (c >= 0 && c <= 255)
			{
				byte cb = (byte)c;
				if (!IsPrefixFullyAttached(b0, b1, cb, isAttached))
				{
					string key = ToPrefixKey(b0, b1, cb);
					if (prefixSet.Add(key))
					{
						prefixes.Add(key);
						added++;
					}
				}
			}
		}

		// 若同一 A/B 段下存在基础 .0 / .1 段且尚未覆盖，优先补充（主路由器大概率在 .0 或 .1）
		foreach (byte baseC in new byte[] { 0, 1, 2 })
		{
			if (added >= maxAdditions || prefixSet.Count >= MaxTopologySubnets)
			{
				break;
			}
			if (!IsPrefixFullyAttached(b0, b1, baseC, isAttached))
			{
				string key = ToPrefixKey(b0, b1, baseC);
				if (prefixSet.Add(key))
				{
					prefixes.Add(key);
					added++;
				}
			}
		}
	}

	private static bool IsPrefixFullyAttached(byte b0, byte b1, byte b2, Func<IPAddress, bool> isAttached)
	{
		// 检测该 /24 的代表主机是否均在本机直连子网中（用于跳过纯本地 /24，保留 /25 等子网）
		IPAddress sample1 = new IPAddress(new byte[] { b0, b1, b2, 2 });
		IPAddress sample2 = new IPAddress(new byte[] { b0, b1, b2, 200 });
		return isAttached(sample1) && isAttached(sample2);
	}

	private static string ToPrefixKey(byte b0, byte b1, byte b2)
	{
		Span<byte> buf = stackalloc byte[3] { b0, b1, b2 };
		return Convert.ToHexString(buf);
	}

	private static List<IPAddress> CollectLocalPrivateAddresses()
	{
		List<IPAddress> result = new List<IPAddress>();
		try
		{
			foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
			{
				if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
				{
					continue;
				}
				try
				{
					foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
					{
						if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && LanNetworkPolicy.IsPrivateIpv4(unicast.Address))
						{
							result.Add(unicast.Address);
						}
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
		return result;
	}

	private static List<IPAddress> CollectInterfaceInfrastructureHints()
	{
		List<IPAddress> hints = new List<IPAddress>();
		try
		{
			foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
			{
				if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
				{
					continue;
				}
				try
				{
					IPInterfaceProperties props = adapter.GetIPProperties();
					foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
					{
						if (LanNetworkPolicy.IsPrivateIpv4(gw.Address))
						{
							hints.Add(gw.Address);
						}
					}
					foreach (IPAddress dns in props.DnsAddresses)
					{
						if (LanNetworkPolicy.IsPrivateIpv4(dns))
						{
							hints.Add(dns);
						}
					}
					foreach (IPAddress dhcp in props.DhcpServerAddresses)
					{
						if (LanNetworkPolicy.IsPrivateIpv4(dhcp))
						{
							hints.Add(dhcp);
						}
					}
					foreach (IPAddress wins in props.WinsServersAddresses)
					{
						if (LanNetworkPolicy.IsPrivateIpv4(wins))
						{
							hints.Add(wins);
						}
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
		return hints;
	}

	private static async Task<IPAddress?[]> DiscoverGatewayAndTraceHopsAsync(CancellationToken stop)
	{
		(IPAddress Local, IPAddress Gateway)[] gateways = (from adapter in NetworkInterface.GetAllNetworkInterfaces()
			where adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback
			select adapter).SelectMany(FindGateways).Distinct().Take(8)
			.ToArray();

		List<Task<IPAddress?>> tasks = new List<Task<IPAddress?>>();
		foreach ((IPAddress local, IPAddress gateway) in gateways)
		{
			tasks.Add(QueryGatewayAsync(local, gateway, stop));
		}

		// 如果存在默认网关，并发探测 TTL 1..5 的多跳路由器私有接口
		if (gateways.Length > 0)
		{
			IPAddress[] targets = [TraceDestination, TracePrivate10, TracePrivate172, TracePrivate192];
			foreach (IPAddress target in targets)
			{
				for (int ttl = 1; ttl <= 5; ttl++)
				{
					int hopTtl = ttl;
					tasks.Add(TraceHopAsync(target, hopTtl, stop));
				}
			}
		}

		if (tasks.Count == 0)
		{
			return Array.Empty<IPAddress?>();
		}

		return await Task.WhenAll(tasks).ConfigureAwait(false);
	}

	private static (IPAddress Local, IPAddress Gateway)[] FindGateways(NetworkInterface adapter)
	{
		try
		{
			IPInterfaceProperties properties = adapter.GetIPProperties();
			return (from gateway in properties.GatewayAddresses
				where LanNetworkPolicy.IsPrivateIpv4(gateway.Address)
				from local in properties.UnicastAddresses
				where LanNetworkPolicy.IsPrivateIpv4(local.Address)
				select (local.Address, gateway.Address)).ToArray();
		}
		catch (NetworkInformationException)
		{
			return Array.Empty<(IPAddress, IPAddress)>();
		}
	}

	private static async Task<IPAddress?> TraceHopAsync(IPAddress destination, int ttl, CancellationToken stop)
	{
		using CancellationTokenSource hopTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
		hopTimeout.CancelAfter(500);
		try
		{
			using Ping ping = new Ping();
			PingReply reply = await ping.SendPingAsync(
				destination,
				TimeSpan.FromMilliseconds(450),
				new byte[8],
				new PingOptions(ttl, dontFragment: false),
				hopTimeout.Token).ConfigureAwait(false);
			if ((reply.Status == IPStatus.TtlExpired || reply.Status == IPStatus.Success) &&
				reply.Address != null &&
				LanNetworkPolicy.IsPrivateIpv4(reply.Address))
			{
				return reply.Address;
			}
			return null;
		}
		catch (PingException)
		{
			return null;
		}
		catch (OperationCanceledException)
		{
			return null;
		}
	}

	private static async Task<IPAddress?> QueryGatewayAsync(IPAddress local, IPAddress gateway, CancellationToken stop)
	{
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
		timeout.CancelAfter(TimeSpan.FromMilliseconds(450L));
		try
		{
			using UdpClient udp = new UdpClient(new IPEndPoint(local, 0));
			udp.Connect(gateway, 5351);
			await udp.SendAsync(new byte[2], timeout.Token).ConfigureAwait(false);
			byte[] buffer = (await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false)).Buffer;
			return (buffer != null && buffer.Length == 12 && buffer[0] == 0 && buffer[1] == 128 && buffer[2] == 0 && buffer[3] == 0)
				? new IPAddress(buffer.AsSpan(8))
				: null;
		}
		catch (SocketException)
		{
			return null;
		}
		catch (OperationCanceledException) when (!stop.IsCancellationRequested)
		{
			return null;
		}
	}

	private static List<IPAddress> QueryActiveTcpPrivateRemotes()
	{
		List<IPAddress> list = new List<IPAddress>();
		try
		{
			foreach (TcpConnectionInformation conn in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
			{
				IPAddress remote = conn.RemoteEndPoint.Address;
				if (LanNetworkPolicy.IsPrivateIpv4(remote))
				{
					list.Add(remote);
				}
			}
		}
		catch (NetworkInformationException)
		{
		}
		return list;
	}

	#region Windows IP Helper P/Invoke（系统路由表 & ARP 邻居表）

	internal sealed record RouteHint(byte Prefix0, byte Prefix1, byte Prefix2, IPAddress? SingleHost);

	[StructLayout(LayoutKind.Sequential)]
	private struct MibIpForwardRow
	{
		public uint dwForwardDest;
		public uint dwForwardMask;
		public uint dwForwardPolicy;
		public uint dwForwardNextHop;
		public uint dwForwardIfIndex;
		public uint dwForwardType;
		public uint dwForwardProto;
		public uint dwForwardAge;
		public uint dwForwardNextHopAS;
		public uint dwForwardMetric1;
		public uint dwForwardMetric2;
		public uint dwForwardMetric3;
		public uint dwForwardMetric4;
		public uint dwForwardMetric5;
	}

	[StructLayout(LayoutKind.Sequential)]
	private unsafe struct MibIpNetRow
	{
		public uint dwIndex;
		public uint dwPhysAddrLen;
		public fixed byte bPhysAddr[8];
		public uint dwAddr;
		public uint dwType;
	}

	[DllImport("iphlpapi.dll")]
	private static extern int GetIpForwardTable(IntPtr pIpForwardTable, ref int pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder);

	[DllImport("iphlpapi.dll")]
	private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder);

	internal static List<RouteHint> QueryRoutingTableHints()
	{
		List<RouteHint> hints = new List<RouteHint>();
		IntPtr buffer = IntPtr.Zero;
		try
		{
			int size = 0;
			int err = GetIpForwardTable(IntPtr.Zero, ref size, bOrder: false);
			const int ErrorInsufficientBuffer = 122;
			if (err != ErrorInsufficientBuffer || size <= 0 || size > 4 * 1024 * 1024)
			{
				return hints;
			}
			buffer = Marshal.AllocHGlobal(size);
			if (GetIpForwardTable(buffer, ref size, bOrder: false) != 0)
			{
				return hints;
			}

			int count = Marshal.ReadInt32(buffer);
			int rowSize = Marshal.SizeOf<MibIpForwardRow>();
			IntPtr cursor = IntPtr.Add(buffer, 4);
			for (int i = 0; i < count; i++)
			{
				MibIpForwardRow row = Marshal.PtrToStructure<MibIpForwardRow>(IntPtr.Add(cursor, i * rowSize));
				IPAddress dest = new IPAddress(row.dwForwardDest);
				IPAddress mask = new IPAddress(row.dwForwardMask);
				IPAddress nextHop = new IPAddress(row.dwForwardNextHop);

				if (LanNetworkPolicy.IsPrivateIpv4(nextHop))
				{
					byte[] nh = nextHop.GetAddressBytes();
					hints.Add(new RouteHint(nh[0], nh[1], nh[2], null));
				}

				if (!LanNetworkPolicy.IsPrivateIpv4(dest))
				{
					continue;
				}
				int prefixLen = CountMaskPrefixBits(mask);
				byte[] d = dest.GetAddressBytes();
				if (prefixLen == 32 && d[3] != 0 && d[3] != 255)
				{
					hints.Add(new RouteHint(d[0], d[1], d[2], dest));
				}
				else if (prefixLen >= 22 && prefixLen <= 31)
				{
					int subnetCount = 1 << Math.Max(0, 24 - prefixLen);
					for (int offset = 0; offset < subnetCount; offset++)
					{
						int c = d[2] + offset;
						if (c >= 0 && c <= 255)
						{
							hints.Add(new RouteHint(d[0], d[1], (byte)c, null));
						}
					}
				}
				else if (prefixLen >= 16)
				{
					hints.Add(new RouteHint(d[0], d[1], d[2], null));
				}
			}
		}
		catch
		{
		}
		finally
		{
			if (buffer != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(buffer);
			}
		}
		return hints;
	}

	internal static List<IPAddress> QueryArpTablePrivateAddresses()
	{
		List<IPAddress> result = new List<IPAddress>();
		IntPtr buffer = IntPtr.Zero;
		try
		{
			int size = 0;
			int err = GetIpNetTable(IntPtr.Zero, ref size, bOrder: false);
			const int ErrorInsufficientBuffer = 122;
			if (err != ErrorInsufficientBuffer || size <= 0 || size > 4 * 1024 * 1024)
			{
				return result;
			}
			buffer = Marshal.AllocHGlobal(size);
			if (GetIpNetTable(buffer, ref size, bOrder: false) != 0)
			{
				return result;
			}

			int count = Marshal.ReadInt32(buffer);
			int rowSize = Marshal.SizeOf<MibIpNetRow>();
			IntPtr cursor = IntPtr.Add(buffer, 4);
			for (int i = 0; i < count; i++)
			{
				MibIpNetRow row = Marshal.PtrToStructure<MibIpNetRow>(IntPtr.Add(cursor, i * rowSize));
				// dwType: 3 = Dynamic, 4 = Static
				if (row.dwType != 3 && row.dwType != 4)
				{
					continue;
				}
				IPAddress ip = new IPAddress(row.dwAddr);
				if (LanNetworkPolicy.IsPrivateIpv4(ip))
				{
					result.Add(ip);
				}
			}
		}
		catch
		{
		}
		finally
		{
			if (buffer != IntPtr.Zero)
			{
				Marshal.FreeHGlobal(buffer);
			}
		}
		return result;
	}

	private static int CountMaskPrefixBits(IPAddress mask)
	{
		byte[] bytes = mask.GetAddressBytes();
		int bits = 0;
		for (int i = 0; i < 4; i++)
		{
			byte b = bytes[i];
			for (int bit = 7; bit >= 0; bit--)
			{
				if ((b & (1 << bit)) != 0)
				{
					bits++;
				}
				else
				{
					return bits;
				}
			}
		}
		return bits;
	}

	#endregion
}
