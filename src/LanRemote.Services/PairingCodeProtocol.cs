using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LanRemote.Models;

namespace LanRemote.Services;

public static class PairingCodeProtocol
{
	private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

	private const int CodeBytes = 10;

	private const int CodeCharacters = 16;

	private const string Domain = "LanRemote Pairing v1";

	public static string CreateCode()
	{
		byte[] bytes = RandomNumberGenerator.GetBytes(10);
		try
		{
			StringBuilder result = new StringBuilder(16);
			int num = 0;
			int num2 = 0;
			byte[] array = bytes;
			foreach (byte b in array)
			{
				num = (num << 8) | b;
				num2 += 8;
				while (num2 >= 5)
				{
					num2 -= 5;
					result.Append("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"[(num >> num2) & 0x1F]);
				}
			}
			return string.Join('-', from @group in Enumerable.Range(0, 4)
				select result.ToString(@group * 4, 4));
		}
		finally
		{
			CryptographicOperations.ZeroMemory(bytes);
		}
	}

	public static bool IsValidCode(string? code)
	{
		if (code == null)
		{
			return false;
		}
		string text = Normalize(code);
		if (text.Length == 16)
		{
			return text.All((char character) => "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".Contains(character));
		}
		return false;
	}

	public static byte[] ComputeProof(string code, PairingExchange exchange, string role)
	{
		ArgumentNullException.ThrowIfNull(exchange, "exchange");
		bool flag = !IsValidCode(code);
		if (!flag)
		{
			bool flag2 = ((role == "controller" || role == "target") ? true : false);
			flag = !flag2;
		}
		if (flag)
		{
			throw new ArgumentException("配对代码或角色无效。");
		}
		byte[] bytes = Encoding.ASCII.GetBytes(Normalize(code));
		try
		{
			return ComputeTranscriptProof(bytes, exchange, role);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(bytes);
		}
	}

	public static byte[] ComputeKeyedProof(ReadOnlySpan<byte> key, PairingExchange exchange, string role)
	{
		ArgumentNullException.ThrowIfNull(exchange, "exchange");
		bool flag = key.Length < 32;
		if (!flag)
		{
			bool flag2 = ((role == "controller" || role == "target") ? true : false);
			flag = !flag2;
		}
		if (flag)
		{
			throw new ArgumentException("会话证明参数无效。");
		}
		return ComputeTranscriptProof(key, exchange, role);
	}

	private static byte[] ComputeTranscriptProof(ReadOnlySpan<byte> key, PairingExchange exchange, string role)
	{
		ValidateExchange(exchange);
		byte[] array = BuildTranscript(exchange);
		byte[] bytes = Encoding.ASCII.GetBytes(role);
		byte[] array2 = new byte[array.Length + 4 + bytes.Length];
		try
		{
			Buffer.BlockCopy(array, 0, array2, 0, array.Length);
			int dstOffset = array.Length;
			array2[dstOffset++] = (byte)(bytes.Length >> 24);
			array2[dstOffset++] = (byte)(bytes.Length >> 16);
			array2[dstOffset++] = (byte)(bytes.Length >> 8);
			array2[dstOffset++] = (byte)bytes.Length;
			Buffer.BlockCopy(bytes, 0, array2, dstOffset, bytes.Length);
			return HMACSHA256.HashData(key, array2);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array);
			CryptographicOperations.ZeroMemory(bytes);
			CryptographicOperations.ZeroMemory(array2);
		}
	}

	public static bool VerifyProof(string code, PairingExchange exchange, string role, ReadOnlySpan<byte> proof)
	{
		if (proof.Length != 32)
		{
			return false;
		}
		byte[] array = ComputeProof(code, exchange, role);
		try
		{
			return CryptographicOperations.FixedTimeEquals(array, proof);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array);
		}
	}

	public static bool VerifyKeyedProof(ReadOnlySpan<byte> key, PairingExchange exchange, string role, ReadOnlySpan<byte> proof)
	{
		if (proof.Length != 32)
		{
			return false;
		}
		byte[] array = ComputeKeyedProof(key, exchange, role);
		try
		{
			return CryptographicOperations.FixedTimeEquals(array, proof);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array);
		}
	}

	public static byte[] DerivePairSecret(string code, PairingExchange exchange)
	{
		if (!IsValidCode(code))
		{
			throw new ArgumentException("配对代码无效。", "code");
		}
		ValidateExchange(exchange);
		byte[] bytes = Encoding.ASCII.GetBytes(Normalize(code));
		byte[] array = new byte[exchange.ControllerNonce.Length + exchange.TargetNonce.Length];
		exchange.ControllerNonce.CopyTo(array, 0);
		exchange.TargetNonce.CopyTo(array, exchange.ControllerNonce.Length);
		byte[] second = BuildTranscript(exchange);
		byte[] array2 = Encoding.UTF8.GetBytes("LanRemote Pairing v1").Concat(second).ToArray();
		try
		{
			using HMACSHA256 hMACSHA = new HMACSHA256(array);
			byte[] array3 = hMACSHA.ComputeHash(bytes);
			try
			{
				using HMACSHA256 hMACSHA2 = new HMACSHA256(array3);
				byte[] array4 = new byte[array2.Length + 1];
				array2.CopyTo(array4, 0);
				array4[^1] = 1;
				try
				{
					return hMACSHA2.ComputeHash(array4);
				}
				finally
				{
					CryptographicOperations.ZeroMemory(array4);
				}
			}
			finally
			{
				CryptographicOperations.ZeroMemory(array3);
			}
		}
		finally
		{
			CryptographicOperations.ZeroMemory(bytes);
			CryptographicOperations.ZeroMemory(array);
			CryptographicOperations.ZeroMemory(array2);
		}
	}

	private static string Normalize(string code)
	{
		return new string(code.Where((char character) =>
		{
			bool flag = ((character == ' ' || character == '-') ? true : false);
			return !flag;
		}).Select(char.ToUpperInvariant).ToArray());
	}

	private static void ValidateExchange(PairingExchange exchange)
	{
		if (!Guid.TryParseExact(exchange.ControllerDeviceId, "N", out var result) || !Guid.TryParseExact(exchange.TargetDeviceId, "N", out result) || exchange.ControllerDeviceId.Equals(exchange.TargetDeviceId, StringComparison.OrdinalIgnoreCase) || exchange.ControllerNonce == null || exchange.TargetNonce == null || exchange.ControllerNonce.Length != 32 || exchange.TargetNonce.Length != 32)
		{
			throw new ArgumentException("配对交换参数无效。", "exchange");
		}
		if (Convert.FromHexString(exchange.ControllerCertificateSha256).Length != 32 || Convert.FromHexString(exchange.TargetCertificateSha256).Length != 32)
		{
			throw new ArgumentException("配对设备证书摘要无效。", "exchange");
		}
	}

	private static byte[] BuildTranscript(PairingExchange exchange)
	{
		byte[] array = Convert.FromHexString(exchange.ControllerCertificateSha256);
		byte[] array2 = Convert.FromHexString(exchange.TargetCertificateSha256);
		byte[] bytes = Encoding.UTF8.GetBytes("LanRemote Pairing v1");
		byte[] bytes2 = Encoding.ASCII.GetBytes(exchange.ControllerDeviceId.ToLowerInvariant());
		byte[] bytes3 = Encoding.ASCII.GetBytes(exchange.TargetDeviceId.ToLowerInvariant());
		byte[] result = new byte[bytes.Length + bytes2.Length + bytes3.Length + array.Length + array2.Length + exchange.ControllerNonce.Length + exchange.TargetNonce.Length + 28];
		int offset = 0;
		Append(bytes);
		Append(bytes2);
		Append(bytes3);
		Append(array);
		Append(array2);
		Append(exchange.ControllerNonce);
		Append(exchange.TargetNonce);
		return result;
		void Append(byte[] value)
		{
			result[offset++] = (byte)(value.Length >> 24);
			result[offset++] = (byte)(value.Length >> 16);
			result[offset++] = (byte)(value.Length >> 8);
			result[offset++] = (byte)value.Length;
			Buffer.BlockCopy(value, 0, result, offset, value.Length);
			offset += value.Length;
		}
	}
}
