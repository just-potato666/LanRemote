using System;

namespace LanRemote.Services;

public sealed record ClipboardSnapshot(Guid SessionId, string SourceDeviceId, long Sequence, string Text, DateTime UpdatedAtUtc);
