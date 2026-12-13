using System;

namespace LanRemote.Services;

public sealed record PairingInvite(string Code, DateTime CreatedAtUtc);
