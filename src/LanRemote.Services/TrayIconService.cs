using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LanRemote.Services;

public sealed class TrayIconService : IDisposable
{
	private const string RunKeyPath = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";

	private const string RunValueName = "LanRemote";

	private readonly Icon _iconImage;

	private readonly NotifyIcon _notifyIcon;

	private readonly ToolStripMenuItem _startupItem;

	private bool _updatingStartupCheck;

	public event Action? OpenRequested;

	public event Action? ExitRequested;

	public TrayIconService()
	{
		string text = Path.Combine(AppContext.BaseDirectory, "Assets", "LanRemote.ico");
		_iconImage = (File.Exists(text) ? new Icon(text) : ((Icon)SystemIcons.Application.Clone()));
		ContextMenuStrip contextMenuStrip = new ContextMenuStrip();
		ToolStripMenuItem toolStripMenuItem = new ToolStripMenuItem("打开邻控");
		toolStripMenuItem.Click += (object? _, EventArgs _) =>
		{
			OpenRequested?.Invoke();
		};
		contextMenuStrip.Items.Add(toolStripMenuItem);
		contextMenuStrip.Items.Add(new ToolStripSeparator());
		_startupItem = new ToolStripMenuItem("开机启动")
		{
			CheckOnClick = true,
			Checked = IsStartupEnabled()
		};
		_startupItem.CheckedChanged += StartupItem_CheckedChanged;
		contextMenuStrip.Items.Add(_startupItem);
		contextMenuStrip.Items.Add(new ToolStripSeparator());
		ToolStripMenuItem toolStripMenuItem2 = new ToolStripMenuItem("退出邻控");
		toolStripMenuItem2.Click += (object? _, EventArgs _) =>
		{
			ExitRequested?.Invoke();
		};
		contextMenuStrip.Items.Add(toolStripMenuItem2);
		_notifyIcon = new NotifyIcon
		{
			Icon = _iconImage,
			Text = "邻控 · 局域网远程",
			ContextMenuStrip = contextMenuStrip,
			Visible = true
		};
		_notifyIcon.MouseDoubleClick += (object? _, MouseEventArgs e) =>
		{
			if (e.Button == MouseButtons.Left)
			{
				OpenRequested?.Invoke();
			}
		};
	}

	public void NotifyHidden()
	{
		_notifyIcon.ShowBalloonTip(1500, "邻控已常驻", "程序仍在后台运行，双击托盘图标可打开。", ToolTipIcon.Info);
	}

	public void NotifyFileReceived(string fileName)
	{
		string text = new string((from character in Path.GetFileName(fileName)
			where !char.IsControl(character)
			select character).Take(48).ToArray());
		_notifyIcon.ShowBalloonTip(3500, "文件已接收", text + " 已保存到 文档\\LanRemoteReceived。", ToolTipIcon.Info);
	}

	public void Dispose()
	{
		_notifyIcon.Visible = false;
		_notifyIcon.Dispose();
		_iconImage.Dispose();
	}

	private void StartupItem_CheckedChanged(object? sender, EventArgs e)
	{
		if (_updatingStartupCheck)
		{
			return;
		}
		try
		{
			SetStartupEnabled(_startupItem.Checked);
		}
		catch (Exception ex)
		{
			_updatingStartupCheck = true;
			_startupItem.Checked = !_startupItem.Checked;
			_updatingStartupCheck = false;
			System.Windows.MessageBox.Show("无法更新开机启动设置：" + ex.Message, "邻控", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
	}

	private static bool IsStartupEnabled()
	{
		try
		{
			using RegistryKey registryKey = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Run", writable: false);
			string text = registryKey?.GetValue("LanRemote") as string;
			string processPath = Environment.ProcessPath;
			return !string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(processPath) && text.Contains(processPath, StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private static void SetStartupEnabled(bool enabled)
	{
		using RegistryKey registryKey = Registry.CurrentUser.CreateSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Run", writable: true) ?? throw new InvalidOperationException("无法打开当前用户的开机启动项。");
		if (enabled)
		{
			string text = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定邻控程序路径。");
			registryKey.SetValue("LanRemote", "\"" + text + "\" --minimized", RegistryValueKind.String);
		}
		else
		{
			registryKey.DeleteValue("LanRemote", throwOnMissingValue: false);
		}
	}
}
