using System.Buffers.Binary;

namespace FileSync.Core;

/// <summary>
/// 设备身份：32 字节 SHA-256 指纹的强类型包装。
/// 为什么不用 Guid / string：跨端要逐字节比较、要能当字典 key、还要做冲突裁决的平局输入。
/// 内部存 4 个 big-endian 64 位字，Short 与 Base32 都从同一份字节派生，不存两份真相。
/// </summary>
public readonly record struct DeviceId(ulong W0, ulong W1, ulong W2, ulong W3)
{
    /// <summary>指纹固定 32 字节（SHA-256）。</summary>
    public const int SizeBytes = 32;

    /// <summary>
    /// Base32 Crockford 字母表：去掉 I/L/O/U，避免肉眼把 1/l、0/O 看混。
    /// 这张表是格式常量，改一个字符 = 所有配对码失效。
    /// </summary>
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>
    /// 展示用短 ID：SHA256[0..8] 的大端解释。
    /// 冲突裁决用它做最后一级平局比较，因此两端必须用同一种解释方式。
    /// 注意：不能用 GetHashCode()，它每进程随机化。
    /// </summary>
    public ulong Short => W0;

    /// <summary>
    /// 只是"短 id 形态"：配置里允许手写 16 位十六进制，<see cref="Authority.TryParseDevice"/>
    /// 把它解析成 <c>new DeviceId(短id, 0, 0, 0)</c>。真实指纹的后三个字同时为 0
    /// 的概率是 2^-192，可以忽略，所以用这个形态做判别是安全的。
    /// </summary>
    public bool IsShortForm => W1 == 0 && W2 == 0 && W3 == 0;

    /// <summary>
    /// 这个 id 是否指向同一台设备。**唯一的比较入口** —— 共享白名单与连接准入都走这里。
    ///
    /// 完整 id 要求四个字全等（不因为"Short 已经够长"就退化成只比 64 位）；
    /// 短 id 只能比 <see cref="Short"/>，因为拿它去比完整 DeviceId 永远不相等，
    /// 表现是"配置里明明写了这个设备，实际全拒"—— 一种没有任何报错的静默失败。
    /// </summary>
    public bool Matches(DeviceId candidate) => IsShortForm ? Short == candidate.Short : this == candidate;

    /// <summary>从 32 字节指纹构造。长度不对属于编程错误，不是输入错误（E1-01 不适用）。</summary>
    public static DeviceId FromFingerprint(ReadOnlySpan<byte> sha256)
    {
        if (sha256.Length != SizeBytes)
        {
            throw new ArgumentException($"设备指纹必须是 {SizeBytes} 字节", nameof(sha256));
        }

        return new DeviceId(
            BinaryPrimitives.ReadUInt64BigEndian(sha256),
            BinaryPrimitives.ReadUInt64BigEndian(sha256[8..]),
            BinaryPrimitives.ReadUInt64BigEndian(sha256[16..]),
            BinaryPrimitives.ReadUInt64BigEndian(sha256[24..]));
    }

    /// <summary>写出原始 32 字节，供哈希/证书比对使用。</summary>
    public void WriteTo(Span<byte> dst)
    {
        if (dst.Length < SizeBytes)
        {
            throw new ArgumentException($"目标缓冲区至少需要 {SizeBytes} 字节", nameof(dst));
        }

        BinaryPrimitives.WriteUInt64BigEndian(dst, W0);
        BinaryPrimitives.WriteUInt64BigEndian(dst[8..], W1);
        BinaryPrimitives.WriteUInt64BigEndian(dst[16..], W2);
        BinaryPrimitives.WriteUInt64BigEndian(dst[24..], W3);
    }

    /// <summary>
    /// 转 Base32 文本。文档冻结为 56 字符：52 个有效字符 + 4 个 '=' 填充。
    /// </summary>
    public string ToBase32()
    {
        Span<byte> bytes = stackalloc byte[SizeBytes];
        WriteTo(bytes);

        var chars = new char[56];
        var bitBuffer = 0;
        var bits = 0;
        var index = 0;

        foreach (var b in bytes)
        {
            bitBuffer = (bitBuffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                chars[index++] = Alphabet[(bitBuffer >> bits) & 0x1F];
            }
        }

        // 32 字节最后剩 1 bit，补一个字符后正好 52 个。
        if (bits > 0)
        {
            chars[index++] = Alphabet[(bitBuffer << (5 - bits)) & 0x1F];
        }

        while (index < chars.Length)
        {
            chars[index++] = '=';
        }

        return new string(chars);
    }

    /// <summary>
    /// 解析 Base32 文本。忽略大小写、连字符与 '=' 填充；任何非法字符或长度不符都返回 false，
    /// 不抛异常（对外是用户输入，E1-01）。
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> base32, out DeviceId id)
    {
        Span<byte> bytes = stackalloc byte[SizeBytes];
        var byteCount = 0;
        var bitBuffer = 0;
        var bits = 0;
        var charCount = 0;

        foreach (var raw in base32)
        {
            if (raw is '-' or '=' or ' ')
            {
                continue;
            }

            var value = Decode(raw);
            if (value < 0)
            {
                id = default;
                return false;
            }

            charCount++;
            bitBuffer = (bitBuffer << 5) | value;
            bits += 5;

            if (bits < 8)
            {
                continue;
            }

            bits -= 8;
            if (byteCount >= SizeBytes)
            {
                id = default;
                return false;
            }

            bytes[byteCount++] = (byte)(bitBuffer >> bits);
        }

        // 52 个有效字符才可能装下 32 字节；其余形态一律视为损坏输入。
        if (byteCount != SizeBytes || charCount != 52)
        {
            id = default;
            return false;
        }

        id = FromFingerprint(bytes);
        return true;
    }

    /// <summary>Crockford 解码：O→0、I/L→1，其余非法字符返回 -1。</summary>
    private static int Decode(char c)
    {
        c = char.ToUpperInvariant(c);
        return c switch
        {
            '0' or 'O' => 0,
            '1' or 'I' or 'L' => 1,
            >= '2' and <= '9' => c - '0',
            'A' => 10,
            'B' => 11,
            'C' => 12,
            'D' => 13,
            'E' => 14,
            'F' => 15,
            'G' => 16,
            'H' => 17,
            'J' => 18,
            'K' => 19,
            'M' => 20,
            'N' => 21,
            'P' => 22,
            'Q' => 23,
            'R' => 24,
            'S' => 25,
            'T' => 26,
            'V' => 27,
            'W' => 28,
            'X' => 29,
            'Y' => 30,
            'Z' => 31,
            _ => -1,
        };
    }
}
