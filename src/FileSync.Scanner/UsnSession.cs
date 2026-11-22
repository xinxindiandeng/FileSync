using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Scanner;

/// <summary>
/// 一次 USN 会话：卷句柄 + journal id + 断点文件位置。
/// 句柄是独占资源，用完必须 Dispose；Host 负责在服务停止时释放。
/// </summary>
public sealed class UsnSession : IDisposable
{
    internal UsnSession(char volume, SafeFileHandle handle, ulong journalId)
    {
        Volume = volume;
        Handle = handle;
        JournalId = journalId;

        // 默认放本机用户目录：断点只对这台机器有意义，绝不能进同步根被同步出去。
        // Host 可以改成自己的位置（例如索引库旁边的 sidecar 文件）。
        CheckpointPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FSync",
            "usn",
            $"{volume}.checkpoint");
    }

    public char Volume { get; }

    /// <summary>journal 被重建后 id 会变；<see cref="UsnReader.ReadBatchAsync"/> 会刷新它。</summary>
    public ulong JournalId { get; internal set; }

    /// <summary>断点文件路径（十进制 last_usn，UTF-8）。</summary>
    public string CheckpointPath { get; set; }

    internal SafeFileHandle Handle { get; }

    /// <summary>读取断点。文件不存在/内容损坏 → false（调用方按"从头读"处理）。</summary>
    public bool TryReadCheckpoint(out long lastUsn)
    {
        lastUsn = 0;
        try
        {
            var text = File.ReadAllText(CheckpointPath).Trim();
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out lastUsn)
                && lastUsn >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose() => Handle.Dispose();
}
