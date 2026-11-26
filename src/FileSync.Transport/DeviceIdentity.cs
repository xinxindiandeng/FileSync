using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FileSync.Core;

namespace FileSync.Transport;

/// <summary>
/// 本机设备身份（TRAN-M01）：一张带私钥的证书 + 由证书原始字节派生的 <see cref="DeviceId"/>。
/// 拥有证书对象的生命周期，Dispose 时释放私钥句柄。
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    /// <summary>自签证书默认有效期：十年。设备身份不该每年折腾一次配对。</summary>
    public static readonly TimeSpan CertificateLifetime = TimeSpan.FromDays(3650);

    public DeviceIdentity(X509Certificate2 certificate, bool wasRecreated = false)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (!certificate.HasPrivateKey)
        {
            throw new ArgumentException("设备身份证书必须带私钥", nameof(certificate));
        }

        Certificate = certificate;
        Id = DeriveDeviceId(certificate);
        WasRecreated = wasRecreated;
    }

    public X509Certificate2 Certificate { get; }

    public DeviceId Id { get; }

    /// <summary>
    /// <see cref="LoadOrCreate"/> 是否因文件缺失/损坏而重建了身份。
    /// 没有日志基础设施，用这个标志代替文档里的 Warning —— 调用方负责上报。
    /// </summary>
    public bool WasRecreated { get; }

    public string DisplayId => Id.ToBase32();

    /// <summary>DeviceId = SHA256(cert.RawData)（架构 §7.4）。</summary>
    public static DeviceId DeriveDeviceId(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);

        Span<byte> hash = stackalloc byte[DeviceId.SizeBytes];
        SHA256.HashData(certificate.RawData, hash);
        return DeviceId.FromFingerprint(hash);
    }

    /// <summary>
    /// 加载或创建身份。文件缺失、损坏、或没有私钥都按"重建"处理：
    /// 先写临时文件再改名，避免写一半留下坏身份。
    /// </summary>
    public static DeviceIdentity LoadOrCreate(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (TryLoad(path, out var existing))
        {
            return new DeviceIdentity(existing);
        }

        var fresh = CertificateFactory.CreateSelfSigned(
            "fsync-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
            CertificateLifetime);

        Save(path, fresh);

        // 并发首启时对方可能已先落盘：以磁盘实际文件为准，避免同一设备出现两个 ID。
        if (TryLoad(path, out var persisted))
        {
            fresh.Dispose();
            return new DeviceIdentity(persisted, wasRecreated: true);
        }

        return new DeviceIdentity(fresh, wasRecreated: true);
    }

    public void Dispose() => Certificate.Dispose();

    private static bool TryLoad(string path, out X509Certificate2 certificate)
    {
        certificate = null!;
        if (!File.Exists(path))
        {
            return false;
        }

        // 读文件失败（权限/占用）是真实故障，不吞；只有"内容不像证"，才走重建。
        var raw = File.ReadAllBytes(path);

        try
        {
            var pfx = raw;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    pfx = Dpapi.Unprotect(raw);
                }
                catch (CryptographicException)
                {
                    // 兼容在非 Windows 上生成的明文 PFX。
                }
            }

            var loaded = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
            if (!loaded.HasPrivateKey)
            {
                loaded.Dispose();
                return false;
            }

            certificate = loaded;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static void Save(string path, X509Certificate2 certificate)
    {
        var pfx = certificate.Export(X509ContentType.Pfx);
        if (OperatingSystem.IsWindows())
        {
            pfx = Dpapi.Protect(pfx);
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 临时名带唯一后缀：两个进程并发首启时共用 path+".tmp" 会交错写坏文件；
        // 各写各的临时文件再 Move(overwrite) —— 后到者赢，幸存文件总是完整的。
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, pfx);
        try
        {
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(path))
        {
            // 并发首启时对方正在替换同一目标，Windows 会短暂拒绝改名。
            // 目标已由对方原子落盘 → 采用它的文件即可，不该把良性竞争变成启动失败。
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}

/// <summary>
/// DPAPI（当前用户）封装：私钥不落明文（架构 §11.5）。
/// ponytail: 只有 Windows 有 DPAPI；其它平台退化为无密码 PFX，靠用户目录 ACL，
/// 将来跨平台发布时换成平台密钥环即可，调用方无需改动。
/// </summary>
internal static partial class Dpapi
{
    private const int CryptprotectUiForbidden = 0x1;

    public static byte[] Protect(byte[] data) => Transform(data, protect: true);

    public static byte[] Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        var input = new DataBlob { Size = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);

            var ok = protect
                ? CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptprotectUiForbidden, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptprotectUiForbidden, out output);

            if (ok == 0)
            {
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            }

            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                _ = LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    // LibraryImport（I1-01）：源生成器产出 AOT 安全的封送代码，旧式平台调用在裁剪下不可靠。
    [LibraryImport("crypt32.dll", SetLastError = true)]
    private static partial int CryptProtectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr entropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    private static partial int CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr entropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr LocalFree(IntPtr handle);
}
