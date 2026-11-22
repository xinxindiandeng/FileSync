using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using FileSync.Core;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Scanner;

/// <summary>USN 能力状态。除 <c>Ok</c> 外都不是异常，而是"该换哪条路"的信号（E1-01）。</summary>
public enum UsnStatus
{
    Ok,
    AccessDenied,
    JournalDeleted,
    RangeTrackingDisabled,
    Unsupported,
    IoError,
}

/// <summary>USN 不可用时该走哪条降级路径。由 ENGN 决定是否真的重扫，SCAN 只给建议。</summary>
public enum ScanFallback
{
    None,
    FullReconcile,
    Fsw,
}

/// <summary>
/// 一条 USN 记录（V2/V3 归一化）。128 位文件 ID 只保留低 64 位 ——
/// 与 <see cref="RawEntry.FileId"/> 和索引的 <c>fs_file_id</c> 同宽；ReFS 上 128 位 ID 的
/// 高位碰撞概率极低但非零（ponytail：真遇到再扩列）。
/// </summary>
public readonly record struct UsnRecordV3(
    ulong FileId,
    ulong ParentFileId,
    long Usn,
    uint Reason,
    string Name,
    bool IsDirectory);

/// <summary>一次批量读取的结果。<see cref="NewLastUsn"/> 已做过单调保护（不小于入参）。</summary>
public readonly record struct UsnBatch(
    IReadOnlyList<UsnRecordV3> Records,
    long NewLastUsn,
    UsnStatus Status);

/// <summary>
/// USN 增量读取（SCAN-M02）。<c>TryOpen</c> 打不开卷（无管理员/非 NTFS）时返回状态而不是抛，
/// 让 Host 能降级到 FSW；<c>ReadBatchAsync</c> 的阻塞由 <c>Timeout</c> 控制，取消只在下一次进入前生效
/// （DeviceIoControl 不支持 CancellationToken，ponytail：需要强杀时用 CancelIoEx）。
/// </summary>
public sealed partial class UsnReader
{
    private const uint GenericRead = 0x80000000;
    private const uint ShareAll = 0x00000007; // READ | WRITE | DELETE
    private const uint OpenExisting = 3;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorInvalidFunction = 1;
    private const uint ErrorInvalidParameter = 87;
    private const uint ErrorJournalDeleteInProgress = 1178;
    private const uint ErrorJournalNotActive = 1179;
    private const uint ErrorJournalEntryDeleted = 1181;

    /// <summary>CTL_CODE(FILE_DEVICE_FILE_SYSTEM=9, 61/46, METHOD_BUFFERED, FILE_ANY_ACCESS)。</summary>
    private const uint QueryUsnJournalCtl = 0x000900F4;

    private const uint ReadUsnJournalCtl = 0x000900B8;

    private const int ReadBufferSize = 64 * 1024;

    private readonly UsnSession _session;

    /// <summary>会话本身由 <see cref="TryOpen"/> 产出；reader 只是无状态外壳，可随时重建。</summary>
    public UsnReader(UsnSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <summary>打开卷并确认 journal 可用。无权限/无 journal → false + 状态，不抛。</summary>
    public static bool TryOpen(char volume, out UsnSession session, out UsnStatus status)
    {
        session = null!;

        if (!OperatingSystem.IsWindows())
        {
            status = UsnStatus.Unsupported;
            return false;
        }

        var letter = char.ToUpperInvariant(volume);
        if (!char.IsAsciiLetter(letter))
        {
            status = UsnStatus.Unsupported;
            return false;
        }

        var handle = CreateFile($@"\\.\{letter}:", GenericRead, ShareAll, 0, OpenExisting, 0, 0);
        if (handle.IsInvalid)
        {
            status = (uint)Marshal.GetLastWin32Error() == ErrorAccessDenied
                ? UsnStatus.AccessDenied
                : UsnStatus.IoError;
            return false;
        }

        var query = QueryJournal(handle, out _, out _, out var journalId);
        if (query != UsnStatus.Ok)
        {
            handle.Dispose();
            status = query;
            return false;
        }

        session = new UsnSession(letter, handle, journalId);
        status = UsnStatus.Ok;
        return true;
    }

    /// <summary>查询 journal 边界。失败返回状态，输出参数置 0。</summary>
    public static unsafe UsnStatus QueryJournal(
        SafeFileHandle v,
        out long firstUsn,
        out long nextUsn,
        out ulong journalId)
    {
        firstUsn = 0;
        nextUsn = 0;
        journalId = 0;

        var data = default(UsnJournalData);
        if (!DeviceIoControl(v, QueryUsnJournalCtl, null, 0, &data, (uint)sizeof(UsnJournalData), out var returned, 0))
        {
            var error = (uint)Marshal.GetLastWin32Error();
            return error switch
            {
                ErrorAccessDenied => UsnStatus.AccessDenied,
                ErrorInvalidFunction or ErrorJournalNotActive => UsnStatus.Unsupported,
                _ => UsnStatus.IoError,
            };
        }

        if (returned < sizeof(UsnJournalData))
        {
            return UsnStatus.IoError;
        }

        firstUsn = data.FirstUsn;
        nextUsn = data.NextUsn;
        journalId = data.UsnJournalId;
        return UsnStatus.Ok;
    }

    /// <summary>
    /// 从 <paramref name="lastUsn"/> 开始读一批（最多约 64 KiB 记录）。
    /// <paramref name="timeout"/> 内没有新记录返回空批次 + Ok；日志被覆盖返回 JournalDeleted。
    /// </summary>
    public unsafe ValueTask<UsnBatch> ReadBatchAsync(long lastUsn, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var query = QueryJournal(_session.Handle, out var firstUsn, out _, out var journalId);
        if (query != UsnStatus.Ok)
        {
            return ValueTask.FromResult(new UsnBatch([], lastUsn, query));
        }

        _session.JournalId = journalId;

        // 断点早于 journal 起点 = 停机太久，中间记录已被环形缓冲覆盖。
        if (lastUsn < firstUsn)
        {
            return ValueTask.FromResult(new UsnBatch([], lastUsn, UsnStatus.JournalDeleted));
        }

        var input = new ReadJournalData
        {
            StartUsn = lastUsn,
            ReasonMask = uint.MaxValue,
            ReturnOnlyOnClose = 0,
            Timeout = (ulong)Math.Max(0, timeout.Ticks),
            BytesToWaitFor = 0,
            UsnJournalId = journalId,
            MinMajorVersion = 2,
            MaxMajorVersion = 3,
        };

        var buffer = new byte[ReadBufferSize];
        fixed (byte* output = buffer)
        {
            if (!DeviceIoControl(
                    _session.Handle,
                    ReadUsnJournalCtl,
                    &input,
                    (uint)sizeof(ReadJournalData),
                    output,
                    (uint)buffer.Length,
                    out var returned,
                    0))
            {
                return ValueTask.FromResult(new UsnBatch([], lastUsn, MapReadError((uint)Marshal.GetLastWin32Error())));
            }

            if (returned < sizeof(long))
            {
                return ValueTask.FromResult(new UsnBatch([], lastUsn, UsnStatus.Ok));
            }

            // 输出前 8 字节是"下次从这里读"的 USN。
            var next = BitConverter.ToInt64(buffer, 0);
            var records = Parse(buffer.AsSpan(sizeof(long), (int)returned - sizeof(long)));
            return ValueTask.FromResult(new UsnBatch(records, Math.Max(next, lastUsn), UsnStatus.Ok));
        }
    }

    /// <summary>USN 记录 → 统一变更形状（CORE-M06 归一化，不自带优先级逻辑）。</summary>
    public static ChangeEvent MapReason(in UsnRecordV3 r) =>
        ChangeEvent.Normalize(r.Reason, r.FileId, r.ParentFileId, r.Name) with { IsDirectory = r.IsDirectory };

    /// <summary>日志滚了 → 全量；无权限/无 journal → FSW。</summary>
    public static ScanFallback DecideFallback(UsnStatus s) => s switch
    {
        UsnStatus.Ok or UsnStatus.RangeTrackingDisabled => ScanFallback.None,
        UsnStatus.AccessDenied or UsnStatus.Unsupported => ScanFallback.Fsw,
        _ => ScanFallback.FullReconcile,
    };

    /// <summary>
    /// 断点落盘。写失败必须冒泡 <see cref="StorageException"/>：丢断点的代价是下次全盘重扫，
    /// 静默吞掉等于让用户永远不知道为什么慢。
    /// </summary>
    public static ValueTask PersistCheckpointAsync(UsnSession s, long lastUsn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(s);
        return WriteCheckpointAsync(s.CheckpointPath, lastUsn, ct);
    }

    /// <summary>原子写：同目录临时文件 → 覆盖改名。断电只会剩下旧断点或新断点，不会截断。</summary>
    internal static async ValueTask WriteCheckpointAsync(string path, long lastUsn, CancellationToken ct)
    {
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var stream = new FileStream(
                temp,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var bytes = Encoding.UTF8.GetBytes(lastUsn.ToString(CultureInfo.InvariantCulture));
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StorageException($"USN 断点写入失败：{path}", ex);
        }
    }

    /// <summary>解析 V2/V3 混合记录流。长度字段不合法即停止（保护越界读）。</summary>
    internal static List<UsnRecordV3> Parse(ReadOnlySpan<byte> buffer)
    {
        var records = new List<UsnRecordV3>();

        var offset = 0;
        while (offset + 8 <= buffer.Length)
        {
            var length = (int)BitConverter.ToUInt32(buffer[offset..]);
            if (length < 8 || offset + length > buffer.Length)
            {
                break;
            }

            var major = BitConverter.ToUInt16(buffer[(offset + 4)..]);
            var record = buffer.Slice(offset, length);

            switch (major)
            {
                case 2:
                    records.Add(ParseV2(record));
                    break;
                case 3:
                    records.Add(ParseV3(record));
                    break;
            }

            offset += length;
        }

        return records;
    }

    private static UsnRecordV3 ParseV2(ReadOnlySpan<byte> r)
    {
        var fileId = BitConverter.ToUInt64(r[8..]);
        var parentId = BitConverter.ToUInt64(r[16..]);
        var usn = BitConverter.ToInt64(r[24..]);
        var reason = BitConverter.ToUInt32(r[40..]);
        var attributes = BitConverter.ToUInt32(r[52..]);
        var nameLength = BitConverter.ToUInt16(r[56..]);
        var nameOffset = BitConverter.ToUInt16(r[58..]);

        return Build(fileId, parentId, usn, reason, attributes, r, nameOffset, nameLength);
    }

    private static UsnRecordV3 ParseV3(ReadOnlySpan<byte> r)
    {
        // 128 位 ID 取低 64 位（前 8 字节，小端）。
        var fileId = BitConverter.ToUInt64(r[8..]);
        var parentId = BitConverter.ToUInt64(r[24..]);
        var usn = BitConverter.ToInt64(r[40..]);
        var reason = BitConverter.ToUInt32(r[56..]);
        var attributes = BitConverter.ToUInt32(r[68..]);
        var nameLength = BitConverter.ToUInt16(r[72..]);
        var nameOffset = BitConverter.ToUInt16(r[74..]);

        return Build(fileId, parentId, usn, reason, attributes, r, nameOffset, nameLength);
    }

    private static UsnRecordV3 Build(
        ulong fileId,
        ulong parentId,
        long usn,
        uint reason,
        uint attributes,
        ReadOnlySpan<byte> record,
        int nameOffset,
        int nameLength)
    {
        var name = nameOffset + nameLength <= record.Length
            ? Encoding.Unicode.GetString(record.Slice(nameOffset, nameLength))
            : string.Empty;

        return new UsnRecordV3(
            fileId,
            parentId,
            usn,
            reason,
            name,
            (attributes & (uint)FileAttributes.Directory) != 0);
    }

    private static UsnStatus MapReadError(uint error) => error switch
    {
        ErrorAccessDenied => UsnStatus.AccessDenied,
        ErrorJournalEntryDeleted or ErrorJournalDeleteInProgress => UsnStatus.JournalDeleted,
        // 87/1179 常见于 journal id 变了（重建）或卷换了：按"需要重扫"处理，安全侧失败。
        ErrorInvalidParameter or ErrorJournalNotActive => UsnStatus.JournalDeleted,
        _ => UsnStatus.IoError,
    };

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(
        SafeFileHandle device,
        uint ioControlCode,
        void* inBuffer,
        uint inBufferSize,
        void* outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        nint overlapped);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct UsnJournalData
    {
        public ulong UsnJournalId;
        public long FirstUsn;
        public long NextUsn;
        public long LowestValidUsn;
        public long MaxUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    /// <summary>READ_USN_JOURNAL_DATA_V1，Pack=1 保证 44 字节（V0 是 40）。</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ReadJournalData
    {
        public long StartUsn;
        public uint ReasonMask;
        public uint ReturnOnlyOnClose;
        public ulong Timeout;
        public ulong BytesToWaitFor;
        public ulong UsnJournalId;
        public ushort MinMajorVersion;
        public ushort MaxMajorVersion;
    }
}
