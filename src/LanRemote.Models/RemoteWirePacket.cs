namespace LanRemote.Models;

public sealed record RemoteWirePacket(byte Kind, byte[] Payload);
