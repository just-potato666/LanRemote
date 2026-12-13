namespace LanRemote.Models;

public sealed record FileTransferChunk(long Index, byte[] Payload, byte[] Sha256);
