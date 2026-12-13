namespace LanRemote.Models;

public sealed record RemoteScreenInfo(
	string DeviceName,
	string DisplayName,
	int X,
	int Y,
	int Width,
	int Height,
	int RefreshHz = 0,
	bool IsPrimary = false);
