using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace LanRemote.Services;

public static class FirewallRuleManager
{
	public const string DiscoveryRuleName = "LanRemote LAN Discovery";

	public const string ControlRuleName = "LanRemote Secure Control";

	public static string SetupDiagnosticPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LanRemote", "firewall-setup.log");

	public static bool IsDiscoveryRuleConfigured(string? applicationPath = null)
	{
		if (applicationPath == null)
		{
			applicationPath = Environment.ProcessPath;
		}
		if (string.IsNullOrWhiteSpace(applicationPath))
		{
			return false;
		}
		try
		{
			Type typeFromProgID = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
			if ((object)typeFromProgID == null)
			{
				return false;
			}
			dynamic val = Activator.CreateInstance(typeFromProgID);
			dynamic val2 = val.Rules;
			int num = 0;
			int num2 = 0;
			bool flag = false;
			bool flag2 = false;
			foreach (dynamic item in val2)
			{
				if (!string.Equals(NormalizePath((string)item.ApplicationName), NormalizePath(applicationPath), StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				string text = ((string)item.Name) ?? "";
				if (text.Equals("LanRemote", StringComparison.OrdinalIgnoreCase))
				{
					flag = true;
				}
				bool flag3 = text.Equals("LanRemote LAN Discovery", StringComparison.OrdinalIgnoreCase);
				bool flag4 = text.Equals("LanRemote Secure Control", StringComparison.OrdinalIgnoreCase);
				if (!flag3 && !flag4)
				{
					continue;
				}
				bool flag5 = (bool)item.Enabled;
				int num3 = (int)item.Direction;
				int num4 = (int)item.Action;
				int num5 = (int)item.Protocol;
				int num6 = (int)item.Profiles;
				string[] array = (((string)item.LocalPorts) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				string[] array2 = (((string)item.RemoteAddresses) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				bool flag6 = IsAllowedPrivateRemoteAddresses(array2);
				string text2 = (flag3 ? 39517 : 39518).ToString();
				bool flag7 = array.Length == 1 && array[0] == text2;
				bool flag8 = (flag5 && num3 == 1 && num4 == 1 && num6 == 6) & flag6 & flag7;
				if (flag3)
				{
					if (flag8 && num5 == 17)
					{
						num++;
					}
					else
					{
						flag2 = true;
					}
				}
				else if (flag8 && num5 == 6)
				{
					num2++;
				}
				else
				{
					flag2 = true;
				}
			}
			return num == 1 && num2 == 1 && !flag && !flag2;
		}
		catch
		{
			return false;
		}
	}

	public static async Task ConfigureWithElevationAsync()
	{
		string applicationPath = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(applicationPath))
		{
			throw new InvalidOperationException("无法确定邻控程序路径，不能安全配置防火墙。");
		}
		string text = Path.Combine(AppContext.BaseDirectory, "Setup-LanRemote-Firewall.ps1");
		if (!File.Exists(text))
		{
			throw new FileNotFoundException("找不到局域网防火墙配置脚本。", text);
		}
		ProcessStartInfo processStartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
		{
			UseShellExecute = true,
			Verb = "runas",
			WindowStyle = ProcessWindowStyle.Hidden
		};
		string runId = Guid.NewGuid().ToString("N");
		processStartInfo.ArgumentList.Add("-NoProfile");
		processStartInfo.ArgumentList.Add("-NonInteractive");
		processStartInfo.ArgumentList.Add("-ExecutionPolicy");
		processStartInfo.ArgumentList.Add("Bypass");
		processStartInfo.ArgumentList.Add("-File");
		processStartInfo.ArgumentList.Add(text);
		processStartInfo.ArgumentList.Add("-RunId");
		processStartInfo.ArgumentList.Add(runId);
		using Process process = Process.Start(processStartInfo);
		if (process == null)
		{
			throw new InvalidOperationException("Windows 没有启动防火墙配置程序。");
		}
		await process.WaitForExitAsync();
		if (IsDiscoveryRuleConfigured(applicationPath))
		{
			return;
		}
		string text2 = "";
		try
		{
			if (File.Exists(SetupDiagnosticPath))
			{
				string text3 = File.ReadAllText(SetupDiagnosticPath);
				if (text3.Contains("RunId=" + runId, StringComparison.Ordinal))
				{
					text2 = text3.Trim();
				}
			}
		}
		catch
		{
		}
		string value = (string.IsNullOrWhiteSpace(text2) ? $"防火墙脚本退出代码：{process.ExitCode}。请确认 Windows 管理员权限请求已获批准。" : text2);
		throw new InvalidOperationException($"Windows 未确认邻控所需的两条局域网跨网段防火墙规则。{Environment.NewLine}{value}{Environment.NewLine}诊断文件：{SetupDiagnosticPath}");
	}

	/// <summary>
	/// 校验防火墙 RemoteAddresses 是否放行本地子网及全部 RFC 1918 私网范围（同时拒绝任意公网地址）。
	/// 兼容 Windows COM 返回 CIDR（/8）或点分掩码（/255.0.0.0）格式。
	/// </summary>
	internal static bool IsAllowedPrivateRemoteAddresses(string[] tokens)
	{
		if (tokens == null || tokens.Length < 4)
		{
			return false;
		}
		bool hasLocalSubnet = false;
		bool has10 = false;
		bool has172 = false;
		bool has192 = false;
		foreach (string raw in tokens)
		{
			string token = raw.Trim();
			if (token.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase))
			{
				hasLocalSubnet = true;
			}
			else if (token.Equals("10.0.0.0/8", StringComparison.OrdinalIgnoreCase) ||
				token.Equals("10.0.0.0/255.0.0.0", StringComparison.OrdinalIgnoreCase) ||
				token.Equals("10.0.0.0-10.255.255.255", StringComparison.OrdinalIgnoreCase))
			{
				has10 = true;
			}
			else if (token.Equals("172.16.0.0/12", StringComparison.OrdinalIgnoreCase) ||
				token.Equals("172.16.0.0/255.240.0.0", StringComparison.OrdinalIgnoreCase) ||
				token.Equals("172.16.0.0-172.31.255.255", StringComparison.OrdinalIgnoreCase))
			{
				has172 = true;
			}
			else if (token.Equals("192.168.0.0/16", StringComparison.OrdinalIgnoreCase) ||
				token.Equals("192.168.0.0/255.255.0.0", StringComparison.OrdinalIgnoreCase) ||
				token.Equals("192.168.0.0-192.168.255.255", StringComparison.OrdinalIgnoreCase))
			{
				has192 = true;
			}
			else
			{
				return false;
			}
		}
		return hasLocalSubnet && has10 && has172 && has192;
	}

	private static string NormalizePath(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return "";
		}
		try
		{
			return Path.GetFullPath(path);
		}
		catch
		{
			return path;
		}
	}
}
