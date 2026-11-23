namespace FileSync.Core;

/// <summary>
/// CDC 参数集。Version 写入索引的 <c>entry.block_size</c>：
/// 参数一变就必须升版本并重建索引，不同版本不可混用（架构 §10.1）。
/// </summary>
public readonly record struct CdcParams(int Min, int Average, int Max, int Version)
{
    /// <summary>
    /// 按文件大小选档位。
    /// 小文件整块（Min=Max=int.MaxValue 表示永不切分），避免索引被海量小块撑大。
    /// </summary>
    public static CdcParams ForFileSize(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);

        return size switch
        {
            // < 1 MiB：整文件单块。int.MaxValue 保证任何实际输入都不会触发切点。
            < 1L << 20 => new CdcParams(int.MaxValue, int.MaxValue, int.MaxValue, 1),

            // 1–8 MiB：64K / 256K / 1M
            < 8L << 20 => new CdcParams(64 << 10, 256 << 10, 1 << 20, 2),

            // 8–256 MiB：256K / 1M / 4M（默认档）
            <= 256L << 20 => new CdcParams(256 << 10, 1 << 20, 4 << 20, 3),

            // > 256 MiB：1M / 4M / 8M，控制块数量。
            // Max 必须 ≤ BlockPayload.MaxBlockBytes：块是要装进帧里的，超过就发不出去。
            // Version 4 → 5 是因为 Max 从 16 MiB 降到 8 MiB —— 旧块表里可能有 16 MiB 的块，
            // 版本位不前进的话它们会被当成"当前参数下的有效块表"继续使用。
            _ => new CdcParams(1 << 20, 4 << 20, BlockPayload.MaxBlockBytes, 5),
        };
    }
}
