using System.Text;
using FileSync.Ipc;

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
    public const int MinimumChecks = 18;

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

        var data = new DemoData();
        Check("演示数据：有文件夹", () => data.Folders().Length > 0);
        Check("演示数据：状态有版本号", () => !string.IsNullOrEmpty(data.Status().DaemonVersion));

        Check("命令：暂停后状态变为已暂停", () =>
        {
            var folder = data.Folders()[0];
            var paused = data.Pause(folder.Id);
            return paused.Ok && data.Folders().Any(f => f.Id == folder.Id && f.State == "paused");
        });

        Check("命令：恢复后回到同步中", () =>
        {
            var folder = data.Folders()[0];
            var resumed = data.Resume(folder.Id);
            return resumed.Ok && data.Folders().Any(f => f.Id == folder.Id && f.State != "paused");
        });

        // 未知文件夹必须**抛错**，不能返回 Ok=false 就当作"已处理"：
        // IPC 层把 Ok=false 映射成可展示的失败，把伪造成功映射成"什么都没发生"。
        Check("未知文件夹：拒绝而不是伪造成功", () =>
        {
            try
            {
                _ = data.Pause("不存在的文件夹");
                return false;
            }
            catch (DemoException)
            {
                return true;
            }
        });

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
}
