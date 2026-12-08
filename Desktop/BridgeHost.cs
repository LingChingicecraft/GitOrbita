using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GitOrbita.Desktop;

/// <summary>
/// Bridge host (D16): serves the Enclave build and a token-gated WebSocket endpoint.
/// The Avalonia shell and the headless smoke test share this host.
/// </summary>
internal sealed class BridgeHost : IAsyncDisposable
{
    private const int NodeCount = 20_000;
    private const int ChunkSize = 1_000;
    private const string RepoId = "synthetic";

    private WebApplication? application;

    public string PageUrl { get; private set; } = string.Empty;

    public string WebSocketUrl { get; private set; } = string.Empty;

    public static async Task<BridgeHost> StartAsync()
    {
        var host = new BridgeHost();
        await host.StartCoreAsync();
        return host;
    }

    public Task WaitForShutdownAsync() =>
        this.application?.WaitForShutdownAsync() ?? Task.CompletedTask;

    private async Task StartCoreAsync()
    {
        var distPath = ResolveDistPath();

        var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));

        var app = builder.Build();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

        if (Directory.Exists(distPath))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(distPath),
                RequestPath = "/" + token,
            });
        }

        app.Map("/" + token + "/ws", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await RunSessionAsync(socket, context.RequestAborted);
        });

        app.MapGet("/", () => Results.Text("GitOrbita bridge. Open the token URL printed by the host."));

        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>();
        var baseUrl = addresses?.Addresses.FirstOrDefault() ?? "http://127.0.0.1";

        this.application = app;
        this.PageUrl = $"{baseUrl}/{token}/index.html";
        this.WebSocketUrl = $"{baseUrl.Replace("http://", "ws://", StringComparison.Ordinal)}/{token}/ws";
    }

    private static string ResolveDistPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Enclave", "dist");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return Path.Combine(AppContext.BaseDirectory, "enclave");
    }

    private static async Task RunSessionAsync(WebSocket socket, CancellationToken ct)
    {
        var hello = await ReceiveTextAsync(socket, ct);
        Console.WriteLine($"HELLO {hello}");
        Console.Out.Flush();

        var sent = new ByteCounter();
        await SendAsync(socket, new SchemaMessage(ProtocolJson.Version, "schema", 1, ProtocolJson.NodeFields), sent, ct);

        var chunks = BuildChunks();
        var totalEdges = chunks.Sum(c => c.Edges.Length);
        await SendAsync(
            socket,
            new SnapshotMessage(ProtocolJson.Version, "snapshot", RepoId, NodeCount, totalEdges),
            sent,
            ct);

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            await SendAsync(
                socket,
                new ChunkMessage(
                    ProtocolJson.Version, "chunk", RepoId, i, i == chunks.Count - 1, chunk.Nodes, chunk.Edges),
                sent,
                ct);
        }

        Console.WriteLine($"CHUNKS_DONE count={chunks.Count} ms={sw.ElapsedMilliseconds} bytes={sent.Value}");
        Console.Out.Flush();

        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var message = await ReceiveTextAsync(socket, ct);
                if (message is null)
                {
                    break;
                }

                Console.WriteLine($"CLIENT {message}");
            }
        }
        catch (Exception)
        {
            // Client disconnected; the using scope releases the socket.
        }
    }

    private static async Task SendAsync<T>(WebSocket socket, T message, ByteCounter counter, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, ProtocolJson.Options);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        counter.Add(bytes.Length);
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                break;
            }
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static List<(StarNode[] Nodes, StarEdge[] Edges)> BuildChunks()
    {
        var chunks = new List<(StarNode[], StarEdge[])>();
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var messageTail = string.Concat(Enumerable.Repeat("提交信息测试", 30));

        for (var start = 0; start < NodeCount; start += ChunkSize)
        {
            var count = Math.Min(ChunkSize, NodeCount - start);
            var nodes = new StarNode[count];
            var edges = new List<StarEdge>(count * 2);

            for (var k = 0; k < count; k++)
            {
                var index = start + k;
                var parentCount = index == 0 ? 0 : (index % 5 == 0 && index > 1 ? 2 : 1);

                nodes[k] = new StarNode(
                    Sha: index.ToString("x40"),
                    Index: index,
                    X: 1f - index / (float)(NodeCount - 1),
                    Y: (index % 7) / 6f,
                    Z: (index * 37 % 100) / 100f,
                    ColorKey: 0,
                    Size: 1f,
                    ParentCount: parentCount,
                    Message: $"commit {index}: {messageTail}",
                    AuthorName: "author",
                    AuthorEmail: "author@example.com",
                    AuthorTime: baseTime.AddMinutes(-index).ToString("O"),
                    CommitTime: baseTime.AddMinutes(-index).ToString("O"),
                    FileCount: index % 10,
                    Additions: index % 100,
                    Deletions: index % 50);

                if (index > 0)
                {
                    edges.Add(new StarEdge(index, index - 1));
                }

                if (parentCount == 2 && index > 1)
                {
                    edges.Add(new StarEdge(index, index - 2));
                }
            }

            chunks.Add((nodes, edges.ToArray()));
        }

        return chunks;
    }

    public async ValueTask DisposeAsync()
    {
        if (this.application is { } app)
        {
            this.application = null;
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class ByteCounter
    {
        private long value;

        public long Value => Interlocked.Read(ref this.value);

        public void Add(long count) => Interlocked.Add(ref this.value, count);
    }
}
