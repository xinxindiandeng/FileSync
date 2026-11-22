using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FileSync.Core;

namespace FileSync.Transport;

/// <summary>
/// 证书固定（TRAN-M01）。不做 CA 信任链，只比对完整 SHA-256 指纹——
/// 比 <see cref="DeviceId.Short"/>（8 字节）严格，不给碰撞留口子。
/// </summary>
public static class PinnedValidator
{
    /// <summary>指纹与 <paramref name="expected"/> 完全一致才放行。</summary>
    public static bool Validate(X509Certificate2 cert, DeviceId expected)
    {
        ArgumentNullException.ThrowIfNull(cert);

        Span<byte> actual = stackalloc byte[DeviceId.SizeBytes];
        SHA256.HashData(cert.RawData, actual);

        Span<byte> wanted = stackalloc byte[DeviceId.SizeBytes];
        expected.WriteTo(wanted);

        // 定长比较：指纹不是秘密，但定长比较不花钱，也避免"比较耗时泄露前缀"这类评审口子。
        return CryptographicOperations.FixedTimeEquals(actual, wanted);
    }

    /// <summary>
    /// 生成 <see cref="SslStream"/> 的校验回调。握手时证书为空（对端未提供）
    /// 与指纹不符都返回 false，由 <see cref="SslStream"/> 直接断开。
    /// </summary>
    public static RemoteCertificateValidationCallback CreateCallback(DeviceId expected) =>
        (_, certificate, _, _) => certificate is X509Certificate2 cert && Validate(cert, expected);
}
