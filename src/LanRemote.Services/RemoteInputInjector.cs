using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using LanRemote.Models;

namespace LanRemote.Services;

internal sealed class RemoteInputInjector : IDisposable
{
	private struct NativeInput
	{
		public uint Type;

		public InputUnion Data;
	}

	[StructLayout(LayoutKind.Explicit)]
	private struct InputUnion
	{
		[FieldOffset(0)]
		public MouseInput Mouse;

		[FieldOffset(0)]
		public KeyboardInput Keyboard;
	}

	private struct MouseInput
	{
		public int X;

		public int Y;

		public uint MouseData;

		public uint Flags;

		public uint Time;

		public nuint ExtraInfo;
	}

	private struct KeyboardInput
	{
		public ushort VirtualKey;

		public ushort ScanCode;

		public uint Flags;

		public uint Time;

		public nuint ExtraInfo;
	}

	private const uint InputKeyboard = 1u;

	private const uint InputMouse = 0u;

	private const uint MouseMove = 1u;

	private const uint MouseAbsolute = 32768u;

	private const uint MouseVirtualDesk = 16384u;

	private const uint MouseLeftDown = 2u;

	private const uint MouseLeftUp = 4u;

	private const uint MouseRightDown = 8u;

	private const uint MouseRightUp = 16u;

	private const uint MouseMiddleDown = 32u;

	private const uint MouseMiddleUp = 64u;

	private const uint MouseWheel = 2048u;

	private const uint KeyUp = 2u;

	private const uint KeyExtended = 1u;

	private const int SmXVirtualScreen = 76;

	private const int SmYVirtualScreen = 77;

	private const int SmCxVirtualScreen = 78;

	private const int SmCyVirtualScreen = 79;

	private readonly HashSet<int> _heldKeys = new HashSet<int>();

	private readonly HashSet<string> _heldButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private bool _disposed;

	[DllImport("user32.dll", SetLastError = true)]
	private static extern uint SendInput(uint count, NativeInput[] inputs, int size);

	[DllImport("user32.dll")]
	private static extern int GetSystemMetrics(int index);

	[DllImport("user32.dll")]
	private static extern uint MapVirtualKeyW(uint code, uint mapType);

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool LockWorkStation();

	public void Apply(RemoteControlCommand command)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		switch (command.Type)
		{
		case "move":
			Move(command.X, command.Y);
			break;
		case "button":
			SetButton(command.Button, command.Pressed);
			break;
		case "wheel":
			Wheel(command.Delta);
			break;
		case "key":
			SetKey(command.Code, command.Pressed);
			break;
		case "shortcut-taskmgr":
			SendChord(0x11, 0x10, 0x1B); // Ctrl + Shift + Esc
			break;
		case "shortcut-desktop":
			SendChord(0x5B, 0x44); // Win + D
			break;
		case "shortcut-alttab":
			SendChord(0x12, 0x09); // Alt + Tab
			break;
		case "lock-workstation":
			if (!LockWorkStation())
			{
				throw new Win32Exception(Marshal.GetLastWin32Error(), "无法锁定远程桌面工作站。");
			}
			break;
		default:
			throw new InvalidDataException("不支持的远程输入类型。");
		}
	}

	private void SendChord(params int[] virtualKeys)
	{
		foreach (int vk in virtualKeys)
		{
			SendKey(vk, isDown: true);
		}
		for (int i = virtualKeys.Length - 1; i >= 0; i--)
		{
			SendKey(virtualKeys[i], isDown: false);
		}
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		string[] array = _heldButtons.ToArray();
		foreach (string button in array)
		{
			try
			{
				SendMouseButton(button, isDown: false);
			}
			catch
			{
			}
		}
		int[] array2 = _heldKeys.ToArray();
		foreach (int virtualKey in array2)
		{
			try
			{
				SendKey(virtualKey, isDown: false);
			}
			catch
			{
			}
		}
		_heldButtons.Clear();
		_heldKeys.Clear();
	}

	private void Move(int x, int y)
	{
		int systemMetrics = GetSystemMetrics(76);
		int systemMetrics2 = GetSystemMetrics(77);
		int num = Math.Max(1, GetSystemMetrics(78));
		int num2 = Math.Max(1, GetSystemMetrics(79));
		if (x < systemMetrics || y < systemMetrics2 || x >= systemMetrics + num || y >= systemMetrics2 + num2)
		{
			throw new InvalidDataException("鼠标位置超出远程桌面范围。");
		}
		int x2 = (int)Math.Clamp((long)(x - systemMetrics) * 65535L / Math.Max(1, num - 1), 0L, 65535L);
		int y2 = (int)Math.Clamp((long)(y - systemMetrics2) * 65535L / Math.Max(1, num2 - 1), 0L, 65535L);
		Send(new NativeInput
		{
			Type = 0u,
			Data = new InputUnion
			{
				Mouse = new MouseInput
				{
					X = x2,
					Y = y2,
					Flags = 49153u
				}
			}
		});
	}

	private void SetButton(string? button, bool isDown)
	{
		button = button?.ToLowerInvariant();
		bool flag;
		switch (button)
		{
		case "left":
		case "right":
		case "middle":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (!flag)
		{
			throw new InvalidDataException("鼠标按键无效。");
		}
		if (_heldButtons.Contains(button) != isDown)
		{
			SendMouseButton(button, isDown);
			if (isDown)
			{
				_heldButtons.Add(button);
			}
			else
			{
				_heldButtons.Remove(button);
			}
		}
	}

	private void SendMouseButton(string button, bool isDown)
	{
		uint num = button switch
		{
			"left" => (!isDown) ? 4u : 2u, 
			"right" => (!isDown) ? 16u : 8u, 
			"middle" => (!isDown) ? 64u : 32u, 
			_ => 0u, 
		};
		if (num != 0)
		{
			Send(new NativeInput
			{
				Type = 0u,
				Data = new InputUnion
				{
					Mouse = new MouseInput
					{
						Flags = num
					}
				}
			});
		}
	}

	private void Wheel(int delta)
	{
		if ((delta < -1200 || delta > 1200) ? true : false)
		{
			throw new InvalidDataException("滚轮输入超出范围。");
		}
		if (delta != 0)
		{
			Send(new NativeInput
			{
				Type = 0u,
				Data = new InputUnion
				{
					Mouse = new MouseInput
					{
						MouseData = (uint)delta,
						Flags = 2048u
					}
				}
			});
		}
	}

	private void SetKey(int virtualKey, bool isDown)
	{
		if ((virtualKey < 1 || virtualKey > 255) ? true : false)
		{
			throw new InvalidDataException("键盘输入码超出范围。");
		}
		if (_heldKeys.Contains(virtualKey) != isDown)
		{
			SendKey(virtualKey, isDown);
			if (isDown)
			{
				_heldKeys.Add(virtualKey);
			}
			else
			{
				_heldKeys.Remove(virtualKey);
			}
		}
	}

	private void SendKey(int virtualKey, bool isDown)
	{
		bool flag;
		switch (virtualKey)
		{
		case 33:
		case 34:
		case 35:
		case 36:
		case 37:
		case 38:
		case 39:
		case 40:
		case 45:
		case 46:
		case 91:
		case 92:
		case 111:
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		bool flag2 = flag;
		ushort scanCode = (ushort)MapVirtualKeyW((uint)virtualKey, 0u);
		Send(new NativeInput
		{
			Type = 1u,
			Data = new InputUnion
			{
				Keyboard = new KeyboardInput
				{
					VirtualKey = (ushort)virtualKey,
					ScanCode = scanCode,
					Flags = ((uint)((!isDown) ? 2 : 0) | (flag2 ? 1u : 0u))
				}
			}
		});
	}

	private static void Send(NativeInput input)
	{
		NativeInput[] inputs = new NativeInput[1] { input };
		if (SendInput(1u, inputs, Marshal.SizeOf<NativeInput>()) != 1)
		{
			throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows 未接受远程输入事件。");
		}
	}
}
