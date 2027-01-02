using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FileSync.Core;
using FileSync.Core.Diagnostics;
using FileSync.Ipc;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using FileSync.Storage;
using Google.Protobuf;
using WireFileEntry = FileSync.Protocol.Wire.FileEntry;

namespace FileSync.Host;

/// <summary>
/// HOST-M07：不依赖 UI、不依赖测试框架的自检入口。
/// 退出码即结论（0 通过 / 1 失败），供安装包与 CI 直接调用。
///
/// <c>--inject-failure=N</c> 是**反证开关**（架构 §17.E.3）：把第 N 项断言强制判红。
/// 没有它，这个自检永远只会返回 0，和 <c>echo PASS</c> 没有区别 —— M0 的验收要求
/// "探针必须有能力变红"，所以这个参数不是装饰。
/// </summary>
internal static class HostSelfTest
{
    /// <summary>
    /// 造一段足够长的真实调用栈（栈截断断言需要它）。
    /// 长消息必须由**被抛出的那个**异常携带：未抛出的异常 <c>StackTrace</c> 是 null，
    /// 断言会退化成"空栈也通过"。
    /// 返回值参与运算，是为了让递归调用**不在尾位置**：ILC（AOT）会把尾递归折叠成循环，
    /// 实测 AOT 下 800 层递归只剩 1 帧栈（127 字符），JIT 下同一断言却通过。
    /// </summary>
    private static int DeepThrow(int depth, string message)
    {
        if (depth <= 0)
        {
            throw new InvalidOperationException(message);
        }

        return DeepThrow(depth - 1, message) + 1;
    }

    /// <summary>
    /// 删临时目录，失败不回传。句柄释放有延迟（Windows 上杀毒/索引器会短暂持有），
    /// 而"残留一个临时目录"不该让一条本来通过的断言变红。
    /// </summary>
    private static void TryDeleteTree(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// 断言"这段配置必须被判错"。抽成一个方法是为了让每个用例不必各写一遍捕获块 ——
    /// 本仓库把捕获数量当冻结预算（`tools/gates/exception-manifest.txt`），
    /// 重复的捕获点会被静态门禁判成"新增边界"，逼着人为复制粘贴扩预算。
    ///
    /// 注意：门禁按 `\bcatch\b` 逐行统计，**注释里出现这个英文词也会被计数** ——
    /// 所以要写"捕获块"而不是那个关键字，否则文档注释会凭空多出冻结预算。
    /// </summary>
    private static async Task<bool> LoadThrowsAsync(string path) => await LoadErrorAsync(path) is not null;

    /// <summary>文本路径的"必须被判错"（<see cref="LoadThrowsAsync"/> 的 Parse 版）：预览上限等纯校验用。</summary>
    private static bool ParseThrows(string text)
    {
        try
        {
            _ = ConfigLoader.Parse(text);
            return false;
        }
        catch (ConfigException)
        {
            return true;
        }
    }

    /// <summary>
    /// 要求异常消息里出现指定片段：「抛了」不等于「因为对的原因抛」。
    /// 例：allowUnpaired 与白名单冲突的配置，也可能因为白名单里设备未配对而抛 ——
    /// 只断言"抛了"就会在错误的修复上保持绿色。
    /// </summary>
    private static async Task<bool> LoadThrowsWithAsync(string path, string fragment) =>
        await LoadErrorAsync(path) is { } message && message.Contains(fragment, StringComparison.Ordinal);

    /// <summary>加载成功返回 null，<see cref="ConfigException"/> 返回其消息（其余异常照常抛）。</summary>
    private static async Task<string?> LoadErrorAsync(string path)
    {
        try
        {
            await ConfigLoader.LoadAsync(path, CancellationToken.None);
            return null;
        }
        catch (ConfigException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>期望覆盖的检查项数量；少于此数说明自检骨架被删过。当前实测 112。</summary>
    public const int MinimumChecks = 100;

    public static async Task<bool> RunAsync(int injectFailure = 0)
    {
        var failed = 0;
        var index = 0;

        void Record(string name, bool ok, string detail)
        {
            index++;
            if (injectFailure == index)
            {
                ok = false;
                detail = "inject-failure：" + detail;
            }

            ConsoleOut.Line($"{(ok ? "PASS" : "FAIL")}  {name}  ({detail})");
            if (!ok)
            {
                failed++;
            }
        }

        void Check(string name, Func<bool> test)
        {
            try
            {
                var ok = test();
                Record(name, ok, ok ? "ok" : "断言不成立");
            }
            catch (Exception ex)
            {
                Record(name, false, ex.GetType().Name + "：" + ex.Message);
            }
        }

        // 配置的断言必须真的 await（不能 GetAwaiter().GetResult()：那是 check-banned 的禁用写法）。
        async Task CheckAsync(string name, Func<Task<bool>> test)
        {
            try
            {
                var ok = await test().ConfigureAwait(false);
                Record(name, ok, ok ? "ok" : "断言不成立");
            }
            catch (Exception ex)
            {
                Record(name, false, ex.GetType().Name + "：" + ex.Message);
            }
        }

        Check("版本协商：同版本可连", () => IpcVersion.Negotiate([1], [1]) == 1);
        Check("版本协商：无交集拒绝", () => IpcVersion.Negotiate([1], [2]) is null);

        // 热重载走 ConfigLoader.Parse（解析已读到的文本），不走 LoadAsync（会再读一次文件）。
        // 两条路径必须同一套校验与文案，否则"文件加载能过、热重载判死"只会在改配置时暴露。
        // 夹具用平台绝对路径：Windows 的 C:/data 在 Unix 上不是绝对路径（Path.IsPathFullyQualified=false）。
        // 否则非 Windows 上两条断言都会先撞"必须是绝对路径"，重复 id 那条会被误判通过。
        static string AbsPath(string leaf) => OperatingSystem.IsWindows() ? $"C:/{leaf}" : $"/{leaf}";

        Check("配置：文本解析与文件读取同一套校验", () =>
            ConfigLoader.Parse(
                    $$"""{"folders":[{"id":"f1","path":"{{AbsPath("data")}}","mode":"sendReceive"}]}""")
                .Folders is [{ Id: "f1" }]);

        Check("配置：文本解析同样执行语义校验（重复 id 判死）", () =>
        {
            try
            {
                ConfigLoader.Parse(
                    $$"""{"folders":[{"id":"dup","path":"{{AbsPath("a")}}"},{"id":"dup","path":"{{AbsPath("b")}}"}]}""");
                return false;
            }
            catch (ConfigException)
            {
                return true;
            }
        });

        Check("配置：语法错给出行列号（不是一句 ToString）", () =>
        {
            try
            {
                ConfigLoader.Parse("""{"folders":[}""");
                return false;
            }
            catch (ConfigException ex)
            {
                return ex.Message.Contains("第 1 行", StringComparison.Ordinal);
            }
        });

        // preview.maxBytes 现在是**总量**（界面按页续取），所以一帧装不下不再是它的天条：
        // 1 MiB 合法（默认 256 KiB 的 4 倍），超过 16 MiB 才是"读不动"的产品上限。
        Check("配置：preview 缺省 = 256 KiB", () =>
            ConfigLoader.Parse("""{"folders":[]}""").Preview.MaxBytes == PreviewSection.DefaultBytes);

        Check("配置：preview.maxBytes 低于 4 KiB 判错", () =>
            ParseThrows("""{"preview":{"maxBytes":1024},"folders":[]}"""));

        Check("配置：preview.maxBytes 1 MiB 合法（分页后不再受单帧限制）", () =>
            ConfigLoader.Parse("""{"preview":{"maxBytes":1048576},"folders":[]}""").Preview.MaxBytes == 1048576);

        Check("配置：preview.maxBytes 超过 16 MiB 判错", () =>
            ParseThrows("""{"preview":{"maxBytes":16777217},"folders":[]}"""));

        Check("配置：未知 versioning.policy → 判错", () =>
            ParseThrows("""{"versioning":{"policy":"weird"},"folders":[]}"""));

        Check("配置：versioning.keep 负数判错", () =>
            ParseThrows("""{"versioning":{"policy":"simple","keep":-1},"folders":[]}"""));

        Check("配置：versioning.policy 大小写归一为 simple", () =>
            ConfigLoader.Parse("""{"versioning":{"policy":"SIMPLE","keep":3},"folders":[]}""").Versioning.Policy == "simple");

        Check("配置：versioning 缺省映射 staggered", () =>
            VersioningPolicy.Resolve(ConfigLoader.Parse("""{"folders":[]}""").Versioning).Kind == VersionStrategyKind.Staggered);

        Check("配置：versioning simple keep 映射到 VersionStrategy", () =>
            VersioningPolicy.Resolve(
                ConfigLoader.Parse("""{"versioning":{"policy":"simple","keep":3},"folders":[]}""").Versioning)
            is { Kind: VersionStrategyKind.Simple, KeepRecent: 3 });

        Check("索引收件箱：正常两批能收齐", () =>
        {
            var inbox = new IndexInbox();
            inbox.Accept(new IndexMessage { Folder = "f", Batch = 0, BatchCount = 2 });
            inbox.Accept(new IndexMessage { Folder = "f", Batch = 1, BatchCount = 2 });
            return inbox.Completion.Task.IsCompletedSuccessfully;
        });

        Check("索引收件箱：超上限时明确失败（而不是无限吃内存）", () =>
        {
            // 上限缩到 1 KiB，让两批各 900 字节的条目必然越界；真实默认值是 1 GiB。
            var inbox = new IndexInbox(maxBytes: 1024);

            var first = new IndexMessage { Folder = "f", Batch = 0, BatchCount = 2 };
            first.Entries.Add(new WireFileEntry { Path = new string('a', 900) });
            var second = new IndexMessage { Folder = "f", Batch = 1, BatchCount = 2 };
            second.Entries.Add(new WireFileEntry { Path = new string('b', 900) });

            inbox.Accept(first);
            var notFaultedAfterFirst = !inbox.Completion.Task.IsFaulted;
            var keptSecond = inbox.Accept(second);

            // 第一条正常收下；第二条越界后必须：拒收 + 把已收的丢掉 + 用协议错误结束等待。
            return notFaultedAfterFirst
                   && !keptSecond
                   && inbox.Completion.Task.IsFaulted
                   && inbox.Completion.Task.Exception?.InnerException is ProtocolException;
        });

        Check("信封：NDJSON 往返", () =>
        {
            var payload = NdjsonCodec.ToElement(
                new CommandResultDto(true, "hello"),
                IpcJsonContext.Relaxed.CommandResultDto);
            var line = NdjsonCodec.Serialize(Envelope.Push(IpcProtocol.Events.Status, 7, payload));
            return NdjsonCodec.TryParse(line, out var parsed)
                   && parsed is not null
                   && parsed.Event == IpcProtocol.Events.Status
                   && parsed.Seq == 7;
        });

        // 这一项必须真的 await：GetAwaiter().GetResult() 会把异常栈压平，
        // 而且它本身就是 check-banned 的禁用写法（同步阻塞异步）。
        var oversizedRejected = false;
        var oversized = new string('a', IpcProtocol.MaxFrameBytes + 16) + "\n";
        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(oversized)))
        {
            try
            {
                _ = await new NdjsonReader(stream)
                    .ReadLineAsync(IpcProtocol.MaxFrameBytes, CancellationToken.None);
            }
            catch (IpcFrameTooLargeException)
            {
                oversizedRejected = true;
            }
        }

        Check("帧：超限即拒绝", () => oversizedRejected);

        // ───────── 分页预览：真实文件、走 PreviewReader 本身 ─────────
        // 这里验三件"算不出来只能量"的事：拼得回去、每页装得进帧、跨页改了会被判死。
        var pageDir = Path.Join(Path.GetTempPath(), "fsync-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pageDir);
        var pageFile = Path.Join(pageDir, "big.log");
        // 无 BOM 的 UTF-8：日志文件的实际形态。写 BOM 的话"第 2 行偏移 = 第一行字节数"会差 3 字节，
        // 而那是夹具的问题不是定位的问题 —— 断言必须量的是被测逻辑。
        await File.WriteAllTextAsync(
            pageFile,
            string.Concat(Enumerable.Repeat("2026-11-27T10:00:00 INFO 同步 abcdefghijklmnopqrstuvwxyz\n", 20000)),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var pageSize = new FileInfo(pageFile).Length;
        var pageBudget = (int)Math.Min(pageSize, PreviewSection.TotalUpperBytes);
        var assembled = 0L;
        var pageCount = 0;
        var framePeak = 0;
        var pageToken = string.Empty;
        var pageOffset = 0L;
        while (pageOffset < pageSize)
        {
            var page = await PreviewReader
                .ReadPageAsync(
                    new PreviewReadRequest(pageFile, "big.log", pageOffset, 0, pageBudget, pageToken, false, 0),
                    CancellationToken.None)
                .ConfigureAwait(false);

            pageToken = page.Token;
            assembled += page.Next - page.Offset;
            pageOffset = page.Next;
            pageCount++;

            framePeak = Math.Max(framePeak, NdjsonCodec.Serialize(
                Envelope.Reply(1, NdjsonCodec.ToElement(page, IpcJsonContext.Relaxed.PreviewPageDto))).Length);

            if (pageCount > 100)
            {
                break; // 切点没前进就会在这里停住，而不是把自检挂死
            }
        }

        Check("分页：逐页读完的总字节 = 文件大小", () => assembled == pageSize && pageCount > 1);
        Check("分页：每页序列化后装得进一帧", () => framePeak < IpcProtocol.MaxFrameBytes);

        var head = await PreviewReader
            .ReadPageAsync(
                new PreviewReadRequest(pageFile, "big.log", 0, 0, pageBudget, string.Empty, false, 0),
                CancellationToken.None)
            .ConfigureAwait(false);
        await File.AppendAllTextAsync(pageFile, "changed\n", Encoding.UTF8);
        var staleCode = string.Empty;
        try
        {
            _ = await PreviewReader
                .ReadPageAsync(
                    new PreviewReadRequest(pageFile, "big.log", head.Next, 0, pageBudget, head.Token, false, 0),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (IpcFaultException ex)
        {
            staleCode = ex.Code;
        }

        Check("分页：跨页内容变了判 FS-4090（不缝两份内容）", () => staleCode == "FS-4090");

        // ───────── 定位：按行算偏移 + 起点对齐行首（只能在真文件上验）─────────
        // 期望值全部从"文件内容本身"算出来，不引实现里的常量：写成 firstLineBytes * 3 才是双实现对照，
        // 抄 PreviewLocator 里的算式等于让它自己给自己判卷。
        const string sampleLine = "2026-11-27T10:00:00 INFO 同步 abcdefghijklmnopqrstuvwxyz\n";
        var firstLineBytes = Encoding.UTF8.GetByteCount(sampleLine);

        var line2 = await PreviewLocator
            .SeekAsync(pageFile, "big.log", 2, CancellationToken.None)
            .ConfigureAwait(false);
        Check("定位：第 2 行偏移 = 第一行字节数", () => line2.Exact && line2.Offset == firstLineBytes);

        var beyond = await PreviewLocator
            .SeekAsync(pageFile, "big.log", 999_999, CancellationToken.None)
            .ConfigureAwait(false);
        Check("定位：行号超总行数 → 不精确，停在最后一行",
            () => !beyond.Exact && beyond.Offset == new FileInfo(pageFile).Length - "changed\n".Length);

        // 刻意落在第 4 行中间（+5 字节）：对齐必须推到第 5 行行首，而不是从半个行号开始读。
        var midOffset = (firstLineBytes * 3) + 5;
        var aligned = await PreviewReader
            .ReadPageAsync(
                new PreviewReadRequest(pageFile, "big.log", midOffset, 0, pageBudget, string.Empty, true, midOffset),
                CancellationToken.None)
            .ConfigureAwait(false);
        Check("定位：起点在行中间 → 对齐到下一行行首",
            () => aligned.AtLineStart && aligned.Offset == firstLineBytes * 4);

        // 跳到末尾：预算从窗口起点算，所以能读到文件最后一段 —— 旧实现会把 offset 夹到前缀预算上，得到空页。
        var tailSize = new FileInfo(pageFile).Length;
        var tail = await PreviewReader
            .ReadPageAsync(
                new PreviewReadRequest(pageFile, "big.log", tailSize - 16, 0, pageBudget, string.Empty, true, tailSize - 16),
                CancellationToken.None)
            .ConfigureAwait(false);
        Check("定位：跳到末尾 → 读到最后一行的完整文本",
            () => tail.AtLineStart && tail.Text == "changed\n" && tail.Offset == tailSize - "changed\n".Length);

        Directory.Delete(pageDir, recursive: true);

        // ───────── 线路编码与写侧帧守卫（preview.maxBytes 的两道前置约束）─────────
        // 预览文本要作为 NDJSON 帧发给界面。默认 JSON 编码器把每个中文字符写成 \uXXXX
        // （UTF-8 3 字节 → 6 字节），两个 256 KiB 中文文件的"比较"响应就会撞上 1 MiB
        // 帧上限 —— 内容没超限，是编码翻倍把它顶爆的。线路统一走 Relaxed 编码。
        const int cjkChars = 4_000;
        var cjk = new string('中', cjkChars);
        var cjkLine = NdjsonCodec.Serialize(Envelope.Push(
            IpcProtocol.Events.Status, 1,
            NdjsonCodec.ToElement(new CommandResultDto(true, cjk), IpcJsonContext.Relaxed.CommandResultDto)));

        Check("编码：中文按 UTF-8 原样上线（不做 \\uXXXX 翻倍）", () =>
            cjkLine.Length <= Encoding.UTF8.GetByteCount(cjk) * 3 / 2);

        // 读侧早就有 1 MiB 上限，但写侧一直没有：超限帧会真的写出去，
        // 对端读到一半抛 FrameTooLarge，把整条连接当成坏连接断开 ——
        // 一次过大的预览/比较让所有页面一起失联。写侧必须在出门前拒收。
        var huge = new string('a', IpcProtocol.MaxFrameBytes + 1024);
        var hugeEnvelope = Envelope.Push(
            IpcProtocol.Events.Status, 2,
            NdjsonCodec.ToElement(new CommandResultDto(true, huge), IpcJsonContext.Relaxed.CommandResultDto));
        var writeRejected = false;
        using (var sink = new MemoryStream())
        using (var gate = new SemaphoreSlim(1, 1))
        {
            try
            {
                await NdjsonCodec.WriteAsync(sink, hugeEnvelope, gate, CancellationToken.None);
            }
            catch (IpcFrameTooLargeException)
            {
                writeRejected = true;
            }
        }

        Check("帧：写侧同样拒收超限（不让坏帧流到对端）", () => writeRejected);

        // ───────── 索引切批：按字节，不按条数（P1-2）─────────
        // 5000 个"各 64 块"的条目 ≈ 每个 1.2 KB（块表占大头）。按条数切（2 万条/批）
        // 会拼出 20 多 MB 的单帧 —— 写泵拒收、连接被关。这里钉住"每批都落在字节预算内"。
        const int batchBudget = 4 << 20;
        var sampleEntry = SyntheticEntry(blocks: 64);
        var sampleSize = sampleEntry.CalculateSize();

        var sizes = new int[5_000];
        Array.Fill(sizes, sampleSize);
        var spans = PeerCommand.PlanBatches(sizes, batchBudget, 20_000);

        var largest = 0;
        foreach (var (from, count) in spans)
        {
            var sum = 0;
            for (var i = from; i < from + count; i++)
            {
                sum += sizes[i];
            }

            largest = Math.Max(largest, sum);
        }

        Check("切批：每批字节数不超预算", () => largest <= batchBudget);
        Check("切批：一条都不丢", () => spans.Sum(s => s.Count) == sizes.Length);
        Check("切批：确实分成了多批（单批装不下）", () => spans.Count > 1);
        Check("对照：按 2 万条切会超帧（修之前的行为）",
            () => (long)sampleSize * 20_000 > FrameWriter.MaxFrameBytes);

        var emptySpans = PeerCommand.PlanBatches([], batchBudget, 20_000);
        Check("切批：空索引也发一批（否则接收方等不齐 batch_count）",
            () => emptySpans.Count == 1 && emptySpans[0].From == 0 && emptySpans[0].Count == 0);

        var tiny = new int[100];
        Array.Fill(tiny, 1);
        Check("切批：条数上限仍然生效（100 条 / 每批 30 → 4 批）",
            () => PeerCommand.PlanBatches(tiny, batchBudget, 30).Count == 4);

        var shrunk = SyntheticEntry(blocks: 64);
        PeerCommand.ShrinkEntry(shrunk);
        Check("单条超预算 → 摘块表 + 标 Invalid（不拖垮整批）",
            () => shrunk.Blocks.Count == 0 && shrunk.Invalid && shrunk.BlockSize == 0);

        // ───────── 删除核对的门槛（serve 每轮刷新的成本）─────────
        // 核对要再建一份整树快照并逐条 File/Directory.Exists，而"保存一个文件"也会触发一轮刷新。
        // 下面这条负向对照就是修复本身：修之前这里恒为真（每轮必核对）。
        Check("删除核对：没有删除/溢出信号且刚核对过 → 跳过（保存文件不再全库 stat）",
            () => !ServeIndexRefresher.SweepDue(wanted: false, sinceLastSweepMs: 0));
        Check("删除核对：启动第一轮 / 监视器溢出之后 → 必须核对",
            () => ServeIndexRefresher.SweepDue(wanted: true, sinceLastSweepMs: 0));
        Check("删除核对：久未核对 → 兜底核对（文件系统安静地不报删除事件时）",
            () => ServeIndexRefresher.SweepDue(wanted: false, sinceLastSweepMs: 6 * 60 * 1000));

        // ───────── HOST-M02：真实数据源（配置 + 索引，不碰演示数据）─────────
        // 用真实临时目录、真实文件：这条链路的价值在于"配置 → 磁盘 → 索引 → IPC DTO"，
        // 用内存对象替代任何一段都会让自检退化成"方法能调用"。
        var liveDir = Path.Join(Path.GetTempPath(), "fsync-live-" + Guid.NewGuid().ToString("N"));
        var liveTree = Path.Join(liveDir, "tree");
        var liveCfg = Path.Join(liveDir, "fsync.json");
        var liveDb = Path.Join(liveDir, "index.db");
        Directory.CreateDirectory(liveTree);
        await File.WriteAllTextAsync(Path.Join(liveTree, "a.txt"), "hello");

        try
        {
            var seed = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);
            seed = seed with
            {
                Folders = [new FolderSection { Id = "live", Label = "实时", Path = liveTree }],
            };
            await ConfigLoader.SaveAsync(seed, liveCfg, CancellationToken.None);

            await using var live = await DaemonData.OpenAsync(liveCfg, liveDb, CancellationToken.None);

            await CheckAsync("实数据：扫描前 0 个文件", async () =>
                (await live.FoldersAsync(CancellationToken.None))[0].Files == 0);

            await CheckAsync("实数据：扫描后 1 个文件", async () =>
            {
                await live.ScanFolderNowAsync("live", CancellationToken.None);
                var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                return folder.Files == 1 && folder.TotalBytes > 0;
            });

            await CheckAsync("实数据：状态有版本号且文件夹数为 1", async () =>
            {
                var status = await live.StatusAsync(CancellationToken.None);
                return !string.IsNullOrEmpty(status.DaemonVersion) && status.Folders == 1;
            });

            await CheckAsync("命令：暂停后配置也已落盘", async () =>
            {
                await live.PauseAsync("live", CancellationToken.None);
                var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                var reloaded = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);
                return folder.State == "paused" && reloaded.Folders[0].Paused;
            });

            await CheckAsync("命令：恢复后回到空闲", async () =>
            {
                await live.ResumeAsync("live", CancellationToken.None);
                var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                return folder.State != "paused";
            });

            // ───────── 权威轴（主从）：设了就要生效，错了就要拒 ─────────
            // 这几条的判据全部是"配置真的变了"而不是"方法返回 Ok"：
            // authority 是安全语义，静默失效比报错更危险。
            await CheckAsync("权威：设为本机主端后落盘且 DTO 反映", async () =>
            {
                var result = await live.SetAuthorityAsync(
                    new AuthoritySetDto("live", "primary", "self"), CancellationToken.None);
                var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                var reloaded = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);

                return result.Ok
                    && folder.Authority == "primary"
                    && folder.PrimaryIsSelf
                    && folder.PrimaryLabel == "本机"
                    && reloaded.Folders[0].Authority == "primary"
                    && reloaded.Folders[0].Primary.Length == 16;
            });

            await CheckAsync("权威：非法模式被拒绝且配置未变", async () =>
            {
                var before = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);
                var result = await live.SetAuthorityAsync(
                    new AuthoritySetDto("live", "bogus", null), CancellationToken.None);
                var after = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);

                return !result.Ok && after.Folders[0].Authority == before.Folders[0].Authority;
            });

            await CheckAsync("权威：指向未配对设备被拒绝", async () =>
            {
                var result = await live.SetAuthorityAsync(
                    new AuthoritySetDto("live", "primary", "ffffffffffffffff"), CancellationToken.None);
                return !result.Ok;
            });

            await CheckAsync("权威：primary 缺主端被拒绝", async () =>
            {
                var result = await live.SetAuthorityAsync(
                    new AuthoritySetDto("live", "primary", null), CancellationToken.None);
                return !result.Ok;
            });

            await CheckAsync("权威：切回 peer 后主端清空", async () =>
            {
                var result = await live.SetAuthorityAsync(
                    new AuthoritySetDto("live", "peer", null), CancellationToken.None);
                var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                var reloaded = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);

                return result.Ok
                    && folder.Authority == "peer"
                    && reloaded.Folders[0].Primary.Length == 0;
            });

            // 配置层的判错：手写的 fsync.json 里 authority=primary 但没有主端，
            // 必须在 Load 时判死 —— 静默退回 peer 会让用户以为保护已生效。
            await CheckAsync("配置：authority=primary 缺主端被判错", async () =>
            {
                var badPath = Path.Join(liveDir, "bad-authority.json");
                var escapedTree = liveTree.Replace("\\", "\\\\", StringComparison.Ordinal);
                await File.WriteAllTextAsync(badPath, $$"""
                    {
                      "schemaVersion": 1,
                      "device": { "id": "", "name": "测试机" },
                      "folders": [
                        { "id": "bad", "label": "坏配置", "path": "{{escapedTree}}", "authority": "primary" }
                      ]
                    }
                    """);

                return await LoadThrowsAsync(badPath);
            });

            await CheckAsync("配置：authority 非法值被判错", async () =>
            {
                var badPath = Path.Join(liveDir, "bad-authority2.json");
                var escapedTree = liveTree.Replace("\\", "\\\\", StringComparison.Ordinal);
                await File.WriteAllTextAsync(badPath, $$"""
                    {
                      "schemaVersion": 1,
                      "device": { "id": "", "name": "测试机" },
                      "folders": [
                        { "id": "bad", "label": "坏配置", "path": "{{escapedTree}}", "authority": "master" }
                      ]
                    }
                    """);

                return await LoadThrowsAsync(badPath);
            });

            // ───────── 共享权限：配置判错 + setShare 的服务端约束 ─────────
            // 这三条与 authority 同源：手写错了必须在 Load 时判死，
            // 因为"以为共享了/以为没共享"都只在对面连上来那一刻才暴露。
            await CheckAsync("配置：share.access 非法值被判错", async () =>
            {
                var badPath = Path.Join(liveDir, "bad-share.json");
                var escapedTree = liveTree.Replace("\\", "\\\\", StringComparison.Ordinal);
                await File.WriteAllTextAsync(badPath, $$"""
                    {
                      "schemaVersion": 1,
                      "device": { "id": "", "name": "测试机" },
                      "folders": [
                        { "id": "bad", "label": "坏配置", "path": "{{escapedTree}}",
                          "share": { "access": "full" } }
                      ]
                    }
                    """);

                return await LoadThrowsAsync(badPath);
            });

            await CheckAsync("配置：share.access=none 却带白名单被判错", async () =>
            {
                var badPath = Path.Join(liveDir, "bad-share2.json");
                var escapedTree = liveTree.Replace("\\", "\\\\", StringComparison.Ordinal);
                await File.WriteAllTextAsync(badPath, $$"""
                    {
                      "schemaVersion": 1,
                      "device": { "id": "", "name": "测试机" },
                      "folders": [
                        { "id": "bad", "label": "坏配置", "path": "{{escapedTree}}",
                          "share": { "access": "none", "with": ["1111222233334444"] } }
                      ]
                    }
                    """);

                return await LoadThrowsAsync(badPath);
            });

            await CheckAsync("配置：共享白名单里的未配对设备被判错", async () =>
            {
                var badPath = Path.Join(liveDir, "bad-share3.json");
                var escapedTree = liveTree.Replace("\\", "\\\\", StringComparison.Ordinal);
                await File.WriteAllTextAsync(badPath, $$"""
                    {
                      "schemaVersion": 1,
                      "device": { "id": "", "name": "测试机" },
                      "folders": [
                        { "id": "bad", "label": "坏配置", "path": "{{escapedTree}}",
                          "share": { "access": "read", "with": ["1111222233334444"] } }
                      ]
                    }
                    """);

                return await LoadThrowsAsync(badPath);
            });

            // allowUnpaired 是"显式放宽设备限制"。它与白名单、access=none 同时出现时永远不生效，
            // 留着只会让操作员以为"我已经打开了" —— 必须在加载时判死。
            // 断言带消息片段：否则"白名单里设备未配对"也能让这条绿，等于没测到点子上。
            await CheckAsync("配置：allowUnpaired 与 access=none 冲突被判错", async () =>
            {
                var badPath = Path.Join(liveDir, "bad-share4.json");
                var escapedTree = liveTree.Replace("\\", "\\\\", StringComparison.Ordinal);
                await File.WriteAllTextAsync(badPath, $$"""
                    {
                      "schemaVersion": 1,
                      "device": { "id": "", "name": "测试机" },
                      "folders": [
                        { "id": "bad", "label": "坏配置", "path": "{{escapedTree}}",
                          "share": { "access": "none", "allowUnpaired": true } }
                      ]
                    }
                    """);

                return await LoadThrowsWithAsync(badPath, "allowUnpaired");
            });

            await CheckAsync("配置：allowUnpaired 与共享白名单冲突被判错", async () =>
            {
                var badPath = Path.Join(liveDir, "bad-share5.json");
                var escapedTree = liveTree.Replace("\\", "\\\\", StringComparison.Ordinal);
                await File.WriteAllTextAsync(badPath, $$"""
                    {
                      "schemaVersion": 1,
                      "device": { "id": "", "name": "测试机" },
                      "peers": [ { "deviceId": "1111222233334444", "name": "对端" } ],
                      "folders": [
                        { "id": "bad", "label": "坏配置", "path": "{{escapedTree}}",
                          "share": { "access": "read", "with": ["1111222233334444"], "allowUnpaired": true } }
                      ]
                    }
                    """);

                // 白名单设备已配对，所以只可能因为 allowUnpaired 冲突而抛。
                return await LoadThrowsWithAsync(badPath, "allowUnpaired");
            });

            await CheckAsync("共享：setShare 只接受 none / read", async () =>
            {
                var rejected = await live.SetShareAsync(new ShareSetDto("live", "write", null), CancellationToken.None);
                return !rejected.Ok;
            });

            await CheckAsync("共享：改成 read 会真的写回配置", async () =>
            {
                var result = await live.SetShareAsync(new ShareSetDto("live", "read", null), CancellationToken.None);
                var reloaded = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);
                var folder = reloaded.Folders.Single(f => f.Id == "live");
                return result.Ok && folder.Share.Access == "read" && folder.Share.With.Length == 0;
            });

            // "设为只读"与"真的有人能读"是两件事：这台机器没有已配对设备时谁都读不到，
            // 启动 --serve 还会被拒。这句提示省掉一次"我明明共享了怎么对面连不上"的排查。
            await CheckAsync("共享：没有已配对设备时，setShare 会提示「暂时没人能读」", async () =>
            {
                var result = await live.SetShareAsync(new ShareSetDto("live", "read", null), CancellationToken.None);
                return result.Ok && result.Message?.Contains("没有已配对设备", StringComparison.Ordinal) == true;
            });

            // 改共享设置不该把"临时发布"开关悄悄关掉：那会表现成"对端突然连不上"，
            // 而没人会想到是上一次点「应用」丢的。
            await CheckAsync("共享：setShare 不会丢掉 allowUnpaired", async () =>
            {
                var tmpDir = Path.Join(liveDir, "unpaired");
                var tree = Path.Join(tmpDir, "tree");
                Directory.CreateDirectory(tree);
                var cfgPath = Path.Join(tmpDir, "fsync.json");
                var dbPath = Path.Join(tmpDir, "index.db");

                var seed = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(seed with
                {
                    Folders =
                    [
                        new FolderSection
                        {
                            Id = "u",
                            Label = "临时发布",
                            Path = tree,
                            Share = new ShareSection { Access = "read", AllowUnpaired = true },
                        },
                    ],
                }, cfgPath, CancellationToken.None);

                await using var daemon = await DaemonData.OpenAsync(cfgPath, dbPath, CancellationToken.None);
                var result = await daemon.SetShareAsync(new ShareSetDto("u", "read", null), CancellationToken.None);
                var reloaded = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                return result.Ok && reloaded.Folders.Single(f => f.Id == "u").Share.AllowUnpaired;
            });

            await CheckAsync("共享：关掉共享后列表立刻反映（不共享）", async () =>
            {
                var result = await live.SetShareAsync(new ShareSetDto("live", "none", null), CancellationToken.None);
                var folders = await live.FoldersAsync(CancellationToken.None);
                return result.Ok
                    && folders.Single(f => f.Id == "live").Share == "none";
            });

            // ───────── 配置热重载：撤销权限不能等重启 ─────────
            // 判据全部落在"改完配置后**同一个 ServeAccess 实例**的看法变了"：
            // 若哪天有人把准入/共享又算回启动时的局部变量，这几条会立刻红。
            if (!Authority.TryParseDevice("1111222233334444", out var peerA)
                || !Authority.TryParseDevice("aaaabbbbccccdddd", out var peerB))
            {
                // 夹具 id 都解析不出来，说明 DeviceId 的解析规则变了 —— 整个自检没有意义。
                return false;
            }

            async Task<(ServeAccess Access, string CfgPath)> BuildReloadAccessAsync(
                string dir,
                params PeerSection[] peers)
            {
                var tree = Path.Join(dir, "tree");
                Directory.CreateDirectory(tree);
                var cfgPath = Path.Join(dir, "fsync.json");

                var seed = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                var config = seed with
                {
                    Peers = peers,
                    Folders =
                    [
                        new FolderSection
                        {
                            Id = "r",
                            Label = "热重载",
                            Path = tree,
                            Share = new ShareSection { Access = "read" },
                        },
                    ],
                };

                await ConfigLoader.SaveAsync(config, cfgPath, CancellationToken.None);
                return (ServeAccess.Create(config, cfgPath, "r", allowUnpaired: false), cfgPath);
            }

            await CheckAsync("热重载：从 peers 删掉设备后，下一次准入即被拒（不用重启）", async () =>
            {
                var dir = Path.Join(liveDir, "reload-peers");
                var (access, cfgPath) = await BuildReloadAccessAsync(
                    dir,
                    new PeerSection { DeviceId = "1111222233334444", Name = "笔记本" });

                // 前提：配对状态下属实能进 —— 否则下面的"变红"可能只是从来没绿过。
                if (!access.Accepts(peerA))
                {
                    return false;
                }

                var stripped = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(stripped with { Peers = [] }, cfgPath, CancellationToken.None);

                return !access.Accepts(peerA)
                    && access.Blocked.Contains("没有任何设备", StringComparison.Ordinal);
            });

            await CheckAsync("热重载：收窄 share.with 后同一设备立刻变 403，改回又放行", async () =>
            {
                var dir = Path.Join(liveDir, "reload-with");
                var (access, cfgPath) = await BuildReloadAccessAsync(
                    dir,
                    new PeerSection { DeviceId = "1111222233334444", Name = "笔记本" },
                    new PeerSection { DeviceId = "aaaabbbbccccdddd", Name = "台式机" });

                if (!access.Share.Decide(peerA).Allowed || !access.Share.Decide(peerB).Allowed)
                {
                    return false;
                }

                var onlyB = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    onlyB with
                    {
                        Folders =
                        [
                            onlyB.Folders[0] with
                            {
                                Share = new ShareSection { Access = "read", With = ["aaaabbbbccccdddd"] },
                            },
                        ],
                    },
                    cfgPath,
                    CancellationToken.None);

                // 刷新发生在**握手判定**（Accepts）里，而不是读 Share 时 —— 真实链路上
                // 每个连接必然先过握手，所以这里各调一次就是在模拟"下一个连接到来"。
                access.Accepts(peerA);
                var narrowed = access.Share.Decide(peerA);
                // 收窄不等于"关掉"：还留在白名单里的设备必须仍然能读，
                // 否则这条断言会被"整个共享被关掉"这种错误实现蒙过去。
                var stillAllowed = access.Share.Decide(peerB).Allowed;

                var widened = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    widened with
                    {
                        Folders = [widened.Folders[0] with { Share = new ShareSection { Access = "read" } }],
                    },
                    cfgPath,
                    CancellationToken.None);

                access.Accepts(peerA);
                return !narrowed.Allowed
                    && narrowed.Reason == ShareDenyReason.NotInWhitelist
                    && stillAllowed
                    && access.Share.Decide(peerA).Allowed;
            });

            // fail-closed：改坏的配置**不等于**"维持原权限"。否则"改坏了"和"改成了"
            // 从外部看一模一样，而用户以为自己的撤销已经生效。
            await CheckAsync("热重载：配置写坏时暂停服务，修好后自动恢复", async () =>
            {
                var dir = Path.Join(liveDir, "reload-broken");
                var (access, cfgPath) = await BuildReloadAccessAsync(
                    dir,
                    new PeerSection { DeviceId = "1111222233334444", Name = "笔记本" });

                if (!access.Accepts(peerA))
                {
                    return false;
                }

                // 原文留着：写坏之后要能"原样写回"来验证自动恢复。
                var original = await File.ReadAllTextAsync(cfgPath, CancellationToken.None);

                await File.WriteAllTextAsync(cfgPath, "{ \"peers\": [ 坏掉的", CancellationToken.None);
                var paused = !access.Accepts(peerA)
                    && access.Blocked.Contains("无法解析", StringComparison.Ordinal);

                await File.WriteAllTextAsync(cfgPath, original, CancellationToken.None);
                return paused && access.Accepts(peerA) && access.Blocked.Length == 0;
            });

            // 路径被改：索引快照是按旧路径建的，换路径继续发等于把 A 的索引套在 B 上。
            await CheckAsync("热重载：同步根路径被改 → 暂停并说明需重启", async () =>
            {
                var dir = Path.Join(liveDir, "reload-path");
                var (access, cfgPath) = await BuildReloadAccessAsync(
                    dir,
                    new PeerSection { DeviceId = "1111222233334444", Name = "笔记本" });

                var moved = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    moved with
                    {
                        Folders =
                        [
                            moved.Folders[0] with { Path = Path.Join(dir, "tree-moved") },
                        ],
                    },
                    cfgPath,
                    CancellationToken.None);

                return !access.Accepts(peerA)
                    && access.Blocked.Contains("需重启", StringComparison.Ordinal);
            });

            await CheckAsync("热重载：同步根被从配置里移除 → 暂停（而不是继续按旧配置服务）", async () =>
            {
                var dir = Path.Join(liveDir, "reload-removed");
                var (access, cfgPath) = await BuildReloadAccessAsync(
                    dir,
                    new PeerSection { DeviceId = "1111222233334444", Name = "笔记本" });

                var removed = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(removed with { Folders = [] }, cfgPath, CancellationToken.None);

                return !access.Accepts(peerA)
                    && access.Blocked.Contains("已从配置里移除", StringComparison.Ordinal);
            });

            // ───────── 远端预览会话：复用连接不能把吊销窗口拉长到会话寿命 ─────────
            // 这条模拟"会话已经建立、不再有新的 TLS 握手"：撤销之后只走请求路径的
            // RefreshIfStale + Decide。若哪天有人把 Share 又冻回连接级不变量，这里会红。
            await CheckAsync("会话：已建立连接后撤销设备，下一次块请求复判即被拒（不用重连）", async () =>
            {
                var dir = Path.Join(liveDir, "session-revoke");
                var (access, cfgPath) = await BuildReloadAccessAsync(
                    dir,
                    new PeerSection { DeviceId = "1111222233334444", Name = "笔记本" },
                    new PeerSection { DeviceId = "aaaabbbbccccdddd", Name = "台式机" });

                if (!access.Share.Decide(peerA).Allowed || !access.Share.Decide(peerB).Allowed)
                {
                    return false;
                }

                // 只把 A 从共享白名单里去掉，B 保留 —— 这样"拒绝 A"不能靠整个共享被关掉蒙混。
                var cfg = await ConfigLoader.LoadAsync(cfgPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    cfg with
                    {
                        Folders =
                        [
                            cfg.Folders[0] with
                            {
                                Share = new ShareSection
                                {
                                    Access = "read",
                                    With = ["aaaabbbbccccdddd"],
                                },
                            },
                        ],
                    },
                    cfgPath,
                    CancellationToken.None);

                // 不调用 Accepts（= 不模拟下一次握手），只等过 1 s TTL 再走请求路径刷新。
                await Task.Delay(1100);
                access.RefreshIfStale();

                return !access.Share.Decide(peerA).Allowed && access.Share.Decide(peerB).Allowed;
            });

            await CheckAsync("会话（真实链路）：撤销后下一次块请求收到 Close", async () =>
            {
                // 上面那条只模拟请求路径；这里用真实 TLS 环回把"拨号 → 索引 → 取块 → 撤销 → Close"
                // 整条链路走一遍。两进程脚本做不了这件事：仓库里没有"保持远端会话"的 CLI，
                // 只有 UI 会复用连接，所以自检在进程内起一个真实的 --serve 对端。
                var dir = Path.Join(liveDir, "session-loop");
                var treeA = Path.Join(dir, "tree");
                Directory.CreateDirectory(treeA);
                await File.WriteAllTextAsync(Path.Join(treeA, "a.txt"), "hello session");

                var cfgA = Path.Join(dir, "a", "fsync.json");
                var cfgB = Path.Join(dir, "b", "fsync.json");
                Directory.CreateDirectory(Path.GetDirectoryName(cfgB)!);

                // B 的身份必须先存在：A 的 peers 里要写它的 id。
                string bId;
                using (var idB = FileSync.Transport.DeviceIdentity.LoadOrCreate(PeerCommand.IdentityPath(cfgB)))
                {
                    bId = idB.DisplayId;
                }

                // 先落一份只有文件夹的配置给扫描用；扫描（RegisterFolder）可能回写配置，
                // 等它跑完再补 peers，避免把白名单冲掉。
                var seedA = await ConfigLoader.LoadAsync(cfgA, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    seedA with
                    {
                        Device = new DeviceSection { Name = "gate-a" },
                        Folders =
                        [
                            new FolderSection
                            {
                                Id = "t",
                                Label = "t",
                                Path = treeA,
                                Share = new ShareSection { Access = "read" },
                            },
                        ],
                    },
                    cfgA,
                    CancellationToken.None);

                var dbA = Path.Join(dir, "a", "index.db");
                if (await IndexerCommand.ScanAsync(
                        new ScanRequest(treeA, dbA, "t", Json: false, cfgA),
                        CancellationToken.None) != 0)
                {
                    return false;
                }

                string aId;
                using (var idA = FileSync.Transport.DeviceIdentity.LoadOrCreate(PeerCommand.IdentityPath(cfgA)))
                {
                    aId = idA.DisplayId;
                }

                var scannedA = await ConfigLoader.LoadAsync(cfgA, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    scannedA with { Peers = [new PeerSection { DeviceId = bId, Name = "b" }] },
                    cfgA,
                    CancellationToken.None);

                // 端口先用 0 试绑拿一个空闲值，再关掉交给 --serve（竞态窗口极小，只影响测试）。
                int port;
                using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
                {
                    probe.Start();
                    port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
                }

                var configB = await ConfigLoader.LoadAsync(cfgB, CancellationToken.None);
                configB = configB with
                {
                    Device = new DeviceSection { Name = "gate-b" },
                    Peers =
                    [
                        new PeerSection
                        {
                            DeviceId = aId,
                            Name = "a",
                            Address = $"127.0.0.1:{port}",
                        },
                    ],
                };
                await ConfigLoader.SaveAsync(configB, cfgB, CancellationToken.None);

                using var serveCts = new CancellationTokenSource();
                var serve = Task.Run(() => PeerCommand.ServeAsync(
                    new PeerServeRequest(dbA, cfgA, "t", null, port, "127.0.0.1", null, Once: false),
                    serveCts.Token));

                RemoteBrowser.Session? session = null;
                try
                {
                    // --serve 要先建完索引快照才监听；用真实拨号探测就绪，最多 15 s。
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (session is null && DateTime.UtcNow < deadline)
                    {
                        var (opened, _) = await RemoteBrowser.OpenAsync(
                            configB.Peers[0], configB, cfgB, CancellationToken.None);
                        session = opened;
                        if (session is null)
                        {
                            await Task.Delay(100);
                        }
                    }

                    if (session is null)
                    {
                        return false;
                    }

                    var before = await session.PreviewAsync("a.txt", CancellationToken.None);
                    if (before.Message is not null || before.Text != "hello session")
                    {
                        return false;
                    }

                    // 撤销：把 B 从 A 的 peers 里删掉。已有连接不会被准入层掐断，
                    // 只能在下一个块请求的请求路径复判里生效 —— 这正是要测的地方。
                    var revoked = await ConfigLoader.LoadAsync(cfgA, CancellationToken.None);
                    await ConfigLoader.SaveAsync(revoked with { Peers = [] }, cfgA, CancellationToken.None);

                    await Task.Delay(1100);

                    var after = await session.PreviewAsync("a.txt", CancellationToken.None);
                    return after.Message is not null
                        && (after.Message.Contains("拒绝", StringComparison.Ordinal)
                            || after.Message.Contains("关闭", StringComparison.Ordinal));
                }
                finally
                {
                    if (session is not null)
                    {
                        await session.DisposeAsync();
                    }

                    serveCts.Cancel();
                    try
                    {
                        await serve;
                    }
                    catch (OperationCanceledException)
                    {
                        // --serve 以取消退出是正常路径。
                    }
                }
            });

            Check("会话：老对端没有 session-revalidate 能力位时不复用", () =>
            {
                var local = CapabilitySet.Parse(["cdc-v1", "session-revalidate"]);
                var oldPeer = CapabilitySet.Parse(["cdc-v1"]);
                var newPeer = CapabilitySet.Parse(["cdc-v1", "session-revalidate"]);

                return !local.Intersect(oldPeer).Contains(Capability.SessionRevalidate)
                       && local.Intersect(newPeer).Contains(Capability.SessionRevalidate);
            });

            Check("会话：空闲 30 s 回收、绝对寿命 5 min 到期", () =>
            {
                var now = Stopwatch.GetTimestamp();
                var second = Stopwatch.Frequency;
                var created = now - 4 * 60 * second;

                // 刚用过、且没到绝对寿命 → 继续复用。
                var active = !RemoteSessionPolicy.Expired(created, now - 29 * second, now);
                // 空闲超过 30 s → 回收。
                var idle = RemoteSessionPolicy.Expired(created, now - 31 * second, now);
                // 刚用过但已经存在 5 min → 绝对寿命到期。
                var aged = RemoteSessionPolicy.Expired(now - 5 * 60 * second, now, now);

                return active && idle && aged;
            });

            // ───────── folders.add：UI"添加文件夹/拖拽"的服务端链路 ─────────
            // 判据是"配置真的落盘 + 列表真的多了一条 + 校验真的拒绝坏输入"。
            var extraDir = Path.Join(liveDir, "extra");
            Directory.CreateDirectory(extraDir);
            await File.WriteAllTextAsync(Path.Join(extraDir, "b.txt"), "world");

            await CheckAsync("添加：成功且配置落盘", async () =>
            {
                var result = await live.AddFolderAsync(new FolderAddDto(extraDir), CancellationToken.None);
                var reloaded = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);
                return result.Ok && reloaded.Folders.Length == 2
                    && reloaded.Folders.Any(f => f.Path == extraDir && f.Id.StartsWith("folder-"));
            });

            await CheckAsync("添加：新文件夹立刻出现在列表", async () =>
                (await live.FoldersAsync(CancellationToken.None)).Length == 2);

            await CheckAsync("添加：新文件夹可正常扫描", async () =>
            {
                var reloaded = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);
                var id = reloaded.Folders.Single(f => f.Path == extraDir).Id;
                var added = await live.ScanFolderNowAsync(id, CancellationToken.None);
                return added == 1;
            });

            await CheckAsync("添加：重复路径被拒绝", async () =>
                !(await live.AddFolderAsync(new FolderAddDto(extraDir), CancellationToken.None)).Ok);

            await CheckAsync("添加：不存在的目录被拒绝", async () =>
                !(await live.AddFolderAsync(new FolderAddDto(Path.Join(liveDir, "nope")), CancellationToken.None)).Ok);

            await CheckAsync("添加：带引号的路径被剥离后仍可用", async () =>
            {
                // Explorer"复制文件地址"会带引号；重复路径此刻应被拒——能走到拒绝分支说明引号剥掉了。
                var result = await live.AddFolderAsync(new FolderAddDto($"\"{extraDir}\""), CancellationToken.None);
                return !result.Ok;
            });

            // ───────── folders.remove：移除只清索引，磁盘文件不动 ─────────
            var removedId = (await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None))
                .Folders.Single(f => f.Path == extraDir).Id;

            await CheckAsync("移除：配置落盘且索引行清空", async () =>
            {
                var result = await live.RemoveFolderAsync(new FolderRefDto(removedId), CancellationToken.None);
                var reloaded = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);
                using var store = IndexStore.Open(liveDb);
                var row2 = await new FolderStore(store).GetAsync(removedId, CancellationToken.None);
                return result.Ok && reloaded.Folders.Length == 1 && row2 is null;
            });

            await CheckAsync("移除：磁盘文件原样保留", () =>
                Task.FromResult(File.Exists(Path.Join(extraDir, "b.txt"))));

            await CheckAsync("移除：不存在的 id 被拒绝", async () =>
                !(await live.RemoveFolderAsync(new FolderRefDto(removedId), CancellationToken.None)).Ok);

            await CheckAsync("移除后：同一路径可以重新添加（id 复用不冲突）", async () =>
            {
                var result = await live.AddFolderAsync(new FolderAddDto(extraDir), CancellationToken.None);
                var reloaded = await ConfigLoader.LoadAsync(liveCfg, CancellationToken.None);
                return result.Ok && reloaded.Folders.Count(f => f.Id == removedId) == 1;
            });

            // ───────── 后台闭环：FSW → 去抖 → journal → 自动扫描 ─────────
            // 判据是"文件到底有没有进索引"，所以每条都要真写文件、真等后台跑完，
            // 再读回文件夹状态；只看事件日志等于相信自己的实现。
            static async Task<bool> WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
            {
                var watch = Stopwatch.StartNew();
                while (watch.Elapsed < timeout)
                {
                    if (await condition().ConfigureAwait(false))
                    {
                        return true;
                    }

                    await Task.Delay(100).ConfigureAwait(false);
                }

                return await condition().ConfigureAwait(false);
            }

            live.StartBackground(CancellationToken.None);

            await CheckAsync("后台：启动即自动核对一次", async () =>
                await WaitForAsync(async () =>
                {
                    var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                    return folder.Files == 1 && folder.Pending == 0;
                }, TimeSpan.FromSeconds(10)));

            await CheckAsync("后台：新文件数秒内自动进索引", async () =>
            {
                await File.WriteAllTextAsync(Path.Join(liveTree, "b.txt"), "watched");
                return await WaitForAsync(async () =>
                {
                    var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                    return folder.Files == 2 && folder.Pending == 0;
                }, TimeSpan.FromSeconds(10));
            });

            await CheckAsync("后台：暂停后新文件不进索引", async () =>
            {
                await live.PauseAsync("live", CancellationToken.None);
                var idle = await WaitForAsync(async () =>
                {
                    var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                    return folder.State == "paused" && folder.Pending == 0;
                }, TimeSpan.FromSeconds(5));
                if (!idle)
                {
                    return false;
                }

                await File.WriteAllTextAsync(Path.Join(liveTree, "c.txt"), "while-paused");
                await Task.Delay(1500);
                var paused = (await live.FoldersAsync(CancellationToken.None))[0];
                return paused.Files == 2;
            });

            await CheckAsync("后台：恢复后补上暂停期间的变更", async () =>
            {
                await live.ResumeAsync("live", CancellationToken.None);
                return await WaitForAsync(async () =>
                {
                    var folder = (await live.FoldersAsync(CancellationToken.None))[0];
                    return folder.Files == 3 && folder.Pending == 0;
                }, TimeSpan.FromSeconds(10));
            });

            // 未知文件夹必须**抛错**，不能返回 Ok=false 就当作"已处理"：
            // IPC 层把 Ok=false 映射成可展示的失败，把伪造成功映射成"什么都没发生"。
            await CheckAsync("未知文件夹：拒绝而不是伪造成功", async () =>
            {
                try
                {
                    await live.PauseAsync("不存在的文件夹", CancellationToken.None);
                    return false;
                }
                catch (IpcFaultException)
                {
                    return true;
                }
            });

            // ───────── files.list / files.preview / files.compare：文件页的服务端链路 ─────────
            // 判据是"索引里的相对路径能读回真实内容 + 越界路径被拒 + 没有快照时如实说明"。
            await CheckAsync("文件：列表带相对路径与大小", async () =>
            {
                var list = await live.FilesAsync("live", CancellationToken.None);
                var a = list.Items.FirstOrDefault(i => i.RelativePath == "a.txt");
                return !list.Truncated && a is not null && a.Size == 5;
            });

            await CheckAsync("文件：预览读到真实内容", async () =>
            {
                var preview = await live.PreviewFileAsync(new FileReadDto("live", "a.txt"), CancellationToken.None);
                return preview.Text == "hello" && !preview.Binary && preview.Message is null;
            });

            await CheckAsync("文件：越界相对路径被拒绝", async () =>
            {
                var preview = await live.PreviewFileAsync(new FileReadDto("live", "../fsync.json"), CancellationToken.None);
                return preview.Text is null && preview.Message is not null;
            });

            await CheckAsync("文件：无历史版本时比较给出说明而不是伪造差异", async () =>
            {
                var compare = await live.CompareFileAsync(new FileReadDto("live", "a.txt"), CancellationToken.None);
                return compare.Local == "hello" && compare.Version is null && compare.Message is not null;
            });

            // 分段对比与整份对比共用同一条"找版本"的路：没有快照就必须说"没有"，
            // 而不是返回一个 "0 处改动" 让用户以为文件没被改过。
            await CheckAsync("文件：分段对比无历史版本时如实说明（不伪造 0 处改动）", async () =>
            {
                var hunks = await live.CompareHunksAsync(
                    new CompareHunksRequestDto("live", "a.txt"), CancellationToken.None);
                return hunks is { TotalHunks: 0, TooLarge: false, Message: not null } && hunks.Hunks.Length == 0;
            });

            // 远端浏览：未知设备必须 Ok=false + 原因（不是抛错、也不是伪造空目录成功）。
            await CheckAsync("远端：未知设备返回 Ok=false 且带原因", async () =>
            {
                var tree = await live.RemoteTreeAsync(new RemoteDeviceRefDto("不存在的设备"), CancellationToken.None);
                var preview = await live.RemotePreviewAsync(new RemoteReadDto("不存在的设备", "a.txt"),
                    CancellationToken.None);
                return !tree.Ok && tree.Items.Length == 0 && tree.Message is not null
                       && preview.Text is null && preview.Message is not null;
            });

            await CheckAsync("远端：地址 host[:port] 解析与拒绝", () =>
            {
                var fallback = RemoteBrowser.ParseAddress("127.0.0.1");
                var explicitPort = RemoteBrowser.ParseAddress("127.0.0.1:23000");
                var blank = RemoteBrowser.ParseAddress("  ");
                var badPort = RemoteBrowser.ParseAddress("127.0.0.1:99999");
                return Task.FromResult(fallback is { Host: "127.0.0.1", Port: 22000 }
                                       && explicitPort is { Host: "127.0.0.1", Port: 23000 }
                                       && blank is null
                                       && badPort is null);
            });

            await CheckAsync("冲突：两侧证据从索引读回 IPC", async () =>
            {
                using (var raw = IndexStore.Open(liveDb))
                {
                    var store = new ConflictStore(raw);
                    _ = await store.RecordAsync(
                        "live",
                        "a.txt",
                        "a.sync-conflict-test.txt",
                        DateTimeOffset.Now.ToUnixTimeSeconds(),
                        new ConflictSideRow(
                            "dev-local", 5,
                            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
                            [0xAB]),
                        new ConflictSideRow(
                            "dev-remote", 7,
                            new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc).Ticks,
                            [0xCD]),
                        CancellationToken.None);
                }

                var conflicts = await live.ConflictsAsync(CancellationToken.None);
                return conflicts.Length == 1
                       && conflicts[0].Local.Size == 5
                       && conflicts[0].Remote.Size == 7
                       && conflicts[0].Local.Hash == "ab"
                       && conflicts[0].Remote.Hash == "cd"
                       && conflicts[0].Local.Device == "dev-local"
                       && conflicts[0].Remote.Device == "dev-remote"
                       && !string.IsNullOrEmpty(conflicts[0].IfUnchanged);
            });
        }
        finally
        {
            try
            {
                Directory.Delete(liveDir, recursive: true);
            }
            catch (IOException)
            {
                // 句柄释放延迟；临时目录残留不影响结论。
            }
        }

        // ───────── HOST-M03：配置 ─────────
        // 用真实临时目录、真实文件：配置这段的失败几乎都发生在 IO（原子替换、编码、路径解析），
        // 用内存里的字符串测等于什么都没测。
        var configDir = Path.Combine(Path.GetTempPath(), "fsync-selftest-" + Guid.NewGuid().ToString("N"));
        var configPath = Path.Combine(configDir, "fsync.json");
        Directory.CreateDirectory(configDir);

        try
        {
            AppConfig? first = null;
            await CheckAsync("配置：缺失时生成默认并落盘", async () =>
            {
                first = await ConfigLoader.LoadAsync(configPath, CancellationToken.None);
                return File.Exists(configPath) && first is not null;
            });

            Check("配置：设备身份是 56 字符 Base32 且可解析", () =>
            {
                var text = first?.Device.Id ?? string.Empty;
                return text.Length == 56 && FileSync.Core.DeviceId.TryParse(text, out _);
            });

            await CheckAsync("配置：二次加载不换设备身份", async () =>
            {
                var again = await ConfigLoader.LoadAsync(configPath, CancellationToken.None);
                return again.Device.Id == first?.Device.Id;
            });

            await CheckAsync("配置：保存 → 读取等值（含同步根与端口）", async () =>
            {
                var current = await ConfigLoader.LoadAsync(configPath, CancellationToken.None);
                var changed = current with
                {
                    Server = current.Server with { Port = 18385 },
                    Folders = [new FolderSection { Id = "w", Label = "工作", Path = configDir }],
                };
                await ConfigLoader.SaveAsync(changed, configPath, CancellationToken.None);

                var reloaded = await ConfigLoader.LoadAsync(configPath, CancellationToken.None);
                return reloaded.Server.Port == 18385
                       && reloaded.Folders.Length == 1
                       && reloaded.Folders[0].Id == "w";
            });

            Check("配置：原子保存不留 .tmp", () => !File.Exists(configPath + ".tmp"));

            await CheckAsync("配置：mode 写法不规范 → 规范回写", async () =>
            {
                var current = await ConfigLoader.LoadAsync(configPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    current with
                    {
                        Folders = [new FolderSection { Id = "m", Label = "m", Path = configDir, Mode = "SendOnly" }],
                    },
                    configPath,
                    CancellationToken.None);

                var reloaded = await ConfigLoader.LoadAsync(configPath, CancellationToken.None);
                return reloaded.Folders.Length == 1 && reloaded.Folders[0].Mode == "sendOnly";
            });

            await CheckAsync("配置：未知 mode → ConfigInvalid", async () =>
            {
                var current = await ConfigLoader.LoadAsync(configPath, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    current with
                    {
                        Folders = [new FolderSection { Id = "m", Label = "m", Path = configDir, Mode = "sendo" }],
                    },
                    configPath,
                    CancellationToken.None);

                try
                {
                    _ = await ConfigLoader.LoadAsync(configPath, CancellationToken.None);
                    return false;
                }
                catch (ConfigException ex)
                {
                    return ex.Code == FileSync.Core.ErrorCode.ConfigInvalid && ex.Message.Contains("mode");
                }
            });

            await CheckAsync("配置：语法错 → ConfigException 带行号", async () =>
            {
                var broken = Path.Combine(configDir, "broken.json");
                await File.WriteAllTextAsync(broken, "{ \"schemaVersion\": 1 \"folders\": [] }");
                try
                {
                    _ = await ConfigLoader.LoadAsync(broken, CancellationToken.None);
                    return false;
                }
                catch (ConfigException ex)
                {
                    return ex.Code == FileSync.Core.ErrorCode.ConfigInvalid && ex.Message.Contains("行");
                }
            });

            await CheckAsync("配置：相对路径的同步根被判错（不猜基准目录）", async () =>
            {
                var bad = Path.Combine(configDir, "relative.json");
                await File.WriteAllTextAsync(bad,
                    "{ \"folders\": [ { \"id\": \"x\", \"path\": \"work\" } ] }");
                try
                {
                    _ = await ConfigLoader.LoadAsync(bad, CancellationToken.None);
                    return false;
                }
                catch (ConfigException ex)
                {
                    return ex.Code == FileSync.Core.ErrorCode.ConfigInvalid;
                }
            });

            await CheckAsync("配置：结构版本高于程序 → 拒绝启动", async () =>
            {
                var newer = Path.Combine(configDir, "newer.json");
                await File.WriteAllTextAsync(newer, "{ \"schemaVersion\": 99 }");
                try
                {
                    _ = await ConfigLoader.LoadAsync(newer, CancellationToken.None);
                    return false;
                }
                catch (ConfigException ex)
                {
                    return ex.Code == FileSync.Core.ErrorCode.ConfigInvalid;
                }
            });

            // 端口顺延必须是"真的去试绑"，不是"加一返回"。
            Check("配置：端口被占 → 顺延到可用端口", () =>
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                probe.Start();
                try
                {
                    var busy = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
                    var cfg = new AppConfig { Server = new ServerSection { Port = busy } };
                    var resolved = ConfigLoader.ResolvePort(cfg);
                    return resolved != busy && resolved is > 0 and <= 65535;
                }
                finally
                {
                    probe.Stop();
                }
            });

            // 周期维护：三个原本没有生产调用点的清理动作（版本修剪 / 失败清扫 / 残留 .part）
            await CheckAsync("维护：按配置策略修剪版本库并回收残留 .part", async () =>
            {
                var maintRoot = Path.Combine(configDir, "maint");
                Directory.CreateDirectory(maintRoot);
                var source = Path.Combine(maintRoot, "a.txt");
                await File.WriteAllTextAsync(source, "v");
                var versioner = new Versioner(maintRoot);
                var nowUtc = DateTimeOffset.UtcNow;
                for (var i = 0; i < 4; i++)
                {
                    await versioner.SnapshotAsync(
                        new VersionRequest("f-maint", "a.txt", 1, VersionStrategy.Staggered, nowUtc.AddHours(-i)),
                        CancellationToken.None);
                }

                var tempDir = Path.Combine(maintRoot, AtomicWriter.TempDirectoryName);
                Directory.CreateDirectory(tempDir);
                var orphan = Path.Combine(tempDir, "12.deadbeef.part");
                var live = Path.Combine(tempDir, "11.aaaaaaaa.part");
                await File.WriteAllBytesAsync(orphan, [1]);
                await File.WriteAllBytesAsync(live, [1]);

                var maintDb = Path.Combine(configDir, "maint.db");
                using var store = IndexStore.Open(maintDb);
                store.Migrate();
                var maintConfig = new AppConfig
                {
                    Folders = [new FolderSection { Id = "f-maint", Label = "m", Path = maintRoot }],
                    Versioning = new VersioningSection { Policy = "simple", Keep = 2 },
                };
                var report = await DaemonMaintenance.RunAsync(
                    maintConfig,
                    new FailureStore(store),
                    new HashSet<long> { 11 },
                    TimeProvider.System,
                    CancellationToken.None);
                var left = await versioner.ListAsync("f-maint", "a.txt", CancellationToken.None);
                return report.VersionsPruned == 2
                       && report.OrphansRemoved == 1
                       && left.Count == 2
                       && !File.Exists(orphan)
                       && File.Exists(live);
            });
        }
        finally
        {
            try
            {
                Directory.Delete(configDir, recursive: true);
            }
            catch (IOException)
            {
                // 句柄释放延迟；临时目录残留不影响结论。
            }
        }

        // ───────── 诊断：结构化日志与诊断包 ─────────
        // 这两条是"日志非结构化"的收口：光有 ILogger 不够，得有具名字段；
        // 而诊断包的价值全在"能贴出去"，所以断言重点不是字段全，而是**没泄露**。
        await CheckAsync("结构化：文本行把字段写成 k=v", () =>
        {
            var sw = new StringWriter();
            var logger = new ConsoleLogger(LogLevel.Debug, json: false, text: sw);
            logger.Log(
                LogEvents.BlockLocked,
                LogLevel.Warn,
                "块 #7 现在读不到",
                [new LogField("blockIndex", 7), new LogField("reason", "locked")]);

            var line = sw.ToString();
            return Task.FromResult(
                line.Contains("transfer.block.locked/2102", StringComparison.Ordinal)
                && line.Contains("blockIndex=7", StringComparison.Ordinal)
                && line.Contains("reason=locked", StringComparison.Ordinal));
        });

        await CheckAsync("结构化：JSON 行可被解析且字段在 f 里", () =>
        {
            var sw = new StringWriter();
            var logger = new ConsoleLogger(LogLevel.Debug, json: true, text: sw);
            logger.Log(
                LogEvents.TransferBlockMismatch,
                LogLevel.Warn,
                "块 #7 校验不符",
                [new LogField("blockIndex", 7), new LogField("size", 4096L), new LogField("ok", true)]);

            using var doc = JsonDocument.Parse(sw.ToString());
            var root = doc.RootElement;
            var fields = root.GetProperty("f");
            return Task.FromResult(
                root.GetProperty("evt").GetString() == "transfer.block.hashmismatch"
                && root.GetProperty("id").GetInt32() == LogEvents.TransferBlockMismatch.Value
                && fields.GetProperty("blockIndex").GetInt32() == 7
                && fields.GetProperty("size").GetInt64() == 4096
                && fields.GetProperty("ok").GetBoolean());
        });

        await CheckAsync("日志文件：落盘的行与 stderr 是同一行", async () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-log-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var path = Path.Join(dir, "fsyncd.log");
                var sink = FileLogSink.TryOpen(path);
                var sw = new StringWriter();
                var logger = new ConsoleLogger(LogLevel.Debug, json: false, text: sw, buffer: null, file: sink);

                logger.Log(
                    LogEvents.BlockLocked,
                    LogLevel.Warn,
                    "块 #7 现在读不到",
                    [new LogField("blockIndex", 7)]);

                var fromConsole = sw.ToString().TrimEnd();

                // 先关再读：日志文件是以"写"方式持有的，用默认共享模式去读会撞 SharingViolation
                // （这条本身也是个证据——它证明我们确实一直握着句柄，而不是每条都开一次）。
                sink?.Dispose();

                var lines = await File.ReadAllLinesAsync(path);
                var fromFile = lines.Length > 0 ? lines[^1].TrimEnd() : string.Empty;

                // 同一个记录渲染两次是这一层的核心承诺：诊断包里的日志尾
                // 必须和用户当时在终端看到的一模一样，否则"贴出来"就对不上。
                return sink is not null
                    && fromFile.Length > 0
                    && fromFile == fromConsole
                    && fromFile.Contains("blockIndex=7", StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteTree(dir);
            }
        });

        await CheckAsync("诊断包：folder 统计正确、日志尾脱敏、无 .tmp 残留", async () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-diag-" + Guid.NewGuid().ToString("N"));
            var tree = Path.Join(dir, "tree");
            var cfg = Path.Join(dir, "fsync.json");
            var db = Path.Join(dir, "index.db");
            var logFile = Path.Join(dir, "fsyncd.log");
            Directory.CreateDirectory(tree);

            var previousLog = Environment.GetEnvironmentVariable("FSYNC_LOG_FILE");
            try
            {
                await File.WriteAllTextAsync(Path.Join(tree, "工资表-2026.txt"), "secret");
                var seed = await ConfigLoader.LoadAsync(cfg, CancellationToken.None);
                await ConfigLoader.SaveAsync(
                    seed with { Folders = [new FolderSection { Id = "diag", Label = "诊断", Path = tree }] },
                    cfg,
                    CancellationToken.None);
                _ = await IndexerCommand.ScanAsync(new ScanRequest(tree, db, "diag", false, cfg), CancellationToken.None);

                // 一条"最坏情况"的日志：绝对路径 + 真实文件名 + **混合分隔符**。
                // 混合不是编出来的：配置里的根来自 JSON（常写成 /），而拼接文件名时
                // 用的是 Path.DirectorySeparatorChar（\）。实测过 —— 只做前缀替换会
                // 一个字符都换不掉，包就把真实路径带出去了。
                await File.WriteAllTextAsync(
                    logFile,
                    $"任务失败：{tree.Replace('\\', '/')}/工资表-2026.txt\n");

                Environment.SetEnvironmentVariable("FSYNC_LOG_FILE", logFile);

                var config = await ConfigLoader.LoadAsync(cfg, CancellationToken.None);
                var model = await DiagnosticsBundle.BuildAsync(
                    new DiagnosticsInput(cfg, db, config, null),
                    CancellationToken.None);

                var target = Path.Join(dir, "diag.json");
                var written = await DiagnosticsBundle.WriteAsync(model, target, CancellationToken.None);
                var raw = await File.ReadAllTextAsync(written);

                using var doc = JsonDocument.Parse(raw);
                return model.FolderCount == 1
                    && model.Folders[0].Files == 1
                    && model.LogLineCount == 1
                    && !raw.Contains(tree, StringComparison.OrdinalIgnoreCase)
                    && !raw.Contains("工资表", StringComparison.Ordinal)
                    && raw.Contains(Redaction.Mask, StringComparison.Ordinal)
                    && doc.RootElement.TryGetProperty("notWritten", out _)
                    && !File.Exists(written + ".tmp");
            }
            finally
            {
                Environment.SetEnvironmentVariable("FSYNC_LOG_FILE", previousLog);
                TryDeleteTree(dir);
            }
        });

        await CheckAsync("诊断包：索引缺失也照样出包并写明原因", async () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-diag-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var missingDb = Path.Join(dir, "nope.db");
                var model = await DiagnosticsBundle.BuildAsync(
                    new DiagnosticsInput(Path.Join(dir, "fsync.json"), missingDb, null, null),
                    CancellationToken.None);

                // 这就是"最需要诊断的时刻"：配置也没有、库也没有。包必须仍然成立。
                return model.FolderCount == 0
                    && model.IndexState == "no-index"
                    && !File.Exists(missingDb);
            }
            finally
            {
                TryDeleteTree(dir);
            }
        });

        Check("崩溃兜底：Install 幂等（Main 之外再装两次不重复挂）", () =>
        {
            var before = CrashGuard.AttachCount;
            CrashGuard.Install(CrashGuardOptions.FromEnvironment());
            CrashGuard.Install(CrashGuardOptions.FromEnvironment());

            // before >= 1 证明 Main 真的装了（这一条同时守住"哪天把 Install 删了"）；
            // 计数不变证明后两次是空操作。不幂等的后果不是"多写一份包"这么轻 ——
            // 两份包同名不同内容时，没人知道哪一份是现场。
            return before >= 1 && CrashGuard.IsInstalled && CrashGuard.AttachCount == before;
        });

        await CheckAsync("崩溃包：异常落盘、脱敏、无 .tmp 残留", async () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-crash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var secret = Path.Join(Path.GetTempPath(), "工资表-2026.txt");
                var ex = new InvalidOperationException($"无法读取 {secret}", new IOException("句柄失效"));

                var path = CrashGuard.WriteGuarded(
                    new CrashGuardOptions(dir, Keep: 10, IncludeLogTail: false),
                    ex,
                    "main-exception",
                    exitCode: 70,
                    terminating: false,
                    observed: null);

                if (path is null)
                {
                    return false;
                }

                var raw = await File.ReadAllTextAsync(path);
                using var doc = JsonDocument.Parse(raw);
                var crash = doc.RootElement.GetProperty("crash");

                return crash.GetProperty("kind").GetString() == "main-exception"
                    && crash.GetProperty("exitCode").GetInt32() == 70
                    && crash.GetProperty("exceptionType").GetString() == "System.InvalidOperationException"
                    && crash.GetProperty("innerTypes").GetArrayLength() == 1
                    && crash.GetProperty("observed").ValueKind == JsonValueKind.Null
                    && !raw.Contains("工资表", StringComparison.Ordinal)
                    && raw.Contains("<temp>#", StringComparison.Ordinal)
                    && !File.Exists(path + ".tmp");
            }
            finally
            {
                TryDeleteTree(dir);
            }
        });

        await CheckAsync("崩溃包：超长消息与栈被截断（不是整段塞进包里）", async () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-crash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                Exception ex;
                try
                {
                    // 800 层递归：栈会有几万字节，不给上限就会把整段塞进包里。
                    _ = DeepThrow(800, new string('长', 50_000));
                    return false;
                }
                catch (InvalidOperationException caught)
                {
                    ex = caught;
                }

                var path = CrashGuard.WriteGuarded(
                    new CrashGuardOptions(dir, Keep: 10, IncludeLogTail: false),
                    ex,
                    "main-exception",
                    exitCode: 70,
                    terminating: false,
                    observed: null);

                if (path is null)
                {
                    return false;
                }

                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                var crash = doc.RootElement.GetProperty("crash");
                var message = crash.GetProperty("message").GetString() ?? string.Empty;
                var stack = crash.GetProperty("stack").GetString() ?? string.Empty;
                var stackBytes = Encoding.UTF8.GetByteCount(stack);

                // 两条都必须卡在"接近上限"上：只判 ≤ 上限的话，
                // 没截断但恰好很短（空栈）也会绿 —— 那正是空断言。
                return Encoding.UTF8.GetByteCount(message) <= 4096
                    && message.EndsWith("（已截断）", StringComparison.Ordinal)
                    && stackBytes <= 8 * 1024
                    && stackBytes > 6 * 1024;
            }
            finally
            {
                TryDeleteTree(dir);
            }
        });

        await CheckAsync("崩溃包：完整包写不出时降级到 temp 的最小包", async () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-crash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var previousFallback = CrashGuard.FallbackDirectory;
            try
            {
                // 让崩溃目录指向一个**文件**：CreateDirectory 必抛 IOException。
                var notADir = Path.Join(dir, "not-a-dir.txt");
                await File.WriteAllTextAsync(notADir, "x");

                var fallback = Path.Join(dir, "fallback");
                CrashGuard.FallbackDirectory = fallback;

                var path = CrashGuard.WriteGuarded(
                    new CrashGuardOptions(notADir, Keep: 10, IncludeLogTail: false),
                    new InvalidOperationException("目录不可写"),
                    "main-exception",
                    exitCode: 70,
                    terminating: false,
                    observed: null);

                // 完整包不该成功；但必须留下最小包 —— 否则"目录不可写"这个最常见的
                // 崩溃场景就是"什么也没有"。
                if (path is not null)
                {
                    return false;
                }

                var minimal = Directory.EnumerateFiles(fallback, "fsync-crash-*.json").ToArray();
                if (minimal.Length != 1)
                {
                    return false;
                }

                var raw = await File.ReadAllTextAsync(minimal[0]);
                return raw.Contains("\"minimal\":true", StringComparison.Ordinal)
                    && raw.Contains("\"reason\":\"IOException\"", StringComparison.Ordinal)
                    && raw.Contains("InvalidOperationException", StringComparison.Ordinal);
            }
            finally
            {
                CrashGuard.FallbackDirectory = previousFallback;
                TryDeleteTree(dir);
            }
        });

        await CheckAsync("崩溃包：未观察的 Task 异常标 observed 且退出码为 null", async () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-crash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                CrashGuard.HandleUnobserved(
                    new CrashGuardOptions(dir, Keep: 10, IncludeLogTail: false),
                    new AggregateException("任务失败", new InvalidOperationException("内层")));

                var file = Directory.EnumerateFiles(dir, "crash-*.json").FirstOrDefault();
                if (file is null)
                {
                    return false;
                }

                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(file));
                var crash = doc.RootElement.GetProperty("crash");

                // 它**没有**终止进程，所以 exitCode 必须是 null；
                // 顺手把 observed 写进包，是为了让人知道"这个问题已经被收下、不会升级成猝死"。
                return crash.GetProperty("kind").GetString() == "unobserved-task"
                    && crash.GetProperty("observed").GetBoolean()
                    && crash.GetProperty("exitCode").ValueKind == JsonValueKind.Null
                    && crash.GetProperty("innerTypes").GetArrayLength() == 1;
            }
            finally
            {
                TryDeleteTree(dir);
            }
        });

        await CheckAsync("日志尾：写句柄仍打开时也来自文件（不是退回内存）", async () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-logtail-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var previous = Environment.GetEnvironmentVariable("FSYNC_LOG_FILE");
            FileLogSink? sink = null;
            try
            {
                var logPath = Path.Join(dir, "fsyncd.log");
                Environment.SetEnvironmentVariable("FSYNC_LOG_FILE", logPath);
                sink = FileLogSink.TryOpen(logPath);
                if (sink is null)
                {
                    return false;
                }

                sink.Write("2026-11-26T00:00:00.000Z WARN probe/9999 写者仍持有这一行");

                var (lines, source) = DiagnosticsBundle.ReadLogTail(10);

                // source 必须是 file：--diagnostics 是**另一个进程**，退回内存缓冲等于
                // "包里永远没有日志"，而调用方从内容上看不出区别（都是空）。
                return source == "file"
                    && lines.Count == 1
                    && lines[0].Contains("写者仍持有", StringComparison.Ordinal);
            }
            finally
            {
                sink?.Dispose();
                Environment.SetEnvironmentVariable("FSYNC_LOG_FILE", previous);
                TryDeleteTree(dir);
            }
        });

        Check("崩溃包：Sweep 只清 crash-*.json 且保留 10 份", () =>
        {
            var dir = Path.Join(Path.GetTempPath(), "fsync-sweep-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                for (var i = 0; i < 12; i++)
                {
                    File.WriteAllText(Path.Join(dir, $"crash-x{i:00}.json"), "{}");
                }

                // 诊断包不归崩溃清理管：两个保留策略互相看见，就等于"清诊断包时顺手删了崩溃现场"。
                File.WriteAllText(Path.Join(dir, "diag-keep.json"), "{}");

                var removed = DiagnosticsBundle.Sweep(dir, keep: 10, pattern: "crash-*.json");

                return removed == 2
                    && Directory.EnumerateFiles(dir, "crash-*.json").Count() == 10
                    && File.Exists(Path.Join(dir, "diag-keep.json"));
            }
            finally
            {
                TryDeleteTree(dir);
            }
        });

        if (index < MinimumChecks)
        {
            failed++;
            ConsoleOut.Line($"FAIL  自检项不足  checks={index} < {MinimumChecks}");
        }
        ConsoleOut.Line(failed == 0
            ? $"自检通过：{index} 项  checks={index} failed=0"
            : $"自检失败：{failed} 项未通过  checks={index} failed={failed}");
        return failed == 0;
    }

    /// <summary>
    /// 造一个"大文件"的索引条目：<paramref name="blocks"/> 个 4 MiB 块。
    /// 切批逻辑只关心字节数，所以不需要真的造 5000 个对象 —— 但每个块都是**真实**的
    /// protobuf 字段，量出来的尺寸才是线上尺寸（自己估算就是 P1-2 的成因）。
    /// </summary>
    private static WireFileEntry SyntheticEntry(int blocks)
    {
        var entry = new WireFileEntry
        {
            Path = "media/2026/clip.mp4",
            Type = EntryType.File,
            Size = (long)blocks * (4 << 20),
            Version = ByteString.CopyFrom(new byte[24]),
            BlockSize = 3,
        };

        for (var i = 0; i < blocks; i++)
        {
            entry.Blocks.Add(new Block
            {
                Offset = (long)i * (4 << 20),
                Size = 4 << 20,
                Hash = ByteString.CopyFrom(new byte[32]),
            });
        }

        return entry;
    }
}
