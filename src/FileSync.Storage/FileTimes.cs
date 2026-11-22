using FileSync.Core;

namespace FileSync.Storage;

/// <summary>
/// 时间戳落盘。接收文件之后必须把 mtime 设成对端给的值，否则下一次全量扫描会看到
/// "mtime 变了" → 本地版本 +1 → 一份刚收下来的内容被当成新修改推回去，形成回环。
///
/// 单独抽出来是因为它**会失败**：文件刚写完可能被索引器/杀软短暂持有，
/// <c>SetLastWriteTimeUtc</c> 抛 IOException 是常态。失败不回滚已提交的数据 ——
/// 内容已经原子落盘了，时间戳差几毫秒不该让整次同步失败。
/// </summary>
public static class FileTimes
{
    /// <summary>把文件的最后写入时间设为 <paramref name="utcTicks"/>（UTC ticks）。失败返回 false。</summary>
    public static bool TrySetLastWriteUtc(string fullPath, long utcTicks)
    {
        if (utcTicks <= 0)
        {
            return false;
        }

        try
        {
            File.SetLastWriteTimeUtc(fullPath, new DateTime(utcTicks, DateTimeKind.Utc));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
