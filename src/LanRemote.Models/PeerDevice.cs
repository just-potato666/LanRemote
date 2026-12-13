using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LanRemote.Models;

public sealed class PeerDevice : INotifyPropertyChanged
{
	private string _hostName = "";

	private string _alias = "";

	private string _address = "";

	private DateTime _lastSeenUtc;

	private bool _isPaired;

	private string _appVersion = "";

	private string? _macAddress;

	private string? _gpuSummary;

	private bool _isOffline;

	public required string DeviceId { get; init; }

	public int ControlPort { get; set; }

	public bool UsesSavedAddress { get; init; }

	public string AppVersion
	{
		get => _appVersion;
		set => Set(ref _appVersion, value, "AppVersion");
	}

	public string? MacAddress
	{
		get => _macAddress;
		set => Set(ref _macAddress, value, "MacAddress");
	}

	public string? GpuSummary
	{
		get => _gpuSummary;
		set => Set(ref _gpuSummary, value, "GpuSummary");
	}

	public bool IsOffline
	{
		get => _isOffline;
		set => Set(ref _isOffline, value, "IsOffline");
	}

	public string VersionBadgeText => string.IsNullOrWhiteSpace(_appVersion) ? "版本未知" : $"v{_appVersion}";

	public string HardwareBadgeText
	{
		get
		{
			if (!string.IsNullOrWhiteSpace(_gpuSummary))
			{
				return _gpuSummary;
			}
			return string.IsNullOrWhiteSpace(_macAddress) ? "本地加密设备" : $"MAC {_macAddress}";
		}
	}

	public bool CanWakeOnLan => _isOffline && !string.IsNullOrWhiteSpace(_macAddress);

	public string StatusText => _isOffline ? "离线" : "在线";

	public string StatusColorHex => _isOffline ? "#8E9AAF" : "#278B67";

	public string StatusDotColorHex => _isOffline ? "#9AA5B4" : "#3AB889";

	public bool IsReverse { get; init; }

	public bool AwaitsPeerPairing { get; init; }

	public string? ExpectedCertificateSha256 { get; init; }

	public required string HostName
	{
		get
		{
			return _hostName;
		}
		set
		{
			Set(ref _hostName, value, "HostName");
		}
	}

	public required string Alias
	{
		get
		{
			return _alias;
		}
		set
		{
			Set(ref _alias, value, "Alias");
		}
	}

	public required string Address
	{
		get
		{
			return _address;
		}
		set
		{
			if (!(_address == value))
			{
				Set(ref _address, value, "Address");
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("ConnectionLabel"));
			}
		}
	}

	public string ConnectionLabel
	{
		get
		{
			if (_isOffline)
			{
				string lastAddr = string.IsNullOrWhiteSpace(_address) ? "未知地址" : _address;
				return $"离线 · {lastAddr}";
			}
			if (!AwaitsPeerPairing)
			{
				if (!IsReverse)
				{
					if (!UsesSavedAddress)
					{
						return Address;
					}
					return "跨网段接入 · " + Address;
				}
				return "跨网段回连";
			}
			return "跨网段 · 等待对方配对";
		}
	}

	public DateTime LastSeenUtc
	{
		get
		{
			return _lastSeenUtc;
		}
		set
		{
			Set(ref _lastSeenUtc, value, "LastSeenUtc");
		}
	}

	public bool IsPaired
	{
		get
		{
			return _isPaired;
		}
		set
		{
			Set(ref _isPaired, value, "IsPaired");
		}
	}

	public string PairingLabel
	{
		get
		{
			if (!IsPaired)
			{
				return "未配对";
			}
			return "已配对";
		}
	}

	public string ActionLabel
	{
		get
		{
			if (_isOffline)
			{
				return CanWakeOnLan ? "局域网唤醒 (WOL)" : "尝试重连";
			}
			if (!AwaitsPeerPairing)
			{
				if (!IsPaired)
				{
					return "输入配对码";
				}
				return "远程控制";
			}
			return "查看配对方式";
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
	{
		if (!EqualityComparer<T>.Default.Equals(field, value))
		{
			field = value;
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
			if (propertyName == "IsPaired" || propertyName == "IsOffline")
			{
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("PairingLabel"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("ActionLabel"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("ConnectionLabel"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("StatusText"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("StatusColorHex"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("StatusDotColorHex"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("CanWakeOnLan"));
			}
			else if (propertyName == "AppVersion")
			{
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("VersionBadgeText"));
			}
			else if (propertyName == "MacAddress" || propertyName == "GpuSummary")
			{
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("HardwareBadgeText"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("CanWakeOnLan"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("ActionLabel"));
			}
		}
	}
}
