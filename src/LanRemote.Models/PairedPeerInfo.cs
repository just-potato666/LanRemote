using System;

namespace LanRemote.Models;

public sealed record PairedPeerInfo(
	string DeviceId,
	string DisplayName,
	string CertificateSha256,
	byte[] PairSecret,
	DateTime PairedAtUtc,
	string? RoutedAddress = null,
	string? MacAddress = null,
	DateTime? LastSeenUtc = null,
	string? LastAddress = null,
	string? GpuSummary = null,
	string? AppVersion = null);
