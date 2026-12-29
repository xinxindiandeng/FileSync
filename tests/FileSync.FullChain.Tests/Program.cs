using System.Diagnostics;
using FileSync.FullChain.Tests;

Console.WriteLine("== FileSync FullChain Tests ==");
var sw = Stopwatch.StartNew();

await ProtocolBoundaryChecks.RunAsync();
PolicyAndSecurityChecks.Run();
await TransportFullChainChecks.RunAsync();
await ConcurrencyAndPerfChecks.RunAsync();

sw.Stop();
Console.WriteLine($"\nelapsed={sw.Elapsed.TotalSeconds:F1}s");
return Suite.Finish();
