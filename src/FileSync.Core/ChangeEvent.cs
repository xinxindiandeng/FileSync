namespace FileSync.Core;

/// <summary>归一化后的变更种类。三种来源（USN/FSW/全量）都必须产出这同一种形状。</summary>
public enum ChangeKind
{
    Created,
    Modified,
    Deleted,
    Renamed,
    MetadataOnly,
}

/// <summary>
/// 自写回声指纹（评审 G2）。只保留身份字段：抑制判定只回答"这条变更是不是我刚写的"，
/// 内容字段（size/mtime/hash）留给持久化的 pending-echo 表，不在这里猜。
/// </summary>
public readonly record struct EchoFingerprint(ulong FileId, string Name);

/// <summary>
/// 变更事件。ENGN 只依赖这个形状，不需要知道它来自 USN、FSW 还是全量扫描。
/// </summary>
public readonly record struct ChangeEvent(
    ChangeKind Kind,
    ulong FileId,
    ulong ParentFileId,
    string Name,
    string? OldName,
    bool IsDirectory)
{
    // USN Reason 位。数值来自 Windows 定义，属于协议格式常量，不能随手改。
    public const uint ReasonDataOverwrite = 0x00000001;
    public const uint ReasonDataExtend = 0x00000002;
    public const uint ReasonDataTruncation = 0x00000004;
    public const uint ReasonRenameOldName = 0x00000010;
    public const uint ReasonRenameNewName = 0x00000020;
    public const uint ReasonFileCreate = 0x00000100;
    public const uint ReasonFileDelete = 0x00000200;

    /// <summary>
    /// 把 USN 的 Reason 位掩码归一化成 <see cref="ChangeKind"/>。
    /// 优先级固定为 删除 &gt; 重命名 &gt; 创建 &gt; 数据修改 &gt; 仅元数据；
    /// 未知位落到 MetadataOnly，不推进 seq（否则一次 attrib 全盘扫描会把索引 seq 打乱）。
    /// </summary>
    public static ChangeEvent Normalize(uint usnReason, ulong fileId, ulong parentId, ReadOnlySpan<char> name)
    {
        ChangeKind kind;

        if ((usnReason & ReasonFileDelete) != 0)
        {
            kind = ChangeKind.Deleted;
        }
        else if ((usnReason & (ReasonRenameOldName | ReasonRenameNewName)) != 0)
        {
            kind = ChangeKind.Renamed;
        }
        else if ((usnReason & ReasonFileCreate) != 0)
        {
            kind = ChangeKind.Created;
        }
        else if ((usnReason & (ReasonDataOverwrite | ReasonDataExtend | ReasonDataTruncation)) != 0)
        {
            kind = ChangeKind.Modified;
        }
        else
        {
            kind = ChangeKind.MetadataOnly;
        }

        return new ChangeEvent(kind, fileId, parentId, name.ToString(), null, false);
    }

    /// <summary>
    /// 是否是自己刚写入的文件产生的回声。优先比 FileId（FSW 事件为 0，退回按名字比）。
    /// 路径大小写不敏感，与 Windows 语义一致。
    /// </summary>
    public static bool IsSelfWrite(in ChangeEvent e, in EchoFingerprint fp) =>
        e.FileId != 0
            ? e.FileId == fp.FileId
            : string.Equals(e.Name, fp.Name, StringComparison.OrdinalIgnoreCase);
}
