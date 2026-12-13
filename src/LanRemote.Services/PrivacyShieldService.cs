using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LanRemote.Services;

/// <summary>
/// 被控端隐私黑屏护盾（利用 Windows 10 2004+ WDA_EXCLUDEFROMCAPTURE 特性）：
/// 让物理显示器全黑防偷窥，而控制端 DXGI 采集穿透遮罩正常读取桌面画面。
/// 若当前系统不支持或 DXGI 未激活（否则 GDI 会把黑屏抓走导致远端失明），将安全拒绝开启并提示原因。
/// </summary>
internal sealed class PrivacyShieldService : IDisposable
{
	private const uint WdaExcludeFromCapture = 0x00000011u;
	private const int GwlExStyle = -20;
	private const int WsExTransparent = 0x00000020;
	private const int WsExToolWindow = 0x00000080;
	private const int WsExNoActivate = 0x08000000;

	private readonly object _gate = new object();
	private Form? _shieldForm;
	private volatile bool _enableRequested;
	private bool _disposed;

	public bool IsActive { get; private set; }

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

	[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
	private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
	private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

	public static bool IsOsSupported()
	{
		return Environment.OSVersion.Platform == PlatformID.Win32NT && Environment.OSVersion.Version >= new Version(10, 0, 19041);
	}

	/// <summary>
	/// 尝试开启或关闭物理屏幕黑屏防偷窥遮罩；返回是否操作成功以及提示文案。
	/// </summary>
	public async Task<(bool Ok, string Message)> SetEnabledAsync(bool enable, bool isDxgiActive)
	{
		if (!enable)
		{
			Disable();
			return (true, "已关闭远程隐私黑屏");
		}
		if (_disposed)
		{
			return (false, "会话已结束，无法开启隐私黑屏");
		}
		if (!IsOsSupported())
		{
			return (false, "目标电脑需 Windows 10 2004 及以上系统才支持无驱动隐私黑屏");
		}
		if (!isDxgiActive)
		{
			return (false, "目标电脑当前未处于显卡 DXGI 采集模式，为防止控制画面同屏变黑已暂缓开启隐私屏");
		}

		if (IsActive)
		{
			return (true, "隐私黑屏已开启（仅隐藏对方实体屏幕，控制画面不受影响）");
		}

		_enableRequested = true;
		var tcs = new TaskCompletionSource<(bool Ok, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
		Thread thread = new Thread(() =>
		{
			try
			{
				Rectangle bounds = SystemInformation.VirtualScreen;
				Form form = new Form
				{
					FormBorderStyle = FormBorderStyle.None,
					StartPosition = FormStartPosition.Manual,
					Bounds = bounds,
					BackColor = Color.Black,
					TopMost = true,
					ShowInTaskbar = false
				};
				Label tip = new Label
				{
					Text = "邻控安全隐私屏已开启 · 远程保密操作中\n按 Ctrl+Alt+Del 或结束远程控制可随时解除",
					ForeColor = Color.FromArgb(145, 160, 185),
					BackColor = Color.Black,
					Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Regular),
					AutoSize = false,
					Dock = DockStyle.Fill,
					TextAlign = ContentAlignment.MiddleCenter
				};
				form.Controls.Add(tip);

				form.HandleCreated += (_, _) =>
				{
					try
					{
						if (_disposed || !_enableRequested)
						{
							tcs.TrySetResult((false, "隐私黑屏已取消"));
							form.BeginInvoke((Action)(() => { if (!form.IsDisposed) form.Close(); }));
							return;
						}
						nint hwnd = form.Handle;
						nint exStyle = GetWindowLongPtr(hwnd, GwlExStyle);
						SetWindowLongPtr(hwnd, GwlExStyle, new nint(exStyle.ToInt64() | WsExTransparent | WsExToolWindow | WsExNoActivate));
						if (!SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture))
						{
							tcs.TrySetResult((false, "系统拒绝设置屏幕采集豁免（WDA_EXCLUDEFROMCAPTURE 失败），已安全取消隐私屏"));
							form.BeginInvoke((Action)(() => { if (!form.IsDisposed) form.Close(); }));
							return;
						}
						IsActive = true;
						tcs.TrySetResult((true, "隐私黑屏已开启（对方实体显示器已遮黑，本控制端穿透正常操作）"));
					}
					catch (Exception ex)
					{
						tcs.TrySetResult((false, "隐私黑屏启动失败：" + ex.Message));
						form.BeginInvoke((Action)(() => { if (!form.IsDisposed) form.Close(); }));
					}
				};

				form.Shown += (_, _) =>
				{
					if (_disposed || !_enableRequested)
					{
						tcs.TrySetResult((false, "隐私黑屏已取消"));
						if (!form.IsDisposed)
						{
							form.Close();
						}
					}
				};

				lock (_gate)
				{
					if (_disposed || !_enableRequested)
					{
						tcs.TrySetResult((false, "会话已关闭或隐私屏已取消"));
						form.Dispose();
						return;
					}
					_shieldForm = form;
				}
				Application.Run(form);
			}
			catch (Exception ex)
			{
				tcs.TrySetResult((false, "隐私黑屏异常：" + ex.Message));
			}
			finally
			{
				IsActive = false;
				lock (_gate)
				{
					_shieldForm = null;
				}
			}
		})
		{
			IsBackground = true,
			Name = "LanRemote-PrivacyShield"
		};
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();

		return await tcs.Task.ConfigureAwait(false);
	}

	public void Disable()
	{
		_enableRequested = false;
		Form? form;
		lock (_gate)
		{
			form = _shieldForm;
		}
		if (form != null)
		{
			try
			{
				if (form.IsHandleCreated && !form.IsDisposed)
				{
					form.BeginInvoke((Action)(() =>
					{
						if (!form.IsDisposed)
						{
							form.Close();
						}
					}));
				}
			}
			catch
			{
			}
		}
		IsActive = false;
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		Disable();
	}
}
