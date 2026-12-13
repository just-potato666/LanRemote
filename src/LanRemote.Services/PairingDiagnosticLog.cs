using System;
using System.IO;
using System.Linq;
using System.Text;

namespace LanRemote.Services;

internal static class PairingDiagnosticLog
{
	private const long MaximumLogBytes = 1048576L;

	private static readonly object Gate = new object();

	public static string PathOnDisk => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "diagnostics.log");

	public static void Write(string operation, string? peer, Exception exception)
	{
		try
		{
			lock (Gate)
			{
				string pathOnDisk = PathOnDisk;
				Directory.CreateDirectory(Path.GetDirectoryName(pathOnDisk));
				if (File.Exists(pathOnDisk) && new FileInfo(pathOnDisk).Length > 1048576)
				{
					File.Move(pathOnDisk, pathOnDisk + ".1", overwrite: true);
				}
				StringBuilder stringBuilder = new StringBuilder().Append(DateTime.UtcNow.ToString("O")).Append(" [").Append(operation)
					.Append(']');
				if (!string.IsNullOrWhiteSpace(peer))
				{
					stringBuilder.Append(" peer=").Append(Safe(peer, 160));
				}
				stringBuilder.AppendLine().Append(exception).AppendLine()
					.AppendLine();
				File.AppendAllText(pathOnDisk, stringBuilder.ToString(), Encoding.UTF8);
			}
		}
		catch
		{
		}
	}

	private static string Safe(string value, int maximumLength)
	{
		return new string(value.Where((char character) => !char.IsControl(character)).Take(maximumLength).ToArray());
	}
}
