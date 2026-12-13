using System;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace LanRemote.Models;

public sealed record FileTransferManifest
{
	public required Guid TransferId { get; init; }

	public required string SourceDeviceId { get; init; }

	public required string TargetDeviceId { get; init; }

	public required string RelativePath { get; init; }

	public required long Length { get; init; }

	public required int ChunkSize { get; init; }

	public required string Sha256Hex { get; init; }

	public required DateTime LastWriteTimeUtc { get; init; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public Guid? DestinationToken { get; init; }

	public long ChunkCount
	{
		get
		{
			if (Length != 0L)
			{
				return (Length - 1) / ChunkSize + 1;
			}
			return 0L;
		}
	}

	public const int FixedChunkSize = 1048576;

	/// <summary>
	/// 反向文件拉取使用的较小分块大小（128 KiB），避免单块写入长时间阻塞低延迟音频帧。
	/// </summary>
	public const int ReverseChunkSize = 131072;

	public const long MaximumChunks = 1048576L;

	public int ExpectedChunkLength(long index)
	{
		if (index < 0 || index >= ChunkCount)
		{
			throw new ArgumentOutOfRangeException("index");
		}
		long val = Length - index * ChunkSize;
		return (int)Math.Min(ChunkSize, val);
	}

	public void Validate()
	{
		if (TransferId == Guid.Empty)
		{
			throw new InvalidDataException("传输 ID 无效。");
		}
		ValidateDeviceId(SourceDeviceId, "来源设备 ID");
		ValidateDeviceId(TargetDeviceId, "目标设备 ID");
		if (Length < 0 || (ChunkSize != FixedChunkSize && ChunkSize != ReverseChunkSize) || ChunkCount > MaximumChunks)
		{
			throw new InvalidDataException("文件大小或分块参数超出允许范围。");
		}
		if (string.IsNullOrWhiteSpace(RelativePath) || RelativePath.Length > 1024 || Path.IsPathRooted(RelativePath))
		{
			throw new InvalidDataException("目标相对路径无效。");
		}
		if (string.IsNullOrWhiteSpace(Sha256Hex) || Sha256Hex.Length != 64 || !Sha256Hex.All(Uri.IsHexDigit))
		{
			throw new InvalidDataException("文件 SHA-256 摘要格式无效。");
		}
	}

	private static void ValidateDeviceId(string value, string label)
	{
		if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl))
		{
			throw new InvalidDataException(label + "无效。");
		}
	}
}
