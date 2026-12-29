using System.Globalization;

namespace FileSync.FullChain.Tests;

/// <summary>极简断言外壳：输出格式与仓内其它自检一致（PASS/FAIL 行 + 末尾 RESULT）。</summary>
internal static class Suite
{
    public static int Checks { get; private set; }

    public static int Failures { get; private set; }

    public static void Section(string title) => Console.WriteLine($"\n== {title} ==");

    public static void Check(string name, bool condition, string? detail = null)
    {
        Checks++;
        if (condition)
        {
            Console.WriteLine(detail is null ? $"  PASS  {name}" : $"  PASS  {name}  （{detail}）");
            return;
        }

        Failures++;
        Console.WriteLine(detail is null ? $"  FAIL  {name}" : $"  FAIL  {name}  （{detail}）");
    }

    public static void Metric(string name, FormattableString value) =>
        Console.WriteLine($"  METRIC {name}={value.ToString(CultureInfo.InvariantCulture)}");

    public static int Finish()
    {
        Console.WriteLine($"\nchecks={Checks} failed={Failures}");
        Console.WriteLine(Failures == 0 ? "RESULT=PASS" : "RESULT=FAIL");
        return Failures == 0 ? 0 : 1;
    }
}
