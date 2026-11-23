using System.Diagnostics;
using System.Text;
using FileSync.Core;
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
    /// <summary>期望覆盖的检查项数量；少于此数说明自检骨架被删过。</summary>
    public const int MinimumChecks = 33;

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

            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  ({detail})");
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

        Check("信封：NDJSON 往返", () =>
        {
            var payload = NdjsonCodec.ToElement(
                new CommandResultDto(true, "hello"),
                IpcJsonContext.Default.CommandResultDto);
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

        if (index < MinimumChecks)
        {
            failed++;
            Console.WriteLine($"FAIL  自检项不足  checks={index} < {MinimumChecks}");
        }
        Console.WriteLine(failed == 0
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
