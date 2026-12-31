using System.Diagnostics;
using FileSync.FullChain.Tests;

// 挂起看门狗：任何分组 180s 没有任何推进 → 打印卡点并以退出码 2 结束（CI 不会静默空转）。
Suite.StartWatchdog();

Console.WriteLine("== FileSync FullChain Tests ==");
var sw = Stopwatch.StartNew();

await ProtocolBoundaryChecks.RunAsync();
PolicyAndSecurityChecks.Run();
await TransportFullChainChecks.RunAsync();
await ConcurrencyAndPerfChecks.RunAsync();
await SchedulingAndGcChecks.RunAsync();

sw.Stop();
Console.WriteLine($"\nelapsed={sw.Elapsed.TotalSeconds:F1}s");
return Suite.Finish();
