using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FileSync.Ipc;
using FileSync.Ui.Core.Connection;

namespace FileSync.Ui.Core.Connection;

/// <summary>服务端返回的业务错误。Code/Kind 直接来自错误信封。</summary>
public sealed class IpcCommandException(string code, string kind, string message)
    : Exception(message)
{
    public string Code { get; } = code;
    public string Kind { get; } = kind;
}

/// <summary>版本无交集。UI 应显示专用页，不猜测也不降级。</summary>
public sealed class IpcIncompatibleException(string message) : Exception(message);

/// <summary>
/// IPC 客户端：连接命名管道、执行 hello 协商、收发 NDJSON 帧、自动重连。
/// 设计要点：
///   * 单读单写：读循环独占读取，写操作由信号量串行化；
///   * 请求响应按 id 配对，读循环不阻塞在业务处理上；
///   * 连接失败不是异常，而是事件（UI 据此进入 DaemonDown）。
/// </summary>
public sealed class IpcClient : IAsyncDisposable
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource<Envelope>> _pending = new();
    private NamedPipeClientStream? _pipe;
    private NdjsonReader? _reader;
    private SemaphoreSlim? _writeGate;
    private int _nextId;
    private volatile bool _connected;

    /// <summary>连接循环单飞标志：Start/重试被重复调用时不允许起第二条循环。</summary>
    private int _running;

    /// <summary>当前退避等待的取消源，手动重试用它跳过剩余等待。</summary>
    private CancellationTokenSource? _retryDelay;

    /// <summary>握手成功。</summary>
    public event Action? Connected;

    /// <summary>连接断开或从未建立。</summary>
    public event Action? Disconnected;

    /// <summary>收到服务端事件推送（非响应）。</summary>
    public event Action<Envelope>? EventReceived;

    /// <summary>版本无交集。</summary>
    public event Action<string>? Incompatible;

    /// <summary>当前是否已连接。</summary>
    public bool IsConnected => _connected;

    /// <summary>协商后的能力位。</summary>
    public string[] Caps { get; private set; } = [];

    /// <summary>协商后的协议版本。</summary>
    public int Version { get; private set; }

    /// <summary>
    /// 最近一次连接失败的原因（类型 + 消息）。成功握手后清空。
    /// 只暴露"为什么没连上"，不在这里打日志：UI 进程没有日志汇，写出来也没人看；
    /// 真正需要留痕的是 daemon 侧。
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// 连接 + 读取循环。内部按指数退避重连，直到取消。
    /// 调用方通常只启动一次，不需要自己写 while。
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        // 单飞：UI 的"启动服务/重试连接"按钮都会再调一次 Start。
        // 两条循环同时存在会互相覆盖 _pipe，表现为连接反复抖动、永远停在"正在连接"。
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            return;
        }

        var attempt = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await ConnectAsync(ct).ConfigureAwait(false);
                    attempt = 0;
                    _connected = true;
                    Connected?.Invoke();

                    await ReadLoopAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (IpcIncompatibleException ex)
                {
                    _connected = false;
                    LastError = ex.Message;
                    Incompatible?.Invoke(ex.Message);
                }
                catch (Exception ex)
                {
                    _connected = false;
                    LastError = $"{ex.GetType().Name}：{ex.Message}";
                }
                finally
                {
                    Cleanup();
                    if (!ct.IsCancellationRequested)
                    {
                        Disconnected?.Invoke();
                    }
                }

                if (ct.IsCancellationRequested)
                {
                    break;
                }

                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _retryDelay = delayCts;
                try
                {
                    await Task.Delay(BackoffPolicy.NextDelay(attempt++), delayCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 手动重试：跳过剩余退避，马上进入下一轮。
                    attempt = 0;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                finally
                {
                    _retryDelay = null;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>手动重试：打断当前退避等待，立即重新连接（"重试连接"按钮）。</summary>
    public void Wake()
    {
        try
        {
            _retryDelay?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 退避刚结束、取消源已被释放：下一轮本来就会开始，无需处理。
        }
    }

    /// <summary>
    /// 发送请求并等待响应。未连接或写失败会抛 IOException，
    /// 由页面层转成 Error 态。
    /// </summary>
    public async Task<Envelope> RequestAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        var pipe = _pipe;
        var gate = _writeGate;
        if (!_connected || pipe is null || gate is null)
        {
            throw new IOException("同步服务未连接");
        }

        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;

        try
        {
            using var registration = ct.Register(() => completion.TrySetCanceled(ct));
            await NdjsonCodec.WriteAsync(
                pipe,
                new Envelope { Id = id, Method = method, Params = parameters },
                gate,
                ct).ConfigureAwait(false);

            return await completion.Task.ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    /// <summary>强类型请求：成功返回结果，失败抛 IpcCommandException。</summary>
    public async Task<TResult> RequestAsync<TResult>(
        string method,
        JsonElement? parameters,
        JsonTypeInfo<TResult> resultInfo,
        CancellationToken ct)
    {
        var envelope = await RequestAsync(method, parameters, ct).ConfigureAwait(false);
        if (envelope.Ok != true || envelope.Result is null)
        {
            var error = envelope.Error;
            throw new IpcCommandException(
                error?.Code ?? "FS-5001",
                error?.Kind ?? "Transient",
                error?.Message ?? "操作没有完成");
        }

        var result = NdjsonCodec.FromElement(envelope.Result.Value, resultInfo);
        return result ?? throw new IpcCommandException(
            "FS-5002", "Permanent", "服务返回了无法解析的结果");
    }

    /// <summary>尽力而为地通知服务端断开，避免服务端留下死连接。</summary>
    public async ValueTask DisposeAsync()
    {
        var pipe = _pipe;
        var gate = _writeGate;
        if (pipe is not null && gate is not null && _connected)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                await NdjsonCodec.WriteAsync(
                    pipe,
                    new Envelope { Event = "bye" },
                    gate,
                    timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // 退出路径不因为"告别消息没发出去"而报错。
            }
        }

        Cleanup();
        await ValueTask.CompletedTask;
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(
            ".", IpcProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        // 2 秒连不上就认为服务未运行；外层会退避重试。
        await pipe.ConnectAsync(2000, ct).ConfigureAwait(false);

        _pipe = pipe;
        _reader = new NdjsonReader(pipe);
        _writeGate = new SemaphoreSlim(1, 1);

        // 首帧必须是 hello。
        await NdjsonCodec.WriteAsync(
            pipe,
            new Envelope
            {
                Id = 0,
                Method = IpcProtocol.Methods.Hello,
                Params = NdjsonCodec.ToElement(
                    new HelloRequestDto([IpcProtocol.Version], "ui/1.0.0"),
                    IpcJsonContext.Relaxed.HelloRequestDto),
            },
            _writeGate,
            ct).ConfigureAwait(false);

        var line = await _reader.ReadLineAsync(IpcProtocol.MaxFrameBytes, ct).ConfigureAwait(false)
                   ?? throw new IOException("同步服务在握手前关闭了连接");

        if (!NdjsonCodec.TryParse(line, out var response) || response is null)
        {
            throw new IOException("握手响应不是合法 JSON");
        }

        if (response.Ok != true || response.Result is null)
        {
            var code = response.Error?.Code;
            if (code == "FS-4003")
            {
                throw new IpcIncompatibleException(response.Error?.Message ?? "IPC 版本不兼容");
            }

            throw new IOException(response.Error?.Message ?? "握手失败");
        }

        var hello = NdjsonCodec.FromElement(response.Result.Value, IpcJsonContext.Relaxed.HelloResultDto)
                    ?? throw new IOException("握手结果无法解析");

        var negotiated = IpcVersion.Negotiate([IpcProtocol.Version], [hello.V]);
        if (negotiated is null)
        {
            throw new IpcIncompatibleException($"服务端版本 {hello.V} 与界面不兼容");
        }

        Version = negotiated.Value;
        Caps = hello.Caps;
        LastError = null;
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var reader = _reader ?? throw new InvalidOperationException("读取器未初始化");

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(IpcProtocol.MaxFrameBytes, ct).ConfigureAwait(false);
            if (line is null)
            {
                return;
            }

            // 坏行只丢该行，不丢连接（§19.3）。
            if (!NdjsonCodec.TryParse(line, out var envelope) || envelope is null)
            {
                continue;
            }

            if (envelope.Id is int id && _pending.TryRemove(id, out var completion))
            {
                completion.TrySetResult(envelope);
                continue;
            }

            if (envelope.Event is not null)
            {
                EventReceived?.Invoke(envelope);
            }
        }
    }

    /// <summary>关闭管道并让所有等待中的请求立即失败。</summary>
    private void Cleanup()
    {
        _connected = false;

        var pipe = Interlocked.Exchange(ref _pipe, null);
        try
        {
            pipe?.Dispose();
        }
        catch
        {
            // 关闭路径不抛：管道可能已被对端断开。
        }

        _reader = null;
        _writeGate?.Dispose();
        _writeGate = null;

        foreach (var pair in _pending)
        {
            pair.Value.TrySetException(new IOException("连接已断开"));
        }

        _pending.Clear();
    }
}
