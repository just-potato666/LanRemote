using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LanRemote.Services;

public sealed class PairingInviteStore
{
	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions();

	private readonly object _gate = new object();

	private readonly string _filePath;

	private PairingInvite? _active;

	public bool HasCode
	{
		get
		{
			lock (_gate)
			{
				return (object)_active != null;
			}
		}
	}

	public PairingInviteStore()
		: this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote"))
	{
	}

	internal PairingInviteStore(string directory)
	{
		Directory.CreateDirectory(directory);
		_filePath = Path.Combine(directory, "pairing-code.dpapi");
		_active = Load();
	}

	public PairingInvite GetOrCreate()
	{
		lock (_gate)
		{
			if ((object)_active != null)
			{
				return _active;
			}
			return SaveNewCode();
		}
	}

	public PairingInvite Regenerate()
	{
		lock (_gate)
		{
			return SaveNewCode();
		}
	}

	public bool TryRead(out PairingInvite? invite)
	{
		lock (_gate)
		{
			invite = _active;
			return (object)invite != null;
		}
	}

	public bool ExecuteIfCurrent(string code, Action action)
	{
		ArgumentNullException.ThrowIfNull(action, "action");
		lock (_gate)
		{
			if ((object)_active == null || !CodesEqual(_active.Code, code))
			{
				return false;
			}
			action();
			return true;
		}
	}

	private PairingInvite SaveNewCode()
	{
		PairingInvite pairingInvite = new PairingInvite(PairingCodeProtocol.CreateCode(), DateTime.UtcNow);
		byte[] array = JsonSerializer.SerializeToUtf8Bytes(pairingInvite, JsonOptions);
		byte[] array2 = null;
		try
		{
			array2 = DpapiProtector.Protect(array);
			string text = _filePath + ".tmp";
			using (FileStream fileStream = new FileStream(text, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
			{
				fileStream.Write(array2);
				fileStream.Flush(flushToDisk: true);
			}
			File.Move(text, _filePath, overwrite: true);
			_active = pairingInvite;
			return pairingInvite;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array);
			if (array2 != null)
			{
				CryptographicOperations.ZeroMemory(array2);
			}
		}
	}

	private PairingInvite? Load()
	{
		if (!File.Exists(_filePath))
		{
			return null;
		}
		byte[] array = File.ReadAllBytes(_filePath);
		byte[] array2 = null;
		try
		{
			array2 = DpapiProtector.Unprotect(array);
			PairingInvite pairingInvite = JsonSerializer.Deserialize<PairingInvite>(array2, JsonOptions);
			if ((object)pairingInvite == null || !PairingCodeProtocol.IsValidCode(pairingInvite.Code) || pairingInvite.CreatedAtUtc == default(DateTime))
			{
				throw new InvalidDataException("本机持久配对码文件内容无效。请在本机重新生成配对码。");
			}
			return pairingInvite;
		}
		catch (CryptographicException innerException)
		{
			throw new InvalidDataException("无法解密本机持久配对码；请使用创建该配对码的 Windows 用户帐户运行。", innerException);
		}
		catch (JsonException innerException2)
		{
			throw new InvalidDataException("本机持久配对码文件已损坏。请修复或移除 pairing-code.dpapi 后重新生成。", innerException2);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array);
			if (array2 != null)
			{
				CryptographicOperations.ZeroMemory(array2);
			}
		}
	}

	private static bool CodesEqual(string left, string right)
	{
		byte[] array = Normalize(left);
		byte[] array2 = Normalize(right);
		try
		{
			return array.Length == array2.Length && CryptographicOperations.FixedTimeEquals(array, array2);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array);
			CryptographicOperations.ZeroMemory(array2);
		}
		static byte[] Normalize(string value)
		{
			return Encoding.ASCII.GetBytes(new string(value.Where((char character) =>
			{
				bool flag = ((character == ' ' || character == '-') ? true : false);
				return !flag;
			}).Select(char.ToUpperInvariant).ToArray()));
		}
	}
}
