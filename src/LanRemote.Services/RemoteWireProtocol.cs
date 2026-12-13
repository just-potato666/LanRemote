using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Models;

namespace LanRemote.Services;

internal static class RemoteWireProtocol
{
	public const byte ControlPacket = 1;

	public const byte VideoFramePacket = 2;

	public const byte SessionEndPacket = 3;

	public const byte FileStartPacket = 4;

	public const byte FileChunkPacket = 5;

	public const byte FileControlPacket = 6;

	public const byte AudioFramePacket = 7;

	public const byte ReverseFileControlPacket = 8;

	public const byte ReverseFileChunkPacket = 9;

	public const byte VideoPatchPacket = 10;

	private const int ControlMessageLimit = 8388608;

	private const int VideoFrameLimit = 16777216;

	private const int FileChunkLimit = 1048636;

	private const int FileControlLimit = 1048576;

	private const int AudioFrameLimit = 65536;

	private const int ReverseFileControlLimit = 4194304;

	private const int AudioMetadataLength = 26;

	private const int VideoMetadataLength = 24;

	private const int VideoPatchMetadataLength = 26;

	internal const int MaximumVideoJpegBytes = 16777192;

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true,
		MaxDepth = 8
	};

	public static async Task WriteControlAsync(Stream stream, RemoteControlCommand command, CancellationToken cancellationToken)
	{
		byte[] payload = JsonSerializer.SerializeToUtf8Bytes(command, JsonOptions);
		try
		{
			int num = payload.Length;
			if ((num < 2 || num > 8388608) ? true : false)
			{
				throw new InvalidDataException("远程控制消息超出长度限制。");
			}
			await WritePacketHeaderAsync(stream, 1, payload.Length, cancellationToken);
			await stream.WriteAsync(payload, cancellationToken);
			await stream.FlushAsync(cancellationToken);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(payload);
		}
	}

	public static async Task WriteFrameAsync(Stream stream, RemoteVideoFrame frame, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(frame.JpegBytes, "frame.JpegBytes");
		int num = checked(24 + frame.JpegBytes.Length);
		bool flag = num > 16777216 || frame.JpegBytes.Length < 1;
		if (!flag)
		{
			int width = frame.Width;
			bool flag2 = ((width < 1 || width > 16384) ? true : false);
			flag = flag2;
		}
		bool flag3 = flag;
		if (!flag3)
		{
			int width = frame.Height;
			bool flag2 = ((width < 1 || width > 16384) ? true : false);
			flag3 = flag2;
		}
		if (flag3)
		{
			throw new InvalidDataException("远程画面帧超出传输限制。");
		}
		int packetTotal = checked(5 + num);
		byte[] rented = ArrayPool<byte>.Shared.Rent(packetTotal);
		try
		{
			rented[0] = 2;
			BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(1, 4), num);
			BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(5, 8), frame.Sequence);
			BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(13, 8), frame.CapturedAtUtcTicks);
			BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(21, 4), frame.Width);
			BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(25, 4), frame.Height);
			frame.JpegBytes.CopyTo(rented.AsSpan(29));
			await stream.WriteAsync(rented.AsMemory(0, packetTotal), cancellationToken);
			await stream.FlushAsync(cancellationToken);
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(rented, clearArray: false);
		}
	}

	public static Task WriteFileStartAsync(Stream stream, FileTransferManifest manifest, CancellationToken cancellationToken)
	{
		manifest.Validate();
		return WriteJsonPacketAsync(stream, 4, manifest, 1048576, cancellationToken);
	}

	public static FileTransferManifest DecodeFileStart(RemoteWirePacket packet)
	{
		if (packet.Kind != 4)
		{
			throw new InvalidDataException("收到非文件清单数据包。");
		}
		try
		{
			FileTransferManifest? fileTransferManifest = JsonSerializer.Deserialize<FileTransferManifest>(packet.Payload, JsonOptions) ?? throw new InvalidDataException("文件传输清单为空。");
			fileTransferManifest.Validate();
			return fileTransferManifest;
		}
		catch (JsonException innerException)
		{
			throw new InvalidDataException("文件传输清单格式无效。", innerException);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(packet.Payload);
		}
	}

	public static Task WriteFileChunkAsync(Stream stream, Guid transferId, FileTransferChunk chunk, CancellationToken cancellationToken)
	{
		return WriteChunkPacketAsync(stream, FileChunkPacket, transferId, chunk, cancellationToken);
	}

	public static (Guid TransferId, FileTransferChunk Chunk) DecodeFileChunk(RemoteWirePacket packet)
	{
		return DecodeChunkPacket(packet, FileChunkPacket);
	}

	public static Task WriteReverseFileChunkAsync(Stream stream, Guid transferId, FileTransferChunk chunk, CancellationToken cancellationToken)
	{
		return WriteChunkPacketAsync(stream, ReverseFileChunkPacket, transferId, chunk, cancellationToken);
	}

	public static (Guid TransferId, FileTransferChunk Chunk) DecodeReverseFileChunk(RemoteWirePacket packet)
	{
		return DecodeChunkPacket(packet, ReverseFileChunkPacket);
	}

	private static async Task WriteChunkPacketAsync(Stream stream, byte packetKind, Guid transferId, FileTransferChunk chunk, CancellationToken cancellationToken)
	{
		if (transferId == Guid.Empty || chunk.Payload == null || chunk.Sha256 == null || chunk.Index < 0 || chunk.Payload.Length < 1 || chunk.Payload.Length > 1048576 || chunk.Sha256.Length != 32)
		{
			throw new InvalidDataException("文件分块格式无效。");
		}
		if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(chunk.Payload), chunk.Sha256))
		{
			throw new InvalidDataException("文件分块摘要与数据不匹配。");
		}
		int length = checked(60 + chunk.Payload.Length);
		await WritePacketHeaderAsync(stream, packetKind, length, cancellationToken);
		byte[] metadata = new byte[60];
		transferId.TryWriteBytes(metadata.AsSpan(0, 16));
		BinaryPrimitives.WriteInt64BigEndian(metadata.AsSpan(16, 8), chunk.Index);
		BinaryPrimitives.WriteInt32BigEndian(metadata.AsSpan(24, 4), chunk.Payload.Length);
		chunk.Sha256.CopyTo(metadata.AsSpan(28, 32));
		await stream.WriteAsync(metadata, cancellationToken);
		await stream.WriteAsync(chunk.Payload, cancellationToken);
		await stream.FlushAsync(cancellationToken);
		CryptographicOperations.ZeroMemory(metadata);
	}

	private static (Guid TransferId, FileTransferChunk Chunk) DecodeChunkPacket(RemoteWirePacket packet, byte expectedKind)
	{
		if (packet.Kind != expectedKind || packet.Payload.Length < 61)
		{
			throw new InvalidDataException("文件分块数据包无效。");
		}
		try
		{
			Guid guid = new Guid(packet.Payload.AsSpan(0, 16));
			long num = BinaryPrimitives.ReadInt64BigEndian(packet.Payload.AsSpan(16, 8));
			int num2 = BinaryPrimitives.ReadInt32BigEndian(packet.Payload.AsSpan(24, 4));
			if (guid == Guid.Empty || num < 0 || num2 < 1 || num2 > 1048576 || packet.Payload.Length != 60 + num2)
			{
				throw new InvalidDataException("文件分块长度或序号无效。");
			}
			byte[] array = packet.Payload.AsSpan(28, 32).ToArray();
			byte[] array2 = packet.Payload.AsSpan(60, num2).ToArray();
			if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(array2), array))
			{
				CryptographicOperations.ZeroMemory(array2);
				CryptographicOperations.ZeroMemory(array);
				throw new InvalidDataException("文件分块 SHA-256 校验失败。");
			}
			return (TransferId: guid, Chunk: new FileTransferChunk(num, array2, array));
		}
		finally
		{
			CryptographicOperations.ZeroMemory(packet.Payload);
		}
	}

	public static Task WriteFileControlAsync(Stream stream, RemoteFileTransferMessage message, CancellationToken cancellationToken)
	{
		return WriteJsonPacketAsync(stream, 6, message, 1048576, cancellationToken);
	}

	public static RemoteFileTransferMessage DecodeFileControl(RemoteWirePacket packet)
	{
		if (packet.Kind != 6)
		{
			throw new InvalidDataException("收到非文件传输控制数据包。");
		}
		try
		{
			return JsonSerializer.Deserialize<RemoteFileTransferMessage>(packet.Payload, JsonOptions) ?? throw new InvalidDataException("文件传输控制消息为空。");
		}
		catch (JsonException innerException)
		{
			throw new InvalidDataException("文件传输控制消息格式无效。", innerException);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(packet.Payload);
		}
	}

	public static Task WriteReverseFileControlAsync(Stream stream, RemoteReverseFileMessage message, CancellationToken cancellationToken)
	{
		return WriteJsonPacketAsync(stream, ReverseFileControlPacket, message, ReverseFileControlLimit, cancellationToken);
	}

	public static RemoteReverseFileMessage DecodeReverseFileControl(RemoteWirePacket packet)
	{
		if (packet.Kind != ReverseFileControlPacket)
		{
			throw new InvalidDataException("收到非反向文件控制数据包。");
		}
		try
		{
			return JsonSerializer.Deserialize<RemoteReverseFileMessage>(packet.Payload, JsonOptions) ?? throw new InvalidDataException("反向文件控制消息为空。");
		}
		catch (JsonException innerException)
		{
			throw new InvalidDataException("反向文件控制消息格式无效。", innerException);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(packet.Payload);
		}
	}

	public static async Task WriteAudioFrameAsync(Stream stream, RemoteAudioFrame frame, CancellationToken cancellationToken)
	{
		int pcmLen = frame.IsSilent ? 0 : (frame.PcmBytes?.Length ?? 0);
		int totalLen = checked(AudioMetadataLength + pcmLen);
		if (totalLen > AudioFrameLimit || frame.SampleRate < 8000 || frame.SampleRate > 192000 || frame.Channels < 1 || frame.Channels > 8 || frame.BitsPerSample != 16)
		{
			throw new InvalidDataException("音频帧参数超出传输限制。");
		}
		int packetTotal = checked(5 + totalLen);
		byte[] rented = ArrayPool<byte>.Shared.Rent(packetTotal);
		try
		{
			rented[0] = AudioFramePacket;
			BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(1, 4), totalLen);
			Span<byte> header = rented.AsSpan(5, AudioMetadataLength);
			BinaryPrimitives.WriteInt64BigEndian(header.Slice(0, 8), frame.Sequence);
			BinaryPrimitives.WriteInt64BigEndian(header.Slice(8, 8), frame.CapturedAtUtcTicks);
			BinaryPrimitives.WriteInt32BigEndian(header.Slice(16, 4), frame.SampleRate);
			BinaryPrimitives.WriteUInt16BigEndian(header.Slice(20, 2), (ushort)frame.Channels);
			BinaryPrimitives.WriteUInt16BigEndian(header.Slice(22, 2), (ushort)frame.BitsPerSample);
			BinaryPrimitives.WriteUInt16BigEndian(header.Slice(24, 2), (ushort)(frame.IsSilent ? 1 : 0));
			if (pcmLen > 0)
			{
				frame.PcmBytes!.AsSpan(0, pcmLen).CopyTo(rented.AsSpan(5 + AudioMetadataLength));
			}
			await stream.WriteAsync(rented.AsMemory(0, packetTotal), cancellationToken);
			await stream.FlushAsync(cancellationToken);
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(rented, clearArray: false);
		}
	}

	public static RemoteAudioFrame DecodeAudioFrame(RemoteWirePacket packet)
	{
		if (packet.Kind != AudioFramePacket || packet.Payload.Length < AudioMetadataLength)
		{
			throw new InvalidDataException("音频数据包格式无效。");
		}
		byte[] payload = packet.Payload;
		try
		{
			long sequence = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8));
			long capturedAt = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(8, 8));
			int sampleRate = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(16, 4));
			int channels = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(20, 2));
			int bits = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(22, 2));
			ushort flags = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(24, 2));
			bool isSilent = (flags & 1) != 0;
			if (sampleRate < 8000 || sampleRate > 192000 || channels < 1 || channels > 8 || bits != 16)
			{
				throw new InvalidDataException("音频流采样格式不受支持。");
			}
			byte[] pcmBytes = (isSilent || payload.Length == AudioMetadataLength)
				? Array.Empty<byte>()
				: payload.AsSpan(AudioMetadataLength).ToArray();
			return new RemoteAudioFrame(sequence, capturedAt, sampleRate, channels, bits, isSilent, pcmBytes);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(payload);
		}
	}

	public static async Task<RemoteWirePacket> ReadPacketAsync(Stream stream, CancellationToken cancellationToken)
	{
		byte[] header = new byte[5];
		await stream.ReadExactlyAsync(header, cancellationToken);
		byte kind = header[0];
		int num = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
		int limit = kind switch
		{
			VideoFramePacket or VideoPatchPacket => VideoFrameLimit,
			FileStartPacket or FileControlPacket => FileControlLimit,
			FileChunkPacket or ReverseFileChunkPacket => FileChunkLimit,
			AudioFramePacket => AudioFrameLimit,
			ReverseFileControlPacket => ReverseFileControlLimit,
			_ => ControlMessageLimit
		};
		bool invalidKind = kind < ControlPacket || kind > VideoPatchPacket;
		bool isChunkPacket = kind == FileChunkPacket || kind == ReverseFileChunkPacket;
		if (num < 0 || num > limit || invalidKind || (kind == SessionEndPacket && num != 0) || (kind != SessionEndPacket && num < 2) || (isChunkPacket && num < 61) || (kind == AudioFramePacket && num < AudioMetadataLength) || (kind == VideoPatchPacket && num < VideoPatchMetadataLength + 20))
		{
			throw new InvalidDataException("远程数据包头无效。");
		}
		byte[] payload = new byte[num];
		await stream.ReadExactlyAsync(payload, cancellationToken);
		return new RemoteWirePacket(kind, payload);
	}

	public static RemoteControlCommand DecodeControl(RemoteWirePacket packet)
	{
		if (packet.Kind != 1)
		{
			throw new InvalidDataException("收到非控制类数据包。");
		}
		try
		{
			return JsonSerializer.Deserialize<RemoteControlCommand>(packet.Payload, JsonOptions) ?? throw new InvalidDataException("远程控制消息为空。");
		}
		catch (JsonException innerException)
		{
			throw new InvalidDataException("远程控制消息格式无效。", innerException);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(packet.Payload);
		}
	}

	public static async Task WriteVideoPatchAsync(Stream stream, RemoteVideoPatchFrame patchFrame, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(patchFrame, nameof(patchFrame));
		if (patchFrame.FullWidth < 1 || patchFrame.FullWidth > 16384 || patchFrame.FullHeight < 1 || patchFrame.FullHeight > 16384 || patchFrame.Patches.Count < 1 || patchFrame.Patches.Count > 64)
		{
			throw new InvalidDataException("增量画面帧参数超出限制。");
		}
		int totalLen = VideoPatchMetadataLength;
		foreach (VideoPatchRect p in patchFrame.Patches)
		{
			if (p.Width < 1 || p.Height < 1 || p.X < 0 || p.Y < 0 || p.X + p.Width > patchFrame.FullWidth || p.Y + p.Height > patchFrame.FullHeight || p.JpegBytes == null || p.JpegBytes.Length < 1)
			{
				throw new InvalidDataException("增量画面区块参数无效。");
			}
			totalLen = checked(totalLen + 20 + p.JpegBytes.Length);
		}
		if (totalLen > VideoFrameLimit)
		{
			throw new InvalidDataException("增量画面帧超出传输限制。");
		}
		int packetTotal = checked(5 + totalLen);
		byte[] rented = ArrayPool<byte>.Shared.Rent(packetTotal);
		try
		{
			int offset = 0;
			rented[0] = VideoPatchPacket;
			BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(1, 4), totalLen);
			offset += 5;
			BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(offset, 8), patchFrame.Sequence);
			BinaryPrimitives.WriteInt64BigEndian(rented.AsSpan(offset + 8, 8), patchFrame.CapturedAtUtcTicks);
			BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(offset + 16, 4), patchFrame.FullWidth);
			BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(offset + 20, 4), patchFrame.FullHeight);
			BinaryPrimitives.WriteUInt16BigEndian(rented.AsSpan(offset + 24, 2), (ushort)patchFrame.Patches.Count);
			offset += VideoPatchMetadataLength;
			foreach (VideoPatchRect p in patchFrame.Patches)
			{
				BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(offset, 4), p.X);
				BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(offset + 4, 4), p.Y);
				BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(offset + 8, 4), p.Width);
				BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(offset + 12, 4), p.Height);
				BinaryPrimitives.WriteInt32BigEndian(rented.AsSpan(offset + 16, 4), p.JpegBytes.Length);
				offset += 20;
				p.JpegBytes.CopyTo(rented.AsSpan(offset));
				offset += p.JpegBytes.Length;
			}
			await stream.WriteAsync(rented.AsMemory(0, packetTotal), cancellationToken);
			await stream.FlushAsync(cancellationToken);
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(rented, clearArray: false);
		}
	}

	public static RemoteVideoPatchFrame DecodeVideoPatch(RemoteWirePacket packet)
	{
		if (packet.Kind != VideoPatchPacket || packet.Payload.Length < VideoPatchMetadataLength + 20)
		{
			throw new InvalidDataException("增量画面帧格式无效。");
		}
		byte[] payload = packet.Payload;
		try
		{
			long seq = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8));
			long ticks = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(8, 8));
			int fullW = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(16, 4));
			int fullH = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(20, 4));
			int count = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(24, 2));
			if (fullW < 1 || fullW > 16384 || fullH < 1 || fullH > 16384 || count < 1 || count > 64)
			{
				throw new InvalidDataException("增量画面尺寸或分块数量无效。");
			}
			List<VideoPatchRect> patches = new List<VideoPatchRect>(count);
			int offset = VideoPatchMetadataLength;
			for (int i = 0; i < count; i++)
			{
				if (offset + 20 > payload.Length)
				{
					throw new InvalidDataException("增量画面区块头截断。");
				}
				int x = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(offset, 4));
				int y = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(offset + 4, 4));
				int w = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(offset + 8, 4));
				int h = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(offset + 12, 4));
				int len = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(offset + 16, 4));
				offset += 20;
				if (w < 1 || h < 1 || x < 0 || y < 0 || x + w > fullW || y + h > fullH || len < 1 || offset + len > payload.Length)
				{
					throw new InvalidDataException("增量画面区块数据越界。");
				}
				byte[] jpeg = payload.AsSpan(offset, len).ToArray();
				offset += len;
				patches.Add(new VideoPatchRect(x, y, w, h, jpeg));
			}
			if (offset != payload.Length)
			{
				throw new InvalidDataException("增量画面数据包尾部存在多余字节。");
			}
			return new RemoteVideoPatchFrame(seq, ticks, fullW, fullH, patches);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(payload);
		}
	}

	public static RemoteVideoFrame DecodeFrame(RemoteWirePacket packet)
	{
		if (packet.Kind != 2 || packet.Payload.Length <= 24)
		{
			throw new InvalidDataException("远程画面帧格式无效。");
		}
		byte[] payload = packet.Payload;
		try
		{
			int num = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(16, 4));
			int num2 = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(20, 4));
			bool flag = ((num < 1 || num > 16384) ? true : false);
			bool flag2 = flag;
			if (!flag2)
			{
				bool flag3 = ((num2 < 1 || num2 > 16384) ? true : false);
				flag2 = flag3;
			}
			if (flag2)
			{
				throw new InvalidDataException("远程画面尺寸超出限制。");
			}
			return new RemoteVideoFrame(BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8)), BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(8, 8)), num, num2, payload.AsSpan(24).ToArray());
		}
		finally
		{
			CryptographicOperations.ZeroMemory(payload);
		}
	}

	public static async Task WriteSessionEndAsync(Stream stream, CancellationToken cancellationToken)
	{
		await WritePacketHeaderAsync(stream, 3, 0, cancellationToken);
		await stream.FlushAsync(cancellationToken);
	}

	private static async Task WritePacketHeaderAsync(Stream stream, byte kind, int length, CancellationToken cancellationToken)
	{
		byte[] array = new byte[5] { kind, 0, 0, 0, 0 };
		BinaryPrimitives.WriteInt32BigEndian(array.AsSpan(1, 4), length);
		await stream.WriteAsync(array, cancellationToken);
	}

	private static async Task WriteJsonPacketAsync<T>(Stream stream, byte kind, T message, int maximum, CancellationToken cancellationToken)
	{
		byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
		try
		{
			if (payload.Length < 2 || payload.Length > maximum)
			{
				throw new InvalidDataException("远程传输控制数据长度无效。");
			}
			await WritePacketHeaderAsync(stream, kind, payload.Length, cancellationToken);
			await stream.WriteAsync(payload, cancellationToken);
			await stream.FlushAsync(cancellationToken);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(payload);
		}
	}
}
