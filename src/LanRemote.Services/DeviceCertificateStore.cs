using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LanRemote.Services;

public sealed class DeviceCertificateStore : IDisposable
{
	private readonly string _certificatePath;

	public X509Certificate2 Certificate { get; }

	public string Sha256 { get; }

	public DeviceCertificateStore(string deviceId)
		: this(deviceId, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote"))
	{
	}

	internal DeviceCertificateStore(string deviceId, string directory)
	{
		if (!Guid.TryParseExact(deviceId, "N", out var _))
		{
			throw new ArgumentException("设备 ID 必须是稳定的 GUID。", "deviceId");
		}
		Directory.CreateDirectory(directory);
		_certificatePath = Path.Combine(directory, "device-certificate.dpapi");
		Certificate = (File.Exists(_certificatePath) ? LoadExisting(deviceId) : CreateAndSave(deviceId));
		Sha256 = Certificate.GetCertHashString(HashAlgorithmName.SHA256);
	}

	public void Dispose()
	{
		Certificate.Dispose();
	}

	public static bool IsValidDeviceCertificate(X509Certificate? certificate, out string deviceId)
	{
		deviceId = "";
		if (certificate == null)
		{
			return false;
		}
		X509Certificate2 x509Certificate = null;
		try
		{
			X509Certificate2 x509Certificate2 = (certificate as X509Certificate2) ?? (x509Certificate = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()));
			string nameInfo = x509Certificate2.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
			using ECDsa eCDsa = x509Certificate2.GetECDsaPublicKey();
			if (!Guid.TryParseExact(nameInfo, "N", out var _) || x509Certificate2.Subject != x509Certificate2.Issuer || x509Certificate2.NotBefore.ToUniversalTime() > DateTime.UtcNow.AddMinutes(5.0) || x509Certificate2.NotAfter.ToUniversalTime() <= DateTime.UtcNow || eCDsa == null)
			{
				return false;
			}
			deviceId = nameInfo;
			return true;
		}
		catch (CryptographicException)
		{
			return false;
		}
		finally
		{
			x509Certificate?.Dispose();
		}
	}

	private X509Certificate2 LoadExisting(string deviceId)
	{
		byte[] array = File.ReadAllBytes(_certificatePath);
		byte[] array2 = DpapiProtector.Unprotect(array);
		CryptographicOperations.ZeroMemory(array);
		try
		{
			X509Certificate2 x509Certificate = X509CertificateLoader.LoadPkcs12(array2, null, X509KeyStorageFlags.UserKeySet);
			if (x509Certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false) != deviceId || !x509Certificate.HasPrivateKey || x509Certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
			{
				x509Certificate.Dispose();
				throw new InvalidDataException("邻控设备证书与本机身份不匹配，或证书已过期。请先修复本机身份文件。");
			}
			return x509Certificate;
		}
		catch (CryptographicException innerException)
		{
			throw new InvalidDataException("无法解密邻控设备证书；请使用创建该证书的 Windows 用户帐户运行。", innerException);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array2);
		}
	}

	private X509Certificate2 CreateAndSave(string deviceId)
	{
		using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		CertificateRequest certificateRequest = new CertificateRequest("CN=" + deviceId, key, HashAlgorithmName.SHA256);
		certificateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, 0, critical: true));
		certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
		certificateRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(certificateRequest.PublicKey, critical: false));
		OidCollection enhancedKeyUsages = new OidCollection
		{
			new Oid("1.3.6.1.5.5.7.3.1"),
			new Oid("1.3.6.1.5.5.7.3.2")
		};
		certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(enhancedKeyUsages, critical: false));
		using X509Certificate2 x509Certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5.0), DateTimeOffset.UtcNow.AddYears(5));
		byte[] array = x509Certificate.Export(X509ContentType.Pfx);
		byte[] array2 = DpapiProtector.Protect(array);
		CryptographicOperations.ZeroMemory(array);
		try
		{
			string text = _certificatePath + ".tmp";
			using (FileStream fileStream = new FileStream(text, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
			{
				fileStream.Write(array2);
				fileStream.Flush(flushToDisk: true);
			}
			File.Move(text, _certificatePath, overwrite: false);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array2);
		}
		return LoadExisting(deviceId);
	}
}
