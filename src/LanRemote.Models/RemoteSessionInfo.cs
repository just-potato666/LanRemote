using System;
using System.Collections.Generic;

namespace LanRemote.Models;

public sealed record RemoteSessionInfo(
	Guid SessionId,
	long LeaseEpoch,
	string DeviceName,
	RemoteScreenInfo Screen,
	bool PeerSupportsAudio = false,
	bool PeerSupportsReverseFileTransfer = false,
	bool PeerSupportsGpuVideo = false,
	string? PeerGpuName = null,
	IReadOnlyList<RemoteScreenInfo>? AllScreens = null,
	bool PeerSupportsPrivacyShield = false);
