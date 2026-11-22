using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FileSync.Transport;

/// <summary>
/// 自签证书工厂（TRAN-M01）。设备身份不依赖 CA：每台设备一张 ECDSA P-256 自签证书，
/// 对端只比对指纹（架构 §7.4 / §11.1）。
/// </summary>
public static class CertificateFactory
{
    /// <summary>服务器/客户端双向用途的 OID。</summary>
    private static readonly OidCollection PeerUsages = new()
    {
        new Oid("1.3.6.1.5.5.7.3.1"), // serverAuth
        new Oid("1.3.6.1.5.5.7.3.2"), // clientAuth
    };

    /// <summary>
    /// 生成一张自签证书，有效期从 <c>now - 5min</c> 起（容忍对端时钟略快）。
    /// <paramref name="cn"/> 为空或 <paramref name="validFor"/> ≤ 0 属于编程错误，抛异常。
    /// </summary>
    public static X509Certificate2 CreateSelfSigned(string cn, TimeSpan validFor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cn);
        if (validFor <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(validFor), "证书有效期必须为正");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(PeerUsages, false));

        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddMinutes(-5), now.Add(validFor));

        // 导出再导入：脱离临时密钥句柄，Windows/SChannel 用它握手更稳，也顺带验证 PFX 可持久化。
        // Exportable：身份要存盘（DeviceIdentity.Save 会再导出一次），默认导入标志不允许二次导出。
        return X509CertificateLoader.LoadPkcs12(
            created.Export(X509ContentType.Pfx),
            null,
            X509KeyStorageFlags.Exportable);
    }
}
