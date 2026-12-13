using System;
using System.CodeDom.Compiler;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace LanRemote;

public class App : Application
{
	private const string MutexName = "Local\\LanRemote_2B837011_57A0_4B82_9D18_7BA22888715E";

	private Mutex? _instanceMutex;

	private bool _ownsMutex;

	private void App_OnStartup(object sender, StartupEventArgs e)
	{
		if (LanRemote.Services.AppUpdateService.TryHandleApplyUpdateArgs(e.Args))
		{
			Shutdown();
			return;
		}
		bool waitPrevious = e.Args.Any((string argument) => argument.Equals("--wait-instance", StringComparison.OrdinalIgnoreCase));
		long waitDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 6L;
		while (true)
		{
			_instanceMutex = new Mutex(initiallyOwned: true, "Local\\LanRemote_2B837011_57A0_4B82_9D18_7BA22888715E", out _ownsMutex);
			if (_ownsMutex || !waitPrevious || Stopwatch.GetTimestamp() >= waitDeadline)
			{
				break;
			}
			_instanceMutex.Dispose();
			_instanceMutex = null;
			Thread.Sleep(60);
		}
		if (!_ownsMutex)
		{
			ActivateExistingWindow();
			Shutdown();
			return;
		}
		Exit += (object _, ExitEventArgs _) =>
		{
			LanRemote.Services.RemoteAudioMixerPlayer.Shared.Dispose();
			if (_ownsMutex)
			{
				_instanceMutex?.ReleaseMutex();
				_ownsMutex = false;
			}
			_instanceMutex?.Dispose();
		};
		MainWindow mainWindow = (MainWindow)(MainWindow = new MainWindow());
		mainWindow.Show();
		if (e.Args.Any((string argument) => argument.Equals("--minimized", StringComparison.OrdinalIgnoreCase)))
		{
			mainWindow.HideToTray();
		}
	}

	private static void ActivateExistingWindow()
	{
		nint num = FindWindow(null, "邻控 · 局域网远程");
		if (num != IntPtr.Zero)
		{
			uint restoreMsg = RegisterWindowMessage("LanRemote_RestoreMainWindow_8A91C3");
			if (restoreMsg != 0u)
			{
				PostMessage(num, restoreMsg, IntPtr.Zero, IntPtr.Zero);
			}
			ShowWindow(num, 9);
			SetForegroundWindow(num);
		}
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindWindowW")]
	private static extern nint FindWindow(string? className, string windowName);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")]
	private static extern uint RegisterWindowMessage(string lpString);

	[DllImport("user32.dll", EntryPoint = "PostMessageW")]
	private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(nint window, int command);

	[DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(nint window);

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "10.0.16.0")]
	public void InitializeComponent()
	{
		Startup += App_OnStartup;
	}

	[STAThread]
	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "10.0.16.0")]
	public static void Main()
	{
		App app = new App();
		app.InitializeComponent();
		app.Run();
	}
}
