using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LanRemote.Services;

internal static class DpapiProtector
{
	private struct DataBlob
	{
		public int Size;

		public nint Data;
	}

	private const uint UiForbidden = 1u;

	[DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CryptProtectData(ref DataBlob input, string? description, nint optionalEntropy, nint reserved, nint prompt, uint flags, out DataBlob output);

	[DllImport("crypt32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CryptUnprotectData(ref DataBlob input, nint description, nint optionalEntropy, nint reserved, nint prompt, uint flags, out DataBlob output);

	[DllImport("kernel32.dll")]
	private static extern nint LocalFree(nint memory);

	public static byte[] Protect(byte[] clearBytes)
	{
		return Transform(clearBytes, protect: true);
	}

	public static byte[] Unprotect(byte[] protectedBytes)
	{
		return Transform(protectedBytes, protect: false);
	}

	private static byte[] Transform(byte[] inputBytes, bool protect)
	{
		if (inputBytes.Length == 0)
		{
			throw new ArgumentException("DPAPI 不接受空数据。", "inputBytes");
		}
		nint num = Marshal.AllocHGlobal(inputBytes.Length);
		DataBlob input = new DataBlob
		{
			Size = inputBytes.Length,
			Data = num
		};
		DataBlob output = default;
		try
		{
			Marshal.Copy(inputBytes, 0, num, inputBytes.Length);
			if (!(protect ? CryptProtectData(ref input, "LanRemote local credentials", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1u, out output) : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1u, out output)))
			{
				throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows DPAPI 无法保护邻控本地凭据。");
			}
			byte[] array = new byte[output.Size];
			Marshal.Copy(output.Data, array, 0, output.Size);
			return array;
		}
		finally
		{
			for (int i = 0; i < inputBytes.Length; i++)
			{
				Marshal.WriteByte(num, i, 0);
			}
			Marshal.FreeHGlobal(num);
			if (output.Data != IntPtr.Zero)
			{
				LocalFree(output.Data);
			}
		}
	}
}
