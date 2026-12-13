using System;

namespace LanRemote.Models;

public sealed record RemoteControlCommand(Guid SessionId, string Type, int X = 0, int Y = 0, int Code = 0, int Delta = 0, string? Button = null, bool Pressed = false, long Sequence = 0L, string? Text = null);
