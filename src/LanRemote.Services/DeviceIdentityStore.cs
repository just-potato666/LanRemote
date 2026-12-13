using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using LanRemote.Models;

namespace LanRemote.Services;

public sealed class DeviceIdentityStore
{
	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true
	};

	private readonly string _filePath;

	public DeviceIdentity Identity { get; }

	public DeviceIdentityStore()
	{
		string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote");
		Directory.CreateDirectory(text);
		_filePath = Path.Combine(text, "identity.json");
		try
		{
			Identity = (File.Exists(_filePath) ? (JsonSerializer.Deserialize<DeviceIdentity>(File.ReadAllText(_filePath)) ?? new DeviceIdentity()) : new DeviceIdentity());
		}
		catch
		{
			Identity = new DeviceIdentity();
		}
		if (!Guid.TryParseExact(Identity.DeviceId, "N", out var _))
		{
			Identity.DeviceId = Guid.NewGuid().ToString("N");
		}
		if (string.IsNullOrWhiteSpace(Identity.Alias))
		{
			Identity.Alias = Environment.MachineName;
		}
		Save();
	}

	public bool SetAlias(string alias)
	{
		alias = alias.Trim();
		int length = alias.Length;
		bool flag = ((length < 1 || length > 32) ? true : false);
		if (flag || alias.Any(char.IsControl))
		{
			return false;
		}
		Identity.Alias = alias;
		Save();
		return true;
	}

	private void Save()
	{
		string text = _filePath + ".tmp";
		File.WriteAllText(text, JsonSerializer.Serialize(Identity, JsonOptions));
		File.Move(text, _filePath, overwrite: true);
	}
}
