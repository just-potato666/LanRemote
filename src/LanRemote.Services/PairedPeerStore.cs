using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using LanRemote.Models;

namespace LanRemote.Services;

public sealed class PairedPeerStore
{
	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true
	};

	private readonly object _gate = new object();

	private readonly string _filePath;

	private Dictionary<string, PairedPeerInfo> _peers;

	public PairedPeerStore()
		: this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote"))
	{
	}

	internal PairedPeerStore(string directory)
	{
		Directory.CreateDirectory(directory);
		_filePath = Path.Combine(directory, "paired-peers.dpapi");
		_peers = Load();
	}

	public IReadOnlyList<PairedPeerInfo> GetAll()
	{
		lock (_gate)
		{
			return _peers.Values.Select(Clone).ToArray();
		}
	}

	public PairedPeerInfo? Find(string deviceId)
	{
		lock (_gate)
		{
			PairedPeerInfo value;
			return _peers.TryGetValue(deviceId, out value) ? Clone(value) : null;
		}
	}

	public void Pair(PairedPeerInfo peer)
	{
		ArgumentNullException.ThrowIfNull(peer, "peer");
		Validate(peer);
		lock (_gate)
		{
			Dictionary<string, PairedPeerInfo> peers = new Dictionary<string, PairedPeerInfo>(_peers, StringComparer.OrdinalIgnoreCase) { [peer.DeviceId] = Clone(peer) };
			Persist(peers);
			_peers = peers;
		}
	}

	internal bool SaveDiscoveredAddress(string deviceId, string certificateSha256, string address, string? previousAddress)
	{
		if (!IPAddress.TryParse(address, out IPAddress address2) || !LanNetworkPolicy.IsPrivateIpv4(address2))
		{
			return false;
		}
		lock (_gate)
		{
			if (!_peers.TryGetValue(deviceId, out PairedPeerInfo value) || !string.Equals(value.RoutedAddress, previousAddress, StringComparison.Ordinal) || !value.CertificateSha256.Equals(certificateSha256, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			Dictionary<string, PairedPeerInfo> peers = new Dictionary<string, PairedPeerInfo>(_peers, StringComparer.OrdinalIgnoreCase) { [deviceId] = value with
			{
				RoutedAddress = address2.ToString()
			} };
			Persist(peers);
			_peers = peers;
			return true;
		}
	}

	/// <summary>
	/// 更新已配对设备的最近在线时间、局域网地址、MAC 地址与 GPU/版本元数据（用于离线卡片保留与 WOL 唤醒）。
	/// </summary>
	internal void UpdatePeerMetadata(string deviceId, string? macAddress, string? lastAddress, string? gpuSummary, string? appVersion, DateTime? lastSeenUtc = null)
	{
		if (string.IsNullOrWhiteSpace(deviceId))
		{
			return;
		}
		lock (_gate)
		{
			if (!_peers.TryGetValue(deviceId, out PairedPeerInfo? existing))
			{
				return;
			}
			string? normMac = WakeOnLanService.TryNormalizeMac(macAddress, out string cleanMac) ? cleanMac : existing.MacAddress;
			string? cleanAddr = (!string.IsNullOrWhiteSpace(lastAddress) && IPAddress.TryParse(lastAddress, out IPAddress? parsedIp) && LanNetworkPolicy.IsPrivateIpv4(parsedIp))
				? parsedIp.ToString()
				: existing.LastAddress;
			string? cleanGpu = string.IsNullOrWhiteSpace(gpuSummary) ? existing.GpuSummary : gpuSummary.Trim();
			string? cleanVer = string.IsNullOrWhiteSpace(appVersion) ? existing.AppVersion : appVersion.Trim();
			DateTime nowUtc = lastSeenUtc ?? DateTime.UtcNow;

			bool metadataChanged = !string.Equals(existing.MacAddress, normMac, StringComparison.OrdinalIgnoreCase)
				|| !string.Equals(existing.LastAddress, cleanAddr, StringComparison.Ordinal)
				|| !string.Equals(existing.GpuSummary, cleanGpu, StringComparison.Ordinal)
				|| !string.Equals(existing.AppVersion, cleanVer, StringComparison.Ordinal);
			bool seenStale = !existing.LastSeenUtc.HasValue || (nowUtc - existing.LastSeenUtc.Value) >= TimeSpan.FromMinutes(3);
			if (!metadataChanged && !seenStale)
			{
				return;
			}
			Dictionary<string, PairedPeerInfo> peers = new Dictionary<string, PairedPeerInfo>(_peers, StringComparer.OrdinalIgnoreCase)
			{
				[deviceId] = existing with
				{
					MacAddress = normMac,
					LastAddress = cleanAddr,
					GpuSummary = cleanGpu,
					AppVersion = cleanVer,
					LastSeenUtc = nowUtc
				}
			};
			Persist(peers);
			_peers = peers;
		}
	}

	public bool Unpair(string deviceId)
	{
		lock (_gate)
		{
			if (!_peers.ContainsKey(deviceId))
			{
				return false;
			}
			Dictionary<string, PairedPeerInfo> dictionary = new Dictionary<string, PairedPeerInfo>(_peers, StringComparer.OrdinalIgnoreCase);
			dictionary.Remove(deviceId);
			Persist(dictionary);
			_peers = dictionary;
			return true;
		}
	}

	private Dictionary<string, PairedPeerInfo> Load()
	{
		if (!File.Exists(_filePath))
		{
			return new Dictionary<string, PairedPeerInfo>(StringComparer.OrdinalIgnoreCase);
		}
		byte[] array = File.ReadAllBytes(_filePath);
		byte[] array2 = DpapiProtector.Unprotect(array);
		CryptographicOperations.ZeroMemory(array);
		try
		{
			List<PairedPeerInfo>? obj = JsonSerializer.Deserialize<List<PairedPeerInfo>>(array2, JsonOptions) ?? new List<PairedPeerInfo>();
			Dictionary<string, PairedPeerInfo> dictionary = new Dictionary<string, PairedPeerInfo>(StringComparer.OrdinalIgnoreCase);
			foreach (PairedPeerInfo item in obj)
			{
				Validate(item);
				if (!dictionary.TryAdd(item.DeviceId, Clone(item)))
				{
					throw new InvalidDataException("配对设备文件中包含重复设备 ID。");
				}
			}
			return dictionary;
		}
		catch (JsonException innerException)
		{
			throw new InvalidDataException("邻控配对记录已损坏，未自动清除任何信任信息。", innerException);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array2);
		}
	}

	private void Persist(Dictionary<string, PairedPeerInfo> peers)
	{
		byte[] array = JsonSerializer.SerializeToUtf8Bytes(peers.Values, JsonOptions);
		byte[] array2 = DpapiProtector.Protect(array);
		CryptographicOperations.ZeroMemory(array);
		try
		{
			string text = _filePath + ".tmp";
			using (FileStream fileStream = new FileStream(text, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
			{
				fileStream.Write(array2);
				fileStream.Flush(flushToDisk: true);
			}
			File.Move(text, _filePath, overwrite: true);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array2);
		}
	}

	private static void Validate(PairedPeerInfo peer)
	{
		if (!Guid.TryParseExact(peer.DeviceId, "N", out var _) || peer.DeviceId.Length > 128 || string.IsNullOrWhiteSpace(peer.DisplayName) || peer.DisplayName.Length > 32 || peer.DisplayName.Any(char.IsControl) || peer.PairSecret == null || peer.PairSecret.Length != 32 || peer.PairedAtUtc == default(DateTime))
		{
			throw new InvalidDataException("配对设备信息无效。");
		}
		try
		{
			if (Convert.FromHexString(peer.CertificateSha256).Length != 32)
			{
				throw new InvalidDataException("设备证书 SHA-256 长度无效。");
			}
		}
		catch (FormatException innerException)
		{
			throw new InvalidDataException("设备证书 SHA-256 格式无效。", innerException);
		}
	}

	private static PairedPeerInfo Clone(PairedPeerInfo peer)
	{
		return peer with
		{
			PairSecret = peer.PairSecret.ToArray()
		};
	}
}
