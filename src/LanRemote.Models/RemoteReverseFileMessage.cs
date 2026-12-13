using System;
using System.Collections.Generic;

namespace LanRemote.Models;

/// <summary>
/// 远程剪贴板中可供拉取的单个文件条目元数据。
/// </summary>
public sealed record RemoteClipboardFileEntry(
	int Index,
	string RelativePath,
	string TopLevelName,
	long Length,
	DateTime LastWriteTimeUtc);

/// <summary>
/// 反向文件剪贴板通告与拉取控制消息（支持电脑 B 复制文件后由电脑 A 拉取）。
/// </summary>
public sealed record RemoteReverseFileMessage(
	string Type,
	Guid BatchId,
	Guid TransferId,
	int ItemIndex = -1,
	long Index = -1L,
	int TotalChunks = 0,
	long ReceivedBytes = 0L,
	long TotalBytes = 0L,
	string? ResumeBitmapBase64 = null,
	string? Message = null,
	List<RemoteClipboardFileEntry>? Items = null,
	FileTransferManifest? Manifest = null);
