using System;

namespace LanRemote.Models;

public sealed class DeviceIdentity
{
	public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");

	public string Alias { get; set; } = Environment.MachineName;
}
