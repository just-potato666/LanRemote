using System;

namespace LanRemote.Models;

public sealed record RemoteFileTransferMessage(string Type, Guid TransferId, long Index = -1L, int TotalChunks = 0, long ReceivedBytes = 0L, string? ResumeBitmapBase64 = null, string? Message = null, string? DestinationPath = null);
