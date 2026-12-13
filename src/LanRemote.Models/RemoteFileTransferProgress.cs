using System;

namespace LanRemote.Models;

public sealed record RemoteFileTransferProgress(Guid TransferId, long CompletedBytes, long TotalBytes);
