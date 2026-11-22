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
    public const int MinimumChecks = 9;

    public static async Task<bool> RunAsync(int injectFailure = 0)
    {
        var failed = 0;
        var index = 0;

        void Check(string name, Func<bool> test)
        {
            index++;
            bool ok;
            string detail;
            try
            {
                ok = test();
                detail = ok ? "ok" : "断言不成立";
            }
            catch (Exception ex)
            {
                ok = false;
                detail = ex.GetType().Name + "：" + ex.Message;
            }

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
