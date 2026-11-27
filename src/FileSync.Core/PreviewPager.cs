namespace FileSync.Core;

/// <summary>
/// 预览分页的切点规则。**纯函数**：只决定"这一页在哪里结束"，不做 IO、不认识文件。
/// 之所以单独抽出来：分页的正确性全在切点上（拼不回去、切出半个字符、每页只前进几字节），
/// 而这些都能用内存数据验完，不需要起 daemon。
/// </summary>
public static class PreviewPager
{
    /// <summary>
    /// 单页字节上限 = 480 KiB。不是随手取整：预览文本要装进 1 MiB 的 NDJSON 帧，
    /// 而 ASCII 最坏转义倍数是 2（换行 1→2 字节），480 KiB × 2 = 983,040，
    /// 给信封留出约 64 KiB 余量。超过这个值的"页"注定装不下，不是"更大的预览"。
    /// </summary>
    public const int MaxPageBytes = 480 * 1024;

    /// <summary>内容指纹：大小 + 修改时间 + 首块内容的 FNV-1a。跨页一致才允许继续拼。</summary>
    public static string Token(long size, long mtimeTicks, ReadOnlySpan<byte> head)
    {
        var hash = 1469598103934665603UL; // FNV-1a 64 偏移基
        foreach (var b in head)
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        hash ^= (ulong)size;
        hash *= 1099511628211UL;
        hash ^= (ulong)mtimeTicks;
        return $"{size:x}-{hash:x16}";
    }

    /// <summary>
    /// 把「用户随手给的一个字节位置」推到下一行行首，返回需要向后跳过的字节数。
    /// <para>
    /// 只在**新的预览起点**上用（跳到末尾、按行定位）：用户给的位置多半落在一行中间，
    /// 从半行开始读，界面第一行就是残缺的。翻页续读**不能**用它 ——
    /// 超大单行文件的下一页起点本来就在行中间（<c>Cut</c> 的 <c>AtLineStart=false</c>），
    /// 对齐会把中间那几十万字节整段跳过，拼回去就少了一块。
    /// </para>
    /// <para>
    /// 返回 -1 表示窗口里没有换行（超大单行）：调用方应原地不动、把 <c>AtLineStart</c> 置 false。
    /// </para>
    /// </summary>
    public static int AlignToLineStart(ReadOnlySpan<byte> window, bool alreadyAtLineStart)
    {
        if (alreadyAtLineStart || window.IsEmpty)
        {
            return 0;
        }

        var newline = window.IndexOf((byte)'\n');
        return newline < 0 ? -1 : newline + 1;
    }

    /// <summary>
    /// 决定本页消费多少字节、下一页起点是否落在行首。
    /// <para>
    /// 规则（按序）：① 窗口内最后一个换行且位置过半 → 切在换行**之后**（界面能把两页当连续文本拼）；
    /// ② 没有合适换行（压缩成一行的 JSON、minified 日志）→ 回退到 UTF-8 字符边界，
    /// 并标记 <c>AtLineStart=false</c>，界面知道这一页是"接着上一页的半行"。
    /// </para>
    /// </summary>
    public static (int Consumed, bool AtLineStart) Cut(ReadOnlySpan<byte> window)
    {
        if (window.IsEmpty)
        {
            return (0, true);
        }

        // ① 行边界优先，但不许"只前进几个字节"：切点必须落在窗口后半段。
        var newline = window.LastIndexOf((byte)'\n');
        if (newline >= window.Length / 2)
        {
            return (newline + 1, true);
        }

        // ② 退到 UTF-8 边界。先跳过续字节（10xxxxxx），再按首字节算这个字符需要几个字节：
        //    够 → 整个字符留在本页；不够 → 整个字符让给下一页（宁可少给，不能给半个）。
        var cut = window.Length;
        var guard = 0;
        while (cut > 0 && guard < 3 && (window[cut - 1] & 0xC0) == 0x80)
        {
            cut--;
            guard++;
        }

        if (cut > 0)
        {
            var leadIndex = cut - 1;
            var lead = window[leadIndex];
            var need = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
            var have = window.Length - leadIndex;
            cut = have >= need ? leadIndex + need : leadIndex;
        }

        // 极端：整窗都是续字节（对端给了坏数据）。强制前进，否则调用方会原地打转。
        if (cut <= 0)
        {
            cut = window.Length;
        }

        return (cut, false);
    }
}
