namespace FileSync.Storage;

/// <summary>
/// <c>entry.type</c> 的取值（架构 §5.2）。**数字是落库值，不许改**：
/// 已经写进索引库的 0/1/2 一旦重新解释，旧库会被读出另一棵树。
/// </summary>
public static class EntryType
{
    public const int File = 0;
    public const int Directory = 1;
    public const int Symlink = 2;
}
