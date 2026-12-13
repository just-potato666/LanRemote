using System.Collections.Generic;

namespace LanRemote.Models;

/// <summary>
/// 桌面局部变化矩形区域及对应 JPEG 载荷。
/// </summary>
public sealed record VideoPatchRect(int X, int Y, int Width, int Height, byte[] JpegBytes);

/// <summary>
/// GPU 增量采集返回的局部变化帧（仅包含发生像素变化的矩形区域）。
/// </summary>
public sealed record RemoteVideoPatchFrame(
	long Sequence,
	long CapturedAtUtcTicks,
	int FullWidth,
	int FullHeight,
	IReadOnlyList<VideoPatchRect> Patches);
