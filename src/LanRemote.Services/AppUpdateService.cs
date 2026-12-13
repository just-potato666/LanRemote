using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LanRemote.Services;

/// <summary>
/// 局域网自包含单文件更新包定位、完整性校验与安全原地替换重启服务。
/// </summary>
internal static class AppUpdateService
{
	internal sealed record UpdatePackageInfo(
		string FilePath,
		string Version,
		long FileSize,
		string Sha256Hex);

	internal const long MinimumStandaloneExeBytes = 20L * 1024L * 1024L;
	internal const long MaximumUpdatePackageBytes = 300L * 1024L * 1024L;

	private static readonly object CacheGate = new object();
	private static (string Path, long Length, DateTime LastWriteUtc, UpdatePackageInfo Info)? _cachedPackage;
	private static (string Path, long Length, DateTime LastWriteUtc, string Sha256Hex)? _cachedCurrentExeHash;

	public static string GetCurrentAppVersionString()
	{
		try
		{
			string? processPath = Environment.ProcessPath;
			if (!string.IsNullOrWhiteSpace(processPath) &&
				!Path.GetFileName(processPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
				File.Exists(processPath))
			{
				FileVersionInfo info = FileVersionInfo.GetVersionInfo(processPath);
				if (IsLanRemoteExecutableMetadata(info) &&
					!string.IsNullOrWhiteSpace(info.FileVersion) &&
					Version.TryParse(info.FileVersion, out Version? fileVer))
				{
					return fileVer.ToString(4);
				}
			}
		}
		catch
		{
		}

		Version? asmVer = typeof(AppUpdateService).Assembly.GetName().Version;
		return asmVer != null ? asmVer.ToString(4) : "0.0.0.0";
	}

	public static int CompareVersions(string? left, string? right)
	{
		bool hasLeft = TryParseNormalizedVersion(left, out Version? vLeft);
		bool hasRight = TryParseNormalizedVersion(right, out Version? vRight);
		if (!hasLeft && !hasRight)
		{
			return 0;
		}
		if (!hasLeft)
		{
			return -1;
		}
		if (!hasRight)
		{
			return 1;
		}
		return vLeft!.CompareTo(vRight!);
	}

	public static bool TryParseNormalizedVersion(string? raw, out Version? normalized)
	{
		normalized = null;
		if (string.IsNullOrWhiteSpace(raw))
		{
			return false;
		}
		string cleaned = raw.Trim().TrimStart('v', 'V');
		int plusIdx = cleaned.IndexOf('+');
		if (plusIdx > 0)
		{
			cleaned = cleaned[..plusIdx];
		}
		int dashIdx = cleaned.IndexOf('-');
		if (dashIdx > 0)
		{
			cleaned = cleaned[..dashIdx];
		}
		if (!Version.TryParse(cleaned, out Version? parsed))
		{
			return false;
		}
		normalized = new Version(
			Math.Max(0, parsed.Major),
			Math.Max(0, parsed.Minor),
			Math.Max(0, parsed.Build),
			Math.Max(0, parsed.Revision));
		return true;
	}

	/// <summary>
	/// 定位本机可供分发到局域网设备的自包含单文件 LanRemote.exe（体积需 >= 20MB，确保无 .NET 环境依赖可独立运行）。
	/// </summary>
	public static bool TryLocateLocalUpdatePackage(out UpdatePackageInfo? package, out string? errorReason)
	{
		package = null;
		errorReason = null;

		List<string> candidates = new List<string>();
		string? procPath = Environment.ProcessPath;
		if (!string.IsNullOrWhiteSpace(procPath) &&
			Path.GetFileName(procPath).Equals("LanRemote.exe", StringComparison.OrdinalIgnoreCase))
		{
			candidates.Add(procPath);
		}

		string baseDir = AppContext.BaseDirectory;
		candidates.Add(Path.Combine(baseDir, "LanRemote.exe"));

		DirectoryInfo? dir = new DirectoryInfo(baseDir);
		for (int depth = 0; depth < 6 && dir != null; depth++)
		{
			candidates.Add(Path.Combine(dir.FullName, "LanRemote.exe"));
			candidates.Add(Path.Combine(dir.FullName, "src", "bin", "publish", "LanRemote.exe"));
			candidates.Add(Path.Combine(dir.FullName, "bin", "publish", "LanRemote.exe"));
			dir = dir.Parent;
		}

		UpdatePackageInfo? best = null;
		string currentVersion = GetCurrentAppVersionString();

		foreach (string rawPath in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			if (!TryInspectPackageFile(rawPath, out UpdatePackageInfo? info, out _))
			{
				continue;
			}
			if (info == null)
			{
				continue;
			}
			if (best == null)
			{
				best = info;
				continue;
			}
			// 优先匹配与当前版本一致的包，其次版本更高或最新修改的包
			bool bestMatchesCurrent = CompareVersions(best.Version, currentVersion) == 0;
			bool curMatchesCurrent = CompareVersions(info.Version, currentVersion) == 0;
			if (!bestMatchesCurrent && curMatchesCurrent)
			{
				best = info;
			}
			else if (CompareVersions(info.Version, best.Version) > 0)
			{
				best = info;
			}
		}

		if (best != null)
		{
			package = best;
			return true;
		}

		errorReason = "未检测到包含完整运行时的单文件发布版 LanRemote.exe（需大于 20 MB，开发调试小文件无法直接独立运行在其他电脑上）。请选择已发布版 LanRemote.exe。";
		return false;
	}

	public static bool TryInspectPackageFile(string filePath, out UpdatePackageInfo? package, out string? errorReason)
	{
		package = null;
		errorReason = null;
		try
		{
			if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
			{
				errorReason = "安装包文件不存在。";
				return false;
			}

			FileInfo fi = new FileInfo(filePath);
			if (fi.Length < MinimumStandaloneExeBytes || fi.Length > MaximumUpdatePackageBytes)
			{
				errorReason = $"文件大小异常（{fi.Length / (1024 * 1024)} MB），仅允许同步自包含单文件版 LanRemote.exe。";
				return false;
			}

			DateTime writeUtc = fi.LastWriteTimeUtc;
			lock (CacheGate)
			{
				if (_cachedPackage.HasValue &&
					_cachedPackage.Value.Path.Equals(fi.FullName, StringComparison.OrdinalIgnoreCase) &&
					_cachedPackage.Value.Length == fi.Length &&
					_cachedPackage.Value.LastWriteUtc == writeUtc)
				{
					package = _cachedPackage.Value.Info;
					return true;
				}
			}

			FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(fi.FullName);
			if (!IsLanRemoteExecutableMetadata(fvi))
			{
				errorReason = "所选可执行文件不是邻控（LanRemote）安装包。";
				return false;
			}

			if (!TryParseNormalizedVersion(fvi.FileVersion, out Version? parsedVer))
			{
				errorReason = "无法读取安装包版本号。";
				return false;
			}

			string shaHex = ComputeSha256Hex(fi.FullName);
			UpdatePackageInfo created = new UpdatePackageInfo(fi.FullName, parsedVer!.ToString(4), fi.Length, shaHex);
			lock (CacheGate)
			{
				_cachedPackage = (fi.FullName, fi.Length, writeUtc, created);
			}
			package = created;
			return true;
		}
		catch (Exception ex)
		{
			errorReason = "读取安装包信息失败：" + ex.Message;
			return false;
		}
	}

	public static bool CanSelfUpdateCurrentProcess(out string? targetExePath, out string? currentExeSha256Hex, out string? reason)
	{
		targetExePath = null;
		currentExeSha256Hex = null;
		reason = null;

		string? procPath = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(procPath) || !File.Exists(procPath))
		{
			reason = "未能定位当前进程可执行路径。";
			return false;
		}

		string fileName = Path.GetFileName(procPath);
		if (fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
			!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
		{
			reason = $"当前通过宿主 {fileName} 运行，请先直接启动发布版 LanRemote.exe。";
			return false;
		}
		FileVersionInfo procMeta = FileVersionInfo.GetVersionInfo(procPath);
		if (!IsLanRemoteExecutableMetadata(procMeta))
		{
			reason = $"当前宿主程序（{fileName}）不是邻控独立安装包。";
			return false;
		}

		FileInfo fi = new FileInfo(procPath);
		if (fi.Length < MinimumStandaloneExeBytes)
		{
			reason = "当前运行的不是单文件独立版本（缺少内嵌运行时），请更新为单文件版 LanRemote.exe。";
			return false;
		}

		string? dir = Path.GetDirectoryName(fi.FullName);
		if (string.IsNullOrWhiteSpace(dir))
		{
			reason = "程序所在目录无效。";
			return false;
		}

		// 检查程序目录写入权限
		string probePath = Path.Combine(dir, $".lanremote-write-probe-{Guid.NewGuid():N}.tmp");
		try
		{
			using (FileStream fs = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				fs.WriteByte(0);
			}
			File.Delete(probePath);
		}
		catch (Exception ex)
		{
			reason = $"没有程序目录写入权限（{ex.Message}），请将 LanRemote.exe 放在用户目录或以管理员运行。";
			return false;
		}

		try
		{
			DateTime writeUtc = fi.LastWriteTimeUtc;
			lock (CacheGate)
			{
				if (_cachedCurrentExeHash.HasValue &&
					_cachedCurrentExeHash.Value.Path.Equals(fi.FullName, StringComparison.OrdinalIgnoreCase) &&
					_cachedCurrentExeHash.Value.Length == fi.Length &&
					_cachedCurrentExeHash.Value.LastWriteUtc == writeUtc)
				{
					currentExeSha256Hex = _cachedCurrentExeHash.Value.Sha256Hex;
				}
			}

			if (currentExeSha256Hex == null)
			{
				currentExeSha256Hex = ComputeSha256Hex(fi.FullName);
				lock (CacheGate)
				{
					_cachedCurrentExeHash = (fi.FullName, fi.Length, writeUtc, currentExeSha256Hex);
				}
			}

			targetExePath = fi.FullName;
			return true;
		}
		catch (Exception ex)
		{
			reason = "计算当前程序签名失败：" + ex.Message;
			return false;
		}
	}

	public static string GetStagingFilePathForTarget(string targetExePath)
	{
		string dir = Path.GetDirectoryName(targetExePath) ?? GetUpdatesWorkingDirectory();
		return Path.Combine(dir, $".LanRemote.update.{Guid.NewGuid():N}.tmp");
	}

	public static bool VerifyStagedExecutable(
		string stagedFilePath,
		long expectedLength,
		string expectedSha256Hex,
		out string? parsedVersion,
		out string? error)
	{
		parsedVersion = null;
		error = null;
		try
		{
			if (!File.Exists(stagedFilePath))
			{
				error = "暂存更新文件丢失。";
				return false;
			}
			FileInfo fi = new FileInfo(stagedFilePath);
			if (fi.Length != expectedLength || fi.Length < MinimumStandaloneExeBytes || fi.Length > MaximumUpdatePackageBytes)
			{
				error = $"接收到的更新文件大小不匹配（实际 {fi.Length}，期望 {expectedLength}）。";
				return false;
			}

			byte[] expectedBytes = Convert.FromHexString(expectedSha256Hex.Trim());
			if (expectedBytes.Length != 32)
			{
				error = "更新校验摘要格式无效。";
				return false;
			}

			byte[] actualBytes;
			using (FileStream fs = File.OpenRead(stagedFilePath))
			{
				actualBytes = SHA256.HashData(fs);
			}
			if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
			{
				error = "更新安装包 SHA-256 校验未通过，已拒绝安装。";
				return false;
			}

			FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(stagedFilePath);
			if (!IsLanRemoteExecutableMetadata(fvi) || !TryParseNormalizedVersion(fvi.FileVersion, out Version? ver))
			{
				error = "更新安装包签名或产品元数据不合法。";
				return false;
			}

			parsedVersion = ver!.ToString(4);
			return true;
		}
		catch (Exception ex)
		{
			error = "校验更新包失败：" + ex.Message;
			return false;
		}
	}

	public static void LaunchSelfReplaceAndRestart(
		string stagedFilePath,
		string targetExePath,
		int currentPid,
		bool restartMinimized)
	{
		string updatesDir = GetUpdatesWorkingDirectory();
		Directory.CreateDirectory(updatesDir);
		string scriptPath = Path.Combine(updatesDir, "apply-update.ps1");

		// 使用固定参数化脚本文档，彻底杜绝命令行拼接注入
		string scriptContent =
@"param(
    [int]$OldPid,
    [string]$StagedPath,
    [string]$TargetPath,
    [string]$Minimized
)
$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(15)
while ([DateTime]::UtcNow -lt $deadline) {
    $proc = Get-Process -Id $OldPid -ErrorAction SilentlyContinue
    if ($null -eq $proc) { break }
    Start-Sleep -Milliseconds 150
}

$backupPath = ""$TargetPath.bak""
$replaced = $false
for ($i = 0; $i -lt 24; $i++) {
    try {
        if (Test-Path -LiteralPath $backupPath) { Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue }
        if (Test-Path -LiteralPath $TargetPath) { Move-Item -LiteralPath $TargetPath -Destination $backupPath -Force }
        Move-Item -LiteralPath $StagedPath -Destination $TargetPath -Force
        if (Test-Path -LiteralPath $backupPath) { Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue }
        $replaced = $true
        break
    } catch {
        if (-not (Test-Path -LiteralPath $TargetPath) -and (Test-Path -LiteralPath $backupPath)) {
            try { Move-Item -LiteralPath $backupPath -Destination $TargetPath -Force } catch {}
        }
        Start-Sleep -Milliseconds 250
    }
}

$workDir = Split-Path -LiteralPath $TargetPath -Parent
if (-not $replaced) {
    if (Test-Path -LiteralPath $StagedPath) { Remove-Item -LiteralPath $StagedPath -Force -ErrorAction SilentlyContinue }
    if (Test-Path -LiteralPath $TargetPath) {
        if ($Minimized -eq '1') { Start-Process -FilePath $TargetPath -WorkingDirectory $workDir -ArgumentList '--minimized' }
        else { Start-Process -FilePath $TargetPath -WorkingDirectory $workDir }
    }
    exit 1
}

if ($Minimized -eq '1') {
    Start-Process -FilePath $TargetPath -WorkingDirectory $workDir -ArgumentList '--minimized'
} else {
    Start-Process -FilePath $TargetPath -WorkingDirectory $workDir
}
";
		File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

		string psExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
		if (!File.Exists(psExe))
		{
			psExe = "powershell.exe";
		}

		ProcessStartInfo psi = new ProcessStartInfo(psExe)
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			WindowStyle = ProcessWindowStyle.Hidden
		};
		psi.ArgumentList.Add("-NoProfile");
		psi.ArgumentList.Add("-NonInteractive");
		psi.ArgumentList.Add("-ExecutionPolicy");
		psi.ArgumentList.Add("Bypass");
		psi.ArgumentList.Add("-WindowStyle");
		psi.ArgumentList.Add("Hidden");
		psi.ArgumentList.Add("-File");
		psi.ArgumentList.Add(scriptPath);
		psi.ArgumentList.Add(currentPid.ToString());
		psi.ArgumentList.Add(stagedFilePath);
		psi.ArgumentList.Add(targetExePath);
		psi.ArgumentList.Add(restartMinimized ? "1" : "0");

		Process.Start(psi);
	}

	public static void CleanupStaleUpdateArtifacts()
	{
		try
		{
			string? procPath = Environment.ProcessPath;
			string? exeDir = !string.IsNullOrWhiteSpace(procPath) ? Path.GetDirectoryName(procPath) : null;
			if (!string.IsNullOrWhiteSpace(exeDir) && Directory.Exists(exeDir))
			{
				foreach (string file in Directory.GetFiles(exeDir, ".LanRemote.update.*.tmp"))
				{
					try
					{
						if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(2))
						{
							File.Delete(file);
						}
					}
					catch
					{
					}
				}
			}
		}
		catch
		{
		}
	}

	private static string GetUpdatesWorkingDirectory()
	{
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "Updates");
	}

	private static bool IsLanRemoteExecutableMetadata(FileVersionInfo fvi)
	{
		string product = fvi.ProductName ?? string.Empty;
		string internalName = fvi.InternalName ?? string.Empty;
		string original = fvi.OriginalFilename ?? string.Empty;
		return product.Equals("邻控", StringComparison.OrdinalIgnoreCase)
			|| product.Equals("LanRemote", StringComparison.OrdinalIgnoreCase)
			|| internalName.Contains("LanRemote", StringComparison.OrdinalIgnoreCase)
			|| original.Contains("LanRemote", StringComparison.OrdinalIgnoreCase);
	}

	private static string ComputeSha256Hex(string path)
	{
		using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan);
		byte[] hash = SHA256.HashData(fs);
		return Convert.ToHexString(hash).ToLowerInvariant();
	}
}
