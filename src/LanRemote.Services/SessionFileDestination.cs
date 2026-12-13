using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.CSharp.RuntimeBinder;

namespace LanRemote.Services;

internal sealed class SessionFileDestination(Dispatcher? dispatcher) : IDisposable
{
	private readonly object _selectionGate = new object();

	private Guid _selectionId;

	private CancellationTokenSource? _selectionStop;

	private string? _directory;

	private Guid _destinationToken;

	public async Task<string> SelectAsync(Guid requestId, bool paste, CancellationToken sessionStop)
	{
		if (dispatcher == null || dispatcher.HasShutdownStarted)
		{
			throw new IOException("目标电脑当前没有可用的 Windows 桌面来选择文件夹。");
		}
		CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(sessionStop);
		try
		{
			stop.CancelAfter(TimeSpan.FromSeconds(90L));
			lock (_selectionGate)
			{
				_selectionId = requestId;
				_selectionStop = stop;
			}
			try
			{
				string text = await dispatcher.InvokeAsync<Task<string>>((Func<Task<string>>)(() => SelectOnDesktopAsync(paste, stop.Token)), (DispatcherPriority)9, stop.Token).Task.Unwrap();
				stop.Token.ThrowIfCancellationRequested();
				if (text == null)
				{
					throw new IOException("已取消选择目标文件夹。");
				}
				_directory = text;
				_destinationToken = requestId;
				return text;
			}
			catch (OperationCanceledException) when (!sessionStop.IsCancellationRequested)
			{
				throw new IOException("已取消选择，或等待目标文件夹超时。");
			}
			finally
			{
				lock (_selectionGate)
				{
					_selectionStop = null;
				}
			}
		}
		finally
		{
			if (stop != null)
			{
				((IDisposable)stop).Dispose();
			}
		}
	}

	public void Cancel(Guid id)
	{
		lock (_selectionGate)
		{
			if (_selectionId == id)
			{
				_selectionStop?.Cancel();
			}
		}
	}

	public string Resolve(Guid? token)
	{
		if (!token.HasValue)
		{
			return AppPreferencesStore.Shared.GetEffectiveReceiveDirectory();
		}
		Guid? guid = token;
		Guid destinationToken = _destinationToken;
		if (guid.HasValue && !(guid.GetValueOrDefault() != destinationToken) && _directory != null)
		{
			string text = ValidateLocalDirectory(_directory);
			if (text != null)
			{
				return text;
			}
		}
		throw new IOException("目标文件夹已更改或不可用，请重新选择。");
	}

	public void Dispose()
	{
		lock (_selectionGate)
		{
			_selectionStop?.Cancel();
		}
	}

	private static async Task<string?> SelectOnDesktopAsync(bool paste, CancellationToken stop)
	{
		stop.ThrowIfCancellationRequested();
		if (paste)
		{
			string foregroundFolder = GetForegroundFolder();
			if (foregroundFolder != null)
			{
				return foregroundFolder;
			}
		}
		ReceiveFolderWindow picker = new ReceiveFolderWindow(paste);
		TaskCompletionSource<string?> completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
		picker.Closed += (object? _, EventArgs _) =>
		{
			completion.TrySetResult(picker.SelectedDirectory);
		};
		using (stop.Register(() =>
		{
			((DispatcherObject)picker).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
			{
				if (picker.IsLoaded)
				{
					picker.Close();
				}
				completion.TrySetCanceled(stop);
			}), Array.Empty<object>());
		}))
		{
			picker.Show();
			picker.Activate();
			return await completion.Task;
		}
	}

	internal static string? ValidateLocalDirectory(string? path)
	{
		if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || path[1] != ':' || !Path.IsPathFullyQualified(path))
		{
			return null;
		}
		try
		{
			DirectoryInfo directoryInfo = new DirectoryInfo(Path.GetFullPath(path));
			bool flag = !directoryInfo.Exists;
			if (!flag)
			{
				DriveType driveType = new DriveInfo(directoryInfo.Root.FullName).DriveType;
				bool flag2 = (uint)(driveType - 2) <= 1u;
				flag = !flag2;
			}
			if (flag)
			{
				return null;
			}
			for (DirectoryInfo directoryInfo2 = directoryInfo; directoryInfo2 != null; directoryInfo2 = directoryInfo2.Parent)
			{
				if (directoryInfo2.LinkTarget != null)
				{
					return null;
				}
			}
			return directoryInfo.FullName;
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) ? true : false)
		{
			return null;
		}
	}

	internal static string? GetForegroundFolder()
	{
		nint foregroundWindow = GetForegroundWindow();
		if (foregroundWindow == IntPtr.Zero)
		{
			return null;
		}
		StringBuilder stringBuilder = new StringBuilder(64);
		GetClassName(foregroundWindow, stringBuilder, stringBuilder.Capacity);
		string text = stringBuilder.ToString();
		if ((text == "Progman" || text == "WorkerW") ? true : false)
		{
			return ValidateLocalDirectory(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
		}
		text = stringBuilder.ToString();
		if ((!(text == "CabinetWClass") && !(text == "ExploreWClass")) || 1 == 0)
		{
			return null;
		}
		try
		{
			Type typeFromProgID = Type.GetTypeFromProgID("Shell.Application");
			if ((object)typeFromProgID == null)
			{
				return null;
			}
			dynamic val = Activator.CreateInstance(typeFromProgID);
			dynamic val2 = val.Windows();
			HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			int num = Math.Min(128, (int)val2.Count);
			for (int i = 0; i < num; i++)
			{
				dynamic val3 = val2.Item(i);
				if ((object)val3 != null && foregroundWindow == new IntPtr((long)val3.HWND))
				{
					string text2 = ValidateLocalDirectory(val3.Document.Folder.Self.Path);
					if (text2 != null)
					{
						hashSet.Add(text2);
					}
				}
			}
			return (hashSet.Count == 1) ? hashSet.Single() : null;
		}
		catch (Exception ex) when ((ex is COMException || ex is RuntimeBinderException || ex is InvalidCastException) ? true : false)
		{
			return null;
		}
	}

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(nint window, StringBuilder className, int capacity);
}
