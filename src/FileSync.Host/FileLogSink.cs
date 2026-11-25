using System.Text;

namespace FileSync.Host;

/// <summary>
/// 把日志追加到文件。存在的唯一理由：<c>--diagnostics</c> 是**另一个进程**，
/// 它读不到 daemon 内存里的 <see cref="Core.Diagnostics.LogBuffer"/>，
/// 只能从磁盘上取"日志尾 2000 行"。
///
/// <para>
/// 路径默认在 <c>%LOCALAPPDATA%\FSync\logs\</c>，**绝不能放在同步根里** ——
/// 那会让扫描器把日志当业务内容同步出去，并且每写一行就制造一次变更（门禁 §4.4 同一个坑）。
/// </para>
/// <para>
/// 写入失败（无权限、磁盘满）**不允许把进程带崩**：日志是诊断手段，不是业务前提。
/// 失败一次就把自己关掉，之后只走 stderr，避免每行都抛一次异常。
/// </para>
/// </summary>
internal sealed class FileLogSink : IDisposable
{
    /// <summary>单个文件上限。超过就滚一份到 <c>.1</c>（只留一份，日志不是审计账本）。</summary>
    private const long MaxBytes = 5 * 1024 * 1024;

    /// <summary>每写这么多行才 stat 一次文件长度 —— 每行 stat 是给热路径加 syscall。</summary>
    private const int CheckRotateEvery = 256;

    private readonly object _gate = new();
    private readonly string _path;
    private StreamWriter? _writer;
    private int _writes;
    private bool _disabled;

    private FileLogSink(string path, StreamWriter writer)
    {
        _path = path;
        _writer = writer;
    }

    public string Path => _path;

    /// <summary>环境变量覆盖：<c>FSYNC_LOG_FILE=&lt;路径&gt;</c>；<c>off</c> 关闭文件日志。</summary>
    public static string? ResolvePath() => Environment.GetEnvironmentVariable("FSYNC_LOG_FILE") switch
    {
        null or "" => DefaultPath,
        var v when v.Equals("off", StringComparison.OrdinalIgnoreCase) => null,
        var v => v,
    };

    public static string DefaultPath => System.IO.Path.Join(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FSync",
        "logs",
        "fsyncd.log");

    /// <summary>打不开就返回 <c>null</c>（调用方退回只写 stderr），不抛。</summary>
    public static FileLogSink? TryOpen(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Rotate(path);

            var stream = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);

            // 每条 flush：崩溃前的最后一条日志才有价值，缓冲区里那一行等于没写。
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            return new FileLogSink(path, writer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    public void Write(string line)
    {
        lock (_gate)
        {
            if (_disabled || _writer is null)
            {
                return;
            }

            try
            {
                _writer.WriteLine(line);

                if (++_writes % CheckRotateEvery == 0)
                {
                    if (_writer.BaseStream.Length > MaxBytes)
                    {
                        // 关掉自己再滚：Windows 上文件被自己持有时不能改名。
                        _writer.Dispose();
                        _writer = null;
                        Rotate(_path);
                        _writer = new StreamWriter(
                            new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                            new UTF8Encoding(false)) { AutoFlush = true };
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // 写不下去就永久闭嘴：日志组件自己刷屏是最坏的一种故障。
                _disabled = true;
                _writer?.Dispose();
                _writer = null;
            }
        }
    }

    private static void Rotate(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
            {
                File.Move(path, path + ".1", overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 滚不动就算了，继续往原文件追加；满盘时这行本身也写不进去。
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
