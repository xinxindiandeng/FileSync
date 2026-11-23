using System.Buffers;

namespace FileSync.Core;

/// <summary>
/// 一块已到手的字节（TRAN-M03 的载荷，STOR 读块也复用它）。
///
/// **为什么放在 CORE 而不是 TRAN**：收块（Transport）与读块（Storage）必须交出同一种东西，
/// 否则两处各有一个"带 hash 的缓冲区"，中间必然多一次复制 —— 而大文件同步的每一次复制都是
/// 实打实的带宽。CORE 是两边都依赖的共享内核，放这里既不引入新依赖，也不需要任何 I/O。
///
/// 所有权：构造后由本对象独占，<see cref="Dispose"/> 归还到 <see cref="ArrayPool{T}"/>。
/// 归还后 <see cref="Data"/> 立刻失效（读它是 use-after-free 的托管版本：拿到的是别人正在写的数组）。
/// 因此调用方必须在**同一次** <c>await</c> 链内用完，不得把 <see cref="Data"/> 存进字段。
/// </summary>
public sealed class BlockPayload : IDisposable
{
    /// <summary>
    /// 单块上限 8 MiB。它同时是 CDC 第 4 档的 <c>Max</c>（见 <see cref="CdcParams"/>），
    /// 也是帧上限的基数（<c>FrameWriter.MaxFrameBytes = MaxBlockBytes + 包装余量</c>）。
    ///
    /// **这个值不是随手定的**：上一版这里是 16 MiB，而帧上限是 8 MiB，于是 >256 MiB 的文件
    /// 必然产生装不进帧的块 —— 写泵抛异常、连接被关，大文件永远传不完。两个常量分处两个项目、
    /// 各自看着都"合理"，直到真的传一个 300 MiB 的文件才碰面（`tools/check-bigfile.sh` 就是那次碰面）。
    /// 现在的关系是单向派生：块上限是事实，帧上限由它算出来，改一处不会漏另一处。
    /// </summary>
    public const int MaxBlockBytes = 8 << 20;

    private byte[]? _buffer;

    /// <summary>接管一个池化数组的前 <paramref name="length"/> 字节。<paramref name="buffer"/> 必须来自 ArrayPool。</summary>
    public BlockPayload(byte[] buffer, int length, BlockHash hash)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        if ((uint)length > (uint)buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        _buffer = buffer;
        Length = length;
        Hash = hash;
    }

    /// <summary>有效字节数。可能远小于底层数组长度（池化数组通常更大）。</summary>
    public int Length { get; }

    /// <summary>内容摘要。**它由生产者填入，消费者必须自己复核**，不能当"已校验"的凭证。</summary>
    public BlockHash Hash { get; }

    /// <summary>有效区间。仅在未 <see cref="Dispose"/> 时可用。</summary>
    public ReadOnlyMemory<byte> Data
    {
        get
        {
            var buffer = _buffer ?? throw new ObjectDisposedException(nameof(BlockPayload));
            return buffer.AsMemory(0, Length);
        }
    }

    /// <summary>复制一段字节进池化缓冲。源数组可以是 protobuf 的 ByteString 或文件读缓冲。</summary>
    public static BlockPayload Copy(ReadOnlySpan<byte> source, BlockHash hash)
    {
        if (source.Length > MaxBlockBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(source), $"块 {source.Length} B 超过上限 {MaxBlockBytes} B");
        }

        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(source.Length, 1));
        source.CopyTo(buffer);
        return new BlockPayload(buffer, source.Length, hash);
    }

    /// <summary>租一个空缓冲（读文件到一半失败时也要归还，所以由调用方 finally 处理）。</summary>
    public static byte[] Rent(int size) => ArrayPool<byte>.Shared.Rent(Math.Max(size, 1));

    /// <summary>幂等：重复 Dispose 不会把同一个数组归还两次（那会让池里出现同一数组的两个所有者）。</summary>
    public void Dispose()
    {
        var buffer = _buffer;
        if (buffer is null)
        {
            return;
        }

        _buffer = null;
        ArrayPool<byte>.Shared.Return(buffer);
    }
}
