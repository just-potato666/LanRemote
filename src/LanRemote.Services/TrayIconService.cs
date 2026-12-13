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
	private readonly Icon _iconImage;

	private readonly ContextMenuStrip _contextMenu;

	private readonly NotifyIcon _notifyIcon;

	private readonly ToolStripMenuItem _startupItem;

	private readonly System.Threading.SynchronizationContext? _uiSyncContext;

	private readonly int _uiThreadId;

	private bool _updatingStartupCheck;

	private bool _disposed;

	public event Action? OpenRequested;

	public event Action? ExitRequested;

	public TrayIconService()
	{
		_uiSyncContext = System.Threading.SynchronizationContext.Current;
		_uiThreadId = Environment.CurrentManagedThreadId;
		string text = Path.Combine(AppContext.BaseDirectory, "Assets", "LanRemote.ico");
		_iconImage = (File.Exists(text) ? new Icon(text) : ((Icon)SystemIcons.Application.Clone()));
		_contextMenu = new ContextMenuStrip();
		ToolStripMenuItem toolStripMenuItem = new ToolStripMenuItem("打开邻控");
		toolStripMenuItem.Click += (object? _, EventArgs _) =>
		{
			OpenRequested?.Invoke();
		};
		_contextMenu.Items.Add(toolStripMenuItem);
		_contextMenu.Items.Add(new ToolStripSeparator());
		_startupItem = new ToolStripMenuItem("开机启动")
		{
			CheckOnClick = true,
			Checked = AppPreferencesStore.IsAutoStartEnabled()
		};
		_startupItem.CheckedChanged += StartupItem_CheckedChanged;
		AppPreferencesStore.AutoStartChanged += OnExternalAutoStartChanged;
		_contextMenu.Items.Add(_startupItem);
		_contextMenu.Items.Add(new ToolStripSeparator());
		ToolStripMenuItem toolStripMenuItem2 = new ToolStripMenuItem("退出邻控");
		toolStripMenuItem2.Click += (object? _, EventArgs _) =>
		{
			ExitRequested?.Invoke();
		};
		_contextMenu.Items.Add(toolStripMenuItem2);
		_notifyIcon = new NotifyIcon
		{
			Icon = _iconImage,
			Text = "邻控 · 局域网远程",
			ContextMenuStrip = _contextMenu,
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
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		AppPreferencesStore.AutoStartChanged -= OnExternalAutoStartChanged;
		_notifyIcon.Visible = false;
		_notifyIcon.Dispose();
		_contextMenu.Dispose();
		_iconImage.Dispose();
	}

	private void OnExternalAutoStartChanged(bool enabled)
	{
		if (_disposed)
		{
			return;
		}
		if (Environment.CurrentManagedThreadId != _uiThreadId)
		{
			if (_uiSyncContext != null)
			{
				_uiSyncContext.Post(_ => ApplyStartupCheckSafely(enabled), null);
			}
			else if (_contextMenu.IsHandleCreated && !_contextMenu.IsDisposed)
			{
				_contextMenu.BeginInvoke(new Action(() => ApplyStartupCheckSafely(enabled)));
			}
			return;
		}
		ApplyStartupCheckSafely(enabled);
	}

	private void ApplyStartupCheckSafely(bool enabled)
	{
		if (_disposed || _contextMenu.IsDisposed)
		{
			return;
		}
		try
		{
			if (_startupItem.Checked == enabled)
			{
				return;
			}
			_updatingStartupCheck = true;
			_startupItem.Checked = enabled;
		}
		catch
		{
		}
		finally
		{
			_updatingStartupCheck = false;
		}
	}

	private void StartupItem_CheckedChanged(object? sender, EventArgs e)
	{
		if (_updatingStartupCheck)
		{
			return;
		}
		try
		{
			bool next = _startupItem.Checked;
			AppPreferencesStore.SetAutoStartEnabled(next);
			_notifyIcon.ShowBalloonTip(
				2200,
				next ? "已开启开机启动" : "已关闭开机启动",
				next ? "下次开机将自动静默启动并驻留托盘。" : "已从当前用户开机启动项中移除。",
				ToolTipIcon.Info);
		}
		catch (Exception ex)
		{
			_updatingStartupCheck = true;
			_startupItem.Checked = !_startupItem.Checked;
			_updatingStartupCheck = false;
			System.Windows.MessageBox.Show("无法更新开机启动设置：" + ex.Message, "邻控", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
	}
}
