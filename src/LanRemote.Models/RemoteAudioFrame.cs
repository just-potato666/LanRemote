namespace LanRemote.Models;

/// <summary>
/// 远程系统音频帧（PCM 16-bit 小端格式或静音标记帧）。
/// </summary>
public sealed record RemoteAudioFrame(
	long Sequence,
	long CapturedAtUtcTicks,
	int SampleRate,
	int Channels,
	int BitsPerSample,
	bool IsSilent,
	byte[] PcmBytes);
