namespace LanRemote.Models;

public sealed record RemoteVideoFrame(long Sequence, long CapturedAtUtcTicks, int Width, int Height, byte[] JpegBytes);
