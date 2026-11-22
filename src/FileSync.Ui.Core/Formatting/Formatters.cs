using System.Globalization;

namespace FileSync.Ui.Core.Formatting;

/// <summary>
/// 显示层格式化。集中一处的原因很实际：
/// "1.2 MB" 这种字符串一旦在三个页面各写一遍，第三个页面迟早写成 "1.2MB"。
/// 所有方法都是纯函数，便于测试。
/// </summary>
public static class Formatters
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    /// <summary>字节数 → 1.2 MB 风格。负数按 0 显示。</summary>
    public static string Bytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        // 字节单位不显示小数，其余保留一位，符合用户对文件大小的直觉。
        return unit == 0
            ? $"{value:0} {Units[unit]}"
            : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {Units[unit]}";
    }

    /// <summary>速率 → 1.2 MB/s；为 0 时显示长横线而不是 0 B/s。</summary>
    public static string Rate(long bytesPerSecond) =>
        bytesPerSecond <= 0 ? "—" : $"{Bytes(bytesPerSecond)}/s";

    /// <summary>百分比 → 37%。分母为 0 时返回 0%。</summary>
    public static string Percent(long done, long total)
    {
        if (total <= 0)
        {
            return "0%";
        }

        var percent = Math.Clamp(done * 100.0 / total, 0, 100);
        return percent.ToString("0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>相对时间：刚刚 / N 分钟前 / N 小时前 / 日期。</summary>
    public static string Relative(DateTimeOffset time, DateTimeOffset now)
    {
        if (time > now)
        {
            return "刚刚";
        }

        var span = now - time;
        if (span.TotalMinutes < 1)
        {
            return "刚刚";
        }

        if (span.TotalHours < 1)
        {
            return $"{(int)span.TotalMinutes} 分钟前";
        }

        if (span.TotalDays < 1)
        {
            return $"{(int)span.TotalHours} 小时前";
        }

        if (span.TotalDays < 7)
        {
            return $"{(int)span.TotalDays} 天前";
        }

        return time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>运行时长：1 天 3 小时 / 12 分钟。</summary>
    public static string Uptime(int seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (span.TotalDays >= 1)
        {
            return $"{(int)span.TotalDays} 天 {span.Hours} 小时";
        }

        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours} 小时 {span.Minutes} 分钟";
        }

        return $"{Math.Max(1, span.Minutes)} 分钟";
    }
}
