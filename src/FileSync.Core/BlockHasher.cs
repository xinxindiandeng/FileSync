using System.Security.Cryptography;

namespace FileSync.Core;

/// <summary>
/// 块哈希算法。v1 固定 SHA-256（BCL 内置、AOT 无风险）；
/// 若 M3 基准后换 BLAKE3，替换点只有 <see cref="BlockHasher"/> 里的算法名。
/// </summary>
public enum HashAlgorithmKind
{
    Sha256,
}

/// <summary>
/// 增量块哈希器。CDC 每到一个切点就 Append 一段区间，边界确定后 Finish，
/// 不必为了算哈希再读一遍文件。
/// 非线程安全：每个 worker 自己持有一个实例。
/// </summary>
public sealed class BlockHasher : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _finished;
    private BlockHash _cached;

    /// <summary>当前算法。</summary>
    public static HashAlgorithmKind Algorithm => HashAlgorithmKind.Sha256;

    /// <summary>
    /// 追加一段字节。热路径：<c>AppendData</c> 直接吃 span，不复制到中间数组。
    /// Finish 之后调用属于编程错误，直接抛。
    /// </summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        if (_finished)
        {
            throw new InvalidOperationException("Finish 之后必须先 Reset");
        }

        _hash.AppendData(data);
    }

    /// <summary>
    /// 产出摘要，并把内部状态复位。重复调用返回同一个结果（幂等）：
    /// 上层重试时可以安全地再取一次，不会得到"空输入"的哈希。
    /// </summary>
    public BlockHash Finish()
    {
        if (_finished)
        {
            return _cached;
        }

        Span<byte> digest = stackalloc byte[BlockHash.SizeBytes];
        _hash.TryGetHashAndReset(digest, out _);
        _cached = BlockHash.From(digest);
        _finished = true;
        return _cached;
    }

    /// <summary>丢弃未完成的输入，复用同一实例处理下一块。</summary>
    public void Reset()
    {
        // 没有"提交"语义的复位：取一次摘要直接丢掉，等价于 Initialize。
        Span<byte> sink = stackalloc byte[BlockHash.SizeBytes];
        _hash.TryGetHashAndReset(sink, out _);
        _finished = false;
        _cached = default;
    }

    /// <summary>一次性算完整块的便捷入口。</summary>
    public static BlockHash Compute(ReadOnlySpan<byte> data)
    {
        using var hasher = new BlockHasher();
        hasher.Append(data);
        return hasher.Finish();
    }

    /// <inheritdoc />
    public void Dispose() => _hash.Dispose();
}
