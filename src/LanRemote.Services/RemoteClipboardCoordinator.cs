using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using LanRemote.Models;
using WinForms = System.Windows.Forms;

namespace LanRemote.Services;

/// <summary>
/// 电脑 A（控制端）剪贴板协调器：负责接收各被控端（电脑 B 等）复制的文件清单，
/// 中小文件自动静默预拉取并写入本机 Windows 剪贴板（直接原生 Ctrl+V / 右键粘贴），
/// 大文件或尚未缓存完成时在电脑 A 资源管理器/桌面按 Ctrl+V 直接拉取到当前目标文件夹。
/// </summary>
internal sealed class RemoteClipboardCoordinator
{
	public static RemoteClipboardCoordinator Shared { get; } = new RemoteClipboardCoordinator();

	private const long ImmediatePrefetchMaxBytes = 24L * 1024 * 1024;

	private const long AutoCacheMaxBytes = 128L * 1024 * 1024;

	private const int AutoCacheMaxFiles = 500;

	private const int WhKeyboardLl = 13;

	private const int WmKeyDown = 0x0100;

	private const int WmSysKeyDown = 0x0104;

	private const int VkControl = 0x11;

	private const int VkMenu = 0x12;

	private const int VkLWin = 0x5B;

	private const int VkRWin = 0x5C;

	private const int VkV = 0x56;

	private const int LlkfInjected = 0x10;

	private const uint ShcneUpdateDir = 0x00001000;

	private const uint ShcnfPathW = 0x0005;

	private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

	[StructLayout(LayoutKind.Sequential)]
	private struct KbdLlHookStruct
	{
		public uint VkCode;
		public uint ScanCode;
		public uint Flags;
		public uint Time;
		public nuint DwExtraInfo;
	}

	internal sealed class WindowRegistration
	{
		public required Window Window { get; init; }
		public required nint Handle { get; init; }
		public required RemoteControlClient Client { get; init; }
		public required Action<string, double?, bool> StatusUpdater { get; init; }
		public required Action<bool, string?> OfferBannerUpdater { get; init; }
	}

	private sealed class ActiveRemoteOffer
	{
		public required Guid BatchId { get; init; }
		public required RemoteControlClient Client { get; init; }
		public required WindowRegistration Registration { get; init; }
		public required List<RemoteClipboardFileEntry> Items { get; init; }
		public required long TotalBytes { get; init; }
		public required uint BaselineClipboardSeq { get; init; }
		public bool ReadyInClipboard { get; set; }
		public bool CachingStarted { get; set; }
		public CancellationTokenSource? PullCts { get; set; }
		public Task? PullTask { get; set; }
	}

	private readonly object _gate = new object();

	private readonly List<WindowRegistration> _registrations = new List<WindowRegistration>();

	private readonly string _cacheRoot = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"LanRemote",
		"ClipboardCache");

	private Dispatcher? _dispatcher;

	private ActiveRemoteOffer? _activeOffer;

	private nint _keyboardHook;

	private LowLevelKeyboardProc? _hookProcDelegate;

	private uint _lastWrittenClipboardSeq;

	private RemoteClipboardCoordinator()
	{
		CleanupOldCacheDirectories(keepCount: 2);
	}

	public void RegisterWindow(WindowRegistration registration)
	{
		lock (_gate)
		{
			_dispatcher ??= registration.Window.Dispatcher;
			_registrations.RemoveAll((WindowRegistration r) => ReferenceEquals(r.Window, registration.Window));
			_registrations.Add(registration);
		}
	}

	public void UnregisterWindow(Window window, RemoteControlClient? client)
	{
		ActiveRemoteOffer? offerToCancel = null;
		bool noWindowsLeft;
		lock (_gate)
		{
			_registrations.RemoveAll((WindowRegistration r) => ReferenceEquals(r.Window, window));
			if (_activeOffer != null && (ReferenceEquals(_activeOffer.Registration.Window, window) || (client != null && ReferenceEquals(_activeOffer.Client, client))))
			{
				offerToCancel = _activeOffer;
				_activeOffer = null;
			}
			noWindowsLeft = _registrations.Count == 0;
		}
		if (offerToCancel != null)
		{
			CancelOfferPull(offerToCancel);
		}
		UpdateKeyboardHookState();
		if (noWindowsLeft)
		{
			// 保留最近 2 批缓存，防止用户关闭远控窗口后再回本地文件夹按 Ctrl+V 时找不到缓存文件
			CleanupOldCacheDirectories(keepCount: 2);
		}
	}

	/// <summary>
	/// 当某控制端窗口失去焦点（用户切回本地电脑 A 操作其他程序/文件夹）时触发。
	/// </summary>
	public void NotifyWindowDeactivated(Window window)
	{
		ActiveRemoteOffer? offerToPrefetch = null;
		lock (_gate)
		{
			if (_activeOffer != null && ReferenceEquals(_activeOffer.Registration.Window, window) && !_activeOffer.ReadyInClipboard && !_activeOffer.CachingStarted && CanAutoCache(_activeOffer))
			{
				if (IsLocalClipboardOverwritten(_activeOffer))
				{
					ClearActiveOfferLocked();
				}
				else
				{
					_activeOffer.CachingStarted = true;
					offerToPrefetch = _activeOffer;
				}
			}
		}
		if (offerToPrefetch != null)
		{
			StartCachePull(offerToPrefetch);
		}
		UpdateKeyboardHookState();
	}

	/// <summary>
	/// 当控制端自身向本地剪贴板写入文本或内容时，更新基准序号以避免误判为本地新复制文件覆盖，或主动失效旧文件通告。
	/// </summary>
	public void NotifyLocalClipboardWrittenFromRemoteText()
	{
		ActiveRemoteOffer? offerToCancel = null;
		lock (_gate)
		{
			_lastWrittenClipboardSeq = ClipboardFileCollector.GetClipboardSequenceNumber();
			if (_activeOffer != null)
			{
				offerToCancel = _activeOffer;
				_activeOffer = null;
			}
		}
		if (offerToCancel != null)
		{
			CancelOfferPull(offerToCancel);
			offerToCancel.Registration.OfferBannerUpdater(false, null);
		}
		UpdateKeyboardHookState();
	}

	/// <summary>
	/// 收到被控端复制文件通告时调用。
	/// </summary>
	public void PublishRemoteOffer(Window window, RemoteControlClient client, RemoteReverseFileMessage offer)
	{
		if (offer.BatchId == Guid.Empty || offer.Items == null || offer.Items.Count == 0)
		{
			return;
		}
		WindowRegistration? reg;
		ActiveRemoteOffer? previousOffer = null;
		ActiveRemoteOffer newOffer;
		lock (_gate)
		{
			_dispatcher ??= window.Dispatcher;
			reg = _registrations.FirstOrDefault((WindowRegistration r) => ReferenceEquals(r.Window, window) && ReferenceEquals(r.Client, client));
			if (reg == null)
			{
				return;
			}
			previousOffer = _activeOffer;
			uint seq = ClipboardFileCollector.GetClipboardSequenceNumber();
			newOffer = new ActiveRemoteOffer
			{
				BatchId = offer.BatchId,
				Client = client,
				Registration = reg,
				Items = offer.Items,
				TotalBytes = offer.TotalBytes,
				BaselineClipboardSeq = seq
			};
			_activeOffer = newOffer;
		}

		if (previousOffer != null)
		{
			CancelOfferPull(previousOffer);
			if (!ReferenceEquals(previousOffer.Registration.Window, window))
			{
				previousOffer.Registration.OfferBannerUpdater(false, null);
			}
		}

		string summary = FormatOfferSummary(newOffer.Items, newOffer.TotalBytes);
		reg.OfferBannerUpdater(true, summary);

		if (newOffer.TotalBytes <= ImmediatePrefetchMaxBytes && newOffer.Items.Count <= AutoCacheMaxFiles)
		{
			lock (_gate)
			{
				if (ReferenceEquals(_activeOffer, newOffer))
				{
					newOffer.CachingStarted = true;
				}
			}
			StartCachePull(newOffer);
		}
		else if (CanAutoCache(newOffer))
		{
			reg.StatusUpdater($"远程已复制 {summary} · 切回本机或直接 Ctrl+V 粘贴", null, false);
		}
		else
		{
			reg.StatusUpdater($"远程已复制大文件 {summary} · 到本机文件夹按 Ctrl+V 直接粘贴", null, false);
		}

		UpdateKeyboardHookState();
	}

	/// <summary>
	/// 手动弹出本机文件夹选择器并保存当前远程复制的文件（供工具栏按钮调用）。
	/// </summary>
	public async Task SaveCurrentOfferWithDialogAsync(Window ownerWindow)
	{
		ActiveRemoteOffer? offer;
		lock (_gate)
		{
			offer = _activeOffer;
		}
		if (offer == null || !ReferenceEquals(offer.Registration.Window, ownerWindow))
		{
			return;
		}
		using WinForms.FolderBrowserDialog dialog = new WinForms.FolderBrowserDialog
		{
			Description = "选择要保存远程复制文件的本机文件夹",
			UseDescriptionForTitle = true,
			ShowNewFolderButton = true
		};
		nint ownerHandle = new WindowInteropHelper(ownerWindow).Handle;
		WinForms.DialogResult result = ownerHandle != IntPtr.Zero
			? dialog.ShowDialog(new Win32WindowAdapter(ownerHandle))
			: dialog.ShowDialog();
		if (result != WinForms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
		{
			return;
		}
		await PullOfferToFolderAsync(offer, dialog.SelectedPath, writeToClipboardInstead: false);
	}

	/// <summary>
	/// 取消当前正在进行的反向文件拉取。
	/// </summary>
	public void CancelActivePullForWindow(Window window)
	{
		ActiveRemoteOffer? offer = null;
		lock (_gate)
		{
			if (_activeOffer != null && ReferenceEquals(_activeOffer.Registration.Window, window))
			{
				offer = _activeOffer;
			}
		}
		if (offer != null)
		{
			CancelOfferPull(offer);
			offer.Registration.StatusUpdater("已取消拉取远程复制的文件", null, false);
		}
	}

	private static bool CanAutoCache(ActiveRemoteOffer offer)
	{
		return offer.TotalBytes <= AutoCacheMaxBytes && offer.Items.Count <= AutoCacheMaxFiles;
	}

	private bool IsLocalClipboardOverwritten(ActiveRemoteOffer offer)
	{
		uint currentSeq = ClipboardFileCollector.GetClipboardSequenceNumber();
		if (currentSeq == 0)
		{
			return false;
		}
		return currentSeq != offer.BaselineClipboardSeq && currentSeq != _lastWrittenClipboardSeq;
	}

	private void ClearActiveOfferLocked()
	{
		if (_activeOffer != null)
		{
			CancelOfferPull(_activeOffer);
			_activeOffer.Registration.OfferBannerUpdater(false, null);
			_activeOffer = null;
		}
	}

	private static void CancelOfferPull(ActiveRemoteOffer offer)
	{
		try
		{
			offer.PullCts?.Cancel();
		}
		catch
		{
		}
	}

	private void StartCachePull(ActiveRemoteOffer offer)
	{
		string batchDir = Path.Combine(_cacheRoot, offer.BatchId.ToString("N"));
		_ = PullOfferToFolderAsync(offer, batchDir, writeToClipboardInstead: true);
	}

	private async Task PullOfferToFolderAsync(ActiveRemoteOffer offer, string destinationFolder, bool writeToClipboardInstead)
	{
		CancellationTokenSource? oldCts = null;
		Task? oldTask = null;
		CancellationTokenSource pullCts = new CancellationTokenSource();
		lock (_gate)
		{
			if (!ReferenceEquals(_activeOffer, offer))
			{
				pullCts.Dispose();
				return;
			}
			oldCts = offer.PullCts;
			oldTask = offer.PullTask;
			offer.PullCts = pullCts;
		}

		if (oldCts != null)
		{
			try
			{
				oldCts.Cancel();
			}
			catch
			{
			}
			if (oldTask != null)
			{
				try
				{
					await oldTask;
				}
				catch
				{
				}
			}
			oldCts.Dispose();
		}

		CancellationToken token = pullCts.Token;
		Task runTask = Task.Run(async () =>
		{
			try
			{
				if (writeToClipboardInstead)
				{
					await Task.Delay(150, token);
					Directory.CreateDirectory(destinationFolder);
				}

				long startedTicks = Stopwatch.GetTimestamp();
				long completedPrefixBytes = 0L;
				long totalBytes = Math.Max(1L, offer.TotalBytes);
				List<string> savedFiles = new List<string>(offer.Items.Count);
				HashSet<string> topLevelDropPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

				for (int i = 0; i < offer.Items.Count; i++)
				{
					token.ThrowIfCancellationRequested();
					RemoteClipboardFileEntry entry = offer.Items[i];
					string fileName = Path.GetFileName(entry.RelativePath);
					string prefix = $"{i + 1}/{offer.Items.Count}";
					offer.Registration.StatusUpdater(
						writeToClipboardInstead
							? $"正在准备本机剪贴板 ({prefix})：{fileName}…"
							: $"正在粘贴到本地 ({prefix})：{fileName}…",
						offer.TotalBytes == 0 ? 100.0 : Math.Clamp((double)completedPrefixBytes * 100.0 / totalBytes, 0.0, 99.0),
						true);

					long baseBytes = completedPrefixBytes;
					Progress<long> progress = new Progress<long>((long fileReceived) =>
					{
						if (token.IsCancellationRequested)
						{
							return;
						}
						long overall = baseBytes + fileReceived;
						double pct = offer.TotalBytes == 0 ? 100.0 : Math.Clamp((double)overall * 100.0 / totalBytes, 0.0, 100.0);
						double secs = Math.Max(0.1, Stopwatch.GetElapsedTime(startedTicks).TotalSeconds);
						long speed = (long)(overall / secs);
						offer.Registration.StatusUpdater(
							$"{(writeToClipboardInstead ? "缓存剪贴板" : "粘贴到本机")} {prefix} · {fileName} · {(int)pct}% · {FormatBytes(speed)}/s",
							pct,
							true);
					});

					string saved = await offer.Client.PullClipboardFileAsync(
						offer.BatchId,
						entry,
						destinationFolder,
						cleanupReceipt: true,
						progress,
						token);
					savedFiles.Add(saved);
					completedPrefixBytes += entry.Length;

					string topPath = Path.Combine(destinationFolder, entry.TopLevelName);
					if (File.Exists(topPath) || Directory.Exists(topPath))
					{
						topLevelDropPaths.Add(topPath);
					}
					else
					{
						topLevelDropPaths.Add(saved);
					}
				}

				if (writeToClipboardInstead)
				{
					bool stillValid;
					lock (_gate)
					{
						stillValid = ReferenceEquals(_activeOffer, offer) && !IsLocalClipboardOverwritten(offer);
					}
					if (!stillValid)
					{
						return;
					}

					Dispatcher? dispatcher = _dispatcher;
					if (dispatcher != null && !dispatcher.HasShutdownStarted)
					{
						await dispatcher.InvokeAsync(() =>
						{
							lock (_gate)
							{
								if (!ReferenceEquals(_activeOffer, offer) || IsLocalClipboardOverwritten(offer))
								{
									return;
								}
							}
							try
							{
								StringCollection dropList = new StringCollection();
								foreach (string p in topLevelDropPaths)
								{
									dropList.Add(p);
								}
								Clipboard.SetFileDropList(dropList);
								uint newSeq = ClipboardFileCollector.GetClipboardSequenceNumber();
								lock (_gate)
								{
									_lastWrittenClipboardSeq = newSeq;
									if (ReferenceEquals(_activeOffer, offer))
									{
										offer.ReadyInClipboard = true;
									}
								}
								offer.Registration.StatusUpdater("远程复制的文件已同步到本机剪贴板，可直接在本机文件夹按 Ctrl+V 粘贴", null, false);
							}
							catch (Exception ex)
							{
								offer.Registration.StatusUpdater("写入本机剪贴板失败：" + ex.Message + " · 可到本机文件夹按 Ctrl+V 直接拉取", null, false);
							}
						}, DispatcherPriority.Normal, token).Task;
					}
					UpdateKeyboardHookState();
					CleanupOldCacheDirectories(keepCount: 2, preserveBatchId: offer.BatchId);
				}
				else
				{
					NotifyExplorerDirectoryUpdated(destinationFolder);
					UpdateKeyboardHookState();
					string firstName = savedFiles.Count == 1
						? Path.GetFileName(savedFiles[0])
						: $"{Path.GetFileName(savedFiles[0])} 等 {savedFiles.Count} 项";
					ActivityHistoryStore.RecordTransfer(
						"接收",
						offer.Client.Session.DeviceName,
						firstName,
						offer.TotalBytes,
						destinationFolder,
						$"跨机 Ctrl+V 粘贴成功（{savedFiles.Count} 个文件）",
						true);
					offer.Registration.StatusUpdater($"已粘贴 {savedFiles.Count} 个文件到 {destinationFolder}（可继续在其他文件夹按 Ctrl+V 粘贴）", null, false);
				}
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
			}
			catch (Exception ex)
			{
				offer.Registration.StatusUpdater("拉取远程复制文件失败：" + ex.Message, null, false);
			}
			finally
			{
				lock (_gate)
				{
					if (ReferenceEquals(offer.PullCts, pullCts))
					{
						offer.PullCts = null;
						offer.PullTask = null;
					}
				}
				pullCts.Dispose();
			}
		}, CancellationToken.None);

		lock (_gate)
		{
			if (ReferenceEquals(offer.PullCts, pullCts))
			{
				offer.PullTask = runTask;
			}
		}
		await runTask;
	}

	private void UpdateKeyboardHookState()
	{
		bool shouldHook;
		lock (_gate)
		{
			shouldHook = _activeOffer != null && !_activeOffer.ReadyInClipboard && !IsLocalClipboardOverwritten(_activeOffer);
		}
		Dispatcher? dispatcher = _dispatcher;
		if (dispatcher == null || dispatcher.HasShutdownStarted)
		{
			return;
		}
		if (dispatcher.CheckAccess())
		{
			ApplyHookOnUiThread(shouldHook);
		}
		else
		{
			dispatcher.BeginInvoke((Action)(() => ApplyHookOnUiThread(shouldHook)));
		}
	}

	private void ApplyHookOnUiThread(bool shouldHook)
	{
		if (shouldHook && _keyboardHook == IntPtr.Zero)
		{
			_hookProcDelegate ??= LowLevelKeyboardCallback;
			using Process currentProcess = Process.GetCurrentProcess();
			using ProcessModule? module = currentProcess.MainModule;
			nint hMod = module != null ? GetModuleHandle(module.ModuleName) : IntPtr.Zero;
			_keyboardHook = SetWindowsHookEx(WhKeyboardLl, _hookProcDelegate, hMod, 0u);
		}
		else if (!shouldHook && _keyboardHook != IntPtr.Zero)
		{
			UnhookWindowsHookEx(_keyboardHook);
			_keyboardHook = IntPtr.Zero;
		}
	}

	private nint LowLevelKeyboardCallback(int nCode, nint wParam, nint lParam)
	{
		if (nCode >= 0 && (wParam == WmKeyDown || wParam == WmSysKeyDown))
		{
			KbdLlHookStruct kbd = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
			if (kbd.VkCode == VkV && (kbd.Flags & LlkfInjected) == 0)
			{
				bool ctrlDown = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
				bool altDown = (GetAsyncKeyState(VkMenu) & 0x8000) != 0;
				bool winDown = (GetAsyncKeyState(VkLWin) & 0x8000) != 0 || (GetAsyncKeyState(VkRWin) & 0x8000) != 0;
				if (ctrlDown && !altDown && !winDown)
				{
					ActiveRemoteOffer? candidate = null;
					bool isOurRemoteWindowActive = false;
					nint fg = GetForegroundWindow();
					lock (_gate)
					{
						if (_activeOffer != null && !_activeOffer.ReadyInClipboard)
						{
							if (IsLocalClipboardOverwritten(_activeOffer))
							{
								ClearActiveOfferLocked();
							}
							else
							{
								candidate = _activeOffer;
								isOurRemoteWindowActive = fg != IntPtr.Zero && _registrations.Any((WindowRegistration r) => r.Handle == fg);
							}
						}
					}

					if (candidate != null && !isOurRemoteWindowActive && IsForegroundExplorerOrDesktop())
					{
						_dispatcher?.BeginInvoke((Action)(() => _ = HandleForegroundDirectPasteAsync(candidate)));
						return 1;
					}
				}
			}
		}
		return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
	}

	private async Task HandleForegroundDirectPasteAsync(ActiveRemoteOffer offer)
	{
		lock (_gate)
		{
			if (!ReferenceEquals(_activeOffer, offer) || offer.ReadyInClipboard)
			{
				return;
			}
		}
		string? targetFolder = SessionFileDestination.GetForegroundFolder();
		if (string.IsNullOrWhiteSpace(targetFolder))
		{
			await SaveCurrentOfferWithDialogAsync(offer.Registration.Window);
			return;
		}
		await PullOfferToFolderAsync(offer, targetFolder, writeToClipboardInstead: false);
	}

	private static bool IsForegroundExplorerOrDesktop()
	{
		nint hwnd = GetForegroundWindow();
		if (hwnd == IntPtr.Zero)
		{
			return false;
		}
		StringBuilder className = new StringBuilder(64);
		if (GetClassName(hwnd, className, className.Capacity) <= 0)
		{
			return false;
		}
		string name = className.ToString();
		return name == "CabinetWClass" || name == "ExploreWClass" || name == "Progman" || name == "WorkerW";
	}

	private static void NotifyExplorerDirectoryUpdated(string folderPath)
	{
		try
		{
			nint ptr = Marshal.StringToHGlobalUni(folderPath);
			try
			{
				SHChangeNotify(ShcneUpdateDir, ShcnfPathW, ptr, IntPtr.Zero);
			}
			finally
			{
				Marshal.FreeHGlobal(ptr);
			}
		}
		catch
		{
		}
	}

	private void CleanupOldCacheDirectories(int keepCount, Guid? preserveBatchId = null)
	{
		try
		{
			if (!Directory.Exists(_cacheRoot))
			{
				return;
			}
			string? preserveName = preserveBatchId?.ToString("N");
			DirectoryInfo[] dirs = new DirectoryInfo(_cacheRoot)
				.EnumerateDirectories()
				.OrderByDescending((DirectoryInfo d) => d.CreationTimeUtc)
				.ToArray();
			int kept = 0;
			foreach (DirectoryInfo dir in dirs)
			{
				if (preserveName != null && dir.Name.Equals(preserveName, StringComparison.OrdinalIgnoreCase))
				{
					kept++;
					continue;
				}
				if (kept < keepCount)
				{
					kept++;
					continue;
				}
				try
				{
					dir.Delete(recursive: true);
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
	}

	private static string FormatOfferSummary(List<RemoteClipboardFileEntry> items, long totalBytes)
	{
		if (items.Count == 1)
		{
			return $"{items[0].TopLevelName} ({FormatBytes(totalBytes)})";
		}
		int topCount = items.Select((RemoteClipboardFileEntry i) => i.TopLevelName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
		return $"{topCount} 项（共 {items.Count} 个文件，{FormatBytes(totalBytes)}）";
	}

	private static string FormatBytes(long bytes)
	{
		if (bytes < 1024)
		{
			return $"{bytes} B";
		}
		if (bytes < 1048576)
		{
			return $"{bytes / 1024.0:0.0} KB";
		}
		if (bytes < 1073741824)
		{
			return $"{bytes / 1048576.0:0.0} MB";
		}
		return $"{bytes / 1073741824.0:0.00} GB";
	}

	private sealed class Win32WindowAdapter(nint handle) : WinForms.IWin32Window
	{
		public nint Handle { get; } = handle;
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool UnhookWindowsHookEx(nint hhk);

	[DllImport("user32.dll")]
	private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int vKey);

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern nint GetModuleHandle(string? lpModuleName);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	private static extern void SHChangeNotify(uint wEventId, uint uFlags, nint dwItem1, nint dwItem2);
}
