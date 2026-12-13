namespace LanRemote.Models;

public sealed record PairingExchange(string ControllerDeviceId, string TargetDeviceId, string ControllerCertificateSha256, string TargetCertificateSha256, byte[] ControllerNonce, byte[] TargetNonce);
