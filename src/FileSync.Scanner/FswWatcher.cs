using FileSync.Core;

namespace FileSync.Scanner;

/// <summary>
/// FSW 兜底事件源（SCAN-M03）。**只在 USN 不可用时启动**，且不能作为正确性依赖：
/// 缓冲区溢出后丢失的事件无法补回，所以溢出必须走 <c>onError</c> → 上层全量 reconcile。
///
/// 一个实例只服务一个根；<see cref="Recover"/> 会重建 watcher（订阅者不变）。
/// 事件里的 FileId/ParentFileId 恒为 0 —— FSW 不提供，ENGN 需自行 stat 补齐。
/// </summary>
public sealed class FswWatcher : IDisposable
{
    /// <summary>FSW 内部缓冲上限（64 KiB 是 Windows 允许的最大值，越小越容易溢出）。</summary>
    private const int BufferSize = 64 * 1024;

    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;
    private string? _root;
    private Action<ChangeEvent>? _onEvent;
    private Action<Exception>? _onError;
    private bool _disposed;

    /// <summary>
    /// 启动监视。路径不存在抛 <see cref="DirectoryNotFoundException"/>（配置错误）；
    /// 返回的 <see cref="IDisposable"/> 用于停止。
    /// </summary>
    public IDisposable Start(string root, Action<ChangeEvent> onEvent, Action<Exception> onError)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(onEvent);
        ArgumentNullException.ThrowIfNull(onError);

        var full = Path.GetFullPath(root);
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException(full);
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_watcher is not null)
            {
                throw new InvalidOperationException("同一个 FswWatcher 只能 Start 一次");
            }

            _root = full;
            _onEvent = onEvent;
            _onError = onError;
            Attach();
        }

        return new Subscription(this);
    }

    /// <summary>重建 watcher。溢出路径会自动调用；外部在怀疑漏事件时也可手动调用。</summary>
    public void Recover()
    {
        lock (_gate)
        {
            if (_disposed || _root is null)
            {
                return;
            }

            Detach();
            try
            {
                Attach();
            }
            catch (Exception ex) when (ex is ArgumentException or DirectoryNotFoundException or IOException)
            {
                // 根目录已被删除（或网络盘断开）：watcher 保持分离，
                // 不在线程池线程上抛——那会崩掉整个进程。上层全量 reconcile 会发现根没了。
                // 注意：Windows 上 FSW 对缺失路径抛 ArgumentException，不是 DNFE。
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Detach();
            _onEvent = null;
            _onError = null;
        }
    }

    private void Attach()
    {
        var watcher = new FileSystemWatcher(_root!)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.Size
                | NotifyFilters.LastWrite
                | NotifyFilters.Attributes,
            InternalBufferSize = BufferSize,
            EnableRaisingEvents = false,
        };

        watcher.Created += (_, e) => Emit(e.FullPath, ChangeEvent.ReasonFileCreate, null);
        watcher.Changed += (_, e) => Emit(
            e.FullPath,
            ChangeEvent.ReasonDataOverwrite | ChangeEvent.ReasonDataExtend | ChangeEvent.ReasonDataTruncation,
            null);
        watcher.Deleted += (_, e) => Emit(e.FullPath, ChangeEvent.ReasonFileDelete, null);
        watcher.Renamed += (_, e) => Emit(
            e.FullPath,
            ChangeEvent.ReasonRenameOldName | ChangeEvent.ReasonRenameNewName,
            e.OldFullPath);
        watcher.Error += (_, e) => OnError(e.GetException());

        _watcher = watcher;
        watcher.EnableRaisingEvents = true;
    }

    private void Detach()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private void Emit(string fullPath, uint reason, string? oldFullPath)
    {
        string? root;
        Action<ChangeEvent>? handler;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            root = _root;
            handler = _onEvent;
        }

        if (root is null || handler is null)
        {
            return;
        }

        var name = ToRelative(root, fullPath);
        if (name is null)
        {
            return;
        }

        string? oldName = null;
        if (oldFullPath is not null)
        {
            oldName = ToRelative(root, oldFullPath);
            if (oldName is null)
            {
                return;
            }
        }

        handler(ChangeEvent.Normalize(reason, 0, 0, name) with
        {
            OldName = oldName,
            // 删除事件里路径已不存在，Directory.Exists 会返回 false；目录标记以引擎的 stat 为准。
            IsDirectory = Directory.Exists(fullPath),
        });
    }

    private void OnError(Exception ex)
    {
        Action<Exception>? handler;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            handler = _onError;
        }

        handler?.Invoke(ex);

        // 不在 FSW 自己的事件线程上 Dispose watcher，避免重入。
        ThreadPool.QueueUserWorkItem(static state => ((FswWatcher)state!).Recover(), this);
    }

    /// <summary>
    /// 全路径 → 安全相对路径（'/' 分隔）。根外、根自身、.fsync 子树、非法路径一律返回 null：
    /// FSW 的事件回调里抛异常会杀死订阅者，宁可丢一条也不能炸。
    /// </summary>
    private static string? ToRelative(string root, string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
        {
            return null;
        }

        string relative;
        try
        {
            relative = Path.GetRelativePath(root, fullPath);
        }
        catch (ArgumentException)
        {
            return null;
        }

        relative = relative.Replace('\\', '/');
        if (relative is "." or ".."
            || relative.StartsWith("../", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            return null;
        }

        // 内部目录（.fsync / .fsync-versions / .fsync-trash）任何层级都不产生事件：
        // 它们是本程序自己写的，回声进索引就会变成"我自己改了自己的文件"。
        if (ScanOptions.IsInternalPath(relative))
        {
            return null;
        }

        return PathGuard.Check(relative) == PathCheck.Ok ? relative : null;
    }

    private sealed class Subscription(FswWatcher owner) : IDisposable
    {
        private FswWatcher? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Dispose();
    }
}
