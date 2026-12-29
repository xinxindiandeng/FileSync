using System.Net;
using FileSync.Core;
using FileSync.Protocol;
using FileSync.Protocol.Wire;
using FileSync.Transport;
using Google.Protobuf;

namespace FileSync.FullChain.Tests;

/// <summary>全程序共用的两个设备身份（自签证书 + 指纹固定）。</summary>
internal static class TestIdentities
{
    public static readonly DeviceIdentity A = new(CertificateFactory.CreateSelfSigned("fsync-full-a", TimeSpan.FromDays(30)));

    public static readonly DeviceIdentity B = new(CertificateFactory.CreateSelfSigned("fsync-full-b", TimeSpan.FromDays(30)));
}

/// <summary>一条真实回环 TLS 连接 + 客户端块流水线 + 服务端读循环。</summary>
internal sealed class BlockLink : IAsyncDisposable
{
    public required PeerConnector Server { get; init; }

    public required PeerConnector Client { get; init; }

    public required PeerConnection ServerConn { get; init; }

    public required PeerConnection ClientConn { get; init; }

    public required BlockPipeline Pipeline { get; init; }

    public required CancellationTokenSource Cts { get; init; }

    public required Task ServerLoop { get; init; }

    public required Task ClientLoop { get; init; }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Pipeline.Dispose();
        }
        catch
        {
            // 清理阶段不掩盖主失败
        }

        try
        {
            Cts.Cancel();
        }
        catch
        {
        }

        try
        {
            await ClientConn.DisposeAsync();
        }
        catch
        {
        }

        try
        {
            await ServerConn.DisposeAsync();
        }
        catch
        {
        }

        Client.Dispose();
        Server.Dispose();

        try
        {
            await Task.WhenAll(ServerLoop, ClientLoop).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }

        Cts.Dispose();
    }
}

internal static class TestLink
{
    public static async Task<BlockLink?> OpenBlockLinkAsync(
        Func<PeerConnection, BlockRequest, CancellationToken, ValueTask> onRequest,
        int credits = 4,
        TimeSpan? timeout = null,
        TokenBucket? bucket = null)
    {
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var server = new PeerConnector(TestIdentities.A, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));
        var client = new PeerConnector(TestIdentities.B, CapabilitySet.Parse(["cdc-v1"]), new IPEndPoint(IPAddress.Loopback, 0));

        try
        {
            var acceptTask = server.AcceptAsync(p => p == TestIdentities.B.Id, cts.Token).AsTask();
            var dial = await client.DialAsync(new IPEndPoint(IPAddress.Loopback, server.Port), TestIdentities.A.Id, cts.Token);
            var accepted = await acceptTask;
            if (dial.Connection is null || accepted.Connection is null)
            {
                client.Dispose();
                server.Dispose();
                cts.Dispose();
                return null;
            }

            var serverConn = accepted.Connection;
            var clientConn = dial.Connection;
            var pipeline = new BlockPipeline(clientConn, credits, timeout ?? TimeSpan.FromSeconds(10), bucket);

            var serverLoop = serverConn.RunReceiveLoopAsync(async (type, _, payload) =>
            {
                if (type != FrameType.Request)
                {
                    return;
                }

                var request = BlockRequest.Parser.ParseFrom(payload.Span);
                await onRequest(serverConn, request, cts.Token);
            }, cts.Token).AsTask();

            var clientLoop = clientConn.RunReceiveLoopAsync((type, flags, payload) =>
            {
                pipeline.OnFrame(type, flags, payload);
                return ValueTask.CompletedTask;
            }, cts.Token).AsTask();

            return new BlockLink
            {
                Server = server,
                Client = client,
                ServerConn = serverConn,
                ClientConn = clientConn,
                Pipeline = pipeline,
                Cts = cts,
                ServerLoop = serverLoop,
                ClientLoop = clientLoop,
            };
        }
        catch
        {
            client.Dispose();
            server.Dispose();
            cts.Dispose();
            throw;
        }
    }

    public static byte[] RandomBytes(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    public static byte[] HashBytes(BlockHash hash)
    {
        var buffer = new byte[BlockHash.SizeBytes];
        hash.WriteTo(buffer);
        return buffer;
    }

    public static BlockRequest MakeRequest(int blockIdx, ReadOnlySpan<byte> data)
    {
        var hash = BlockHasher.Compute(data);
        return new BlockRequest
        {
            Folder = "tree",
            Path = "file.bin",
            BlockIdx = blockIdx,
            Hash = ByteString.CopyFrom(HashBytes(hash)),
        };
    }

    public static ValueTask<bool> SendOkAsync(
        PeerConnection conn,
        uint requestId,
        ReadOnlyMemory<byte> data,
        BlockHash hash,
        CancellationToken ct) =>
        conn.SendBlockAsync(
            new BlockFrameHeader
            {
                RequestId = requestId,
                Size = data.Length,
                Status = BlockFrameStatus.Ok,
                Hash = hash,
            },
            data,
            owner: null,
            ct);
}
