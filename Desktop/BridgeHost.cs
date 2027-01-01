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
using GitOrbita.Desktop.History;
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
    private const int RenderMaxNodes = SharedLimits.RenderMaxNodes;
    private const int PreviewNodes = 1000;
    private const int ChunkSize = 1000;

    private WebApplication? application;

    public string PageUrl { get; private set; } = string.Empty;

    public string WebSocketUrl { get; private set; } = string.Empty;

    /// <summary>当前星图使用的仓库路径；由 UI 在打开仓库时更新。</summary>
    public string? RepositoryPath { get; set; }

    private StarMapParameters parameters = StarMapParameters.Default();

    /// <summary>
    /// 星图请求跳转到流式图。由 MainWindow 订阅，BridgeHost 只负责校验并转发。
    /// </summary>
    public event Action<string, string>? NavigationRequested;

    public static async Task<BridgeHost> StartAsync(
        string? repositoryPath = null,
        StarMapParameters? starMapParameters = null)
    {
        var host = new BridgeHost
        {
            RepositoryPath = repositoryPath,
            parameters = starMapParameters ?? StarMapParameters.Default(),
        };
        await host.StartCoreAsync();
        return host;
    }

    public Task WaitForShutdownAsync() =>
        this.application?.WaitForShutdownAsync() ?? Task.CompletedTask;

    private async Task StartCoreAsync()
    {
        if (StarMapParameters.LoadUserState() is { } saved)
        {
            this.parameters.Layout = saved.Layout;
            this.parameters.Render = saved.Render;
        }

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

        app.MapPost("/" + token + "/layout", async context =>
        {
            try
            {
                using var reader = new StreamReader(context.Request.Body);
                var json = await reader.ReadToEndAsync();
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var state = JsonSerializer.Deserialize<StarMapUserState>(json, options);
                var layout = state?.Layout;
                if (layout is null)
                {
                    layout = JsonSerializer.Deserialize<StarMapLayoutParameters>(json, options);
                }

                if (layout is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                var holder = new StarMapParameters
                {
                    Layout = layout,
                    Render = state?.Render ?? this.parameters.Render,
                };
                holder.Normalize();
                this.parameters.Layout = holder.Layout;
                this.parameters.Render = holder.Render;
                StarMapParameters.SaveUserState(holder.Layout, holder.Render);
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsync("ok");
            }
            catch
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
            }
        });

        app.MapGet("/" + token + "/layout", () =>
        {
            var json = JsonSerializer.Serialize(
                new
                {
                    layout = this.parameters.Layout,
                    render = this.parameters.Render,
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return Results.Text(json, "application/json");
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

    private async Task RunSessionAsync(WebSocket socket, CancellationToken ct)
    {
        var hello = await ReceiveTextAsync(socket, ct);
        Console.WriteLine($"HELLO {hello}");
        Console.Out.Flush();

        var sent = new ByteCounter();
        await SendAsync(socket, new SchemaMessage(ProtocolJson.Version, "schema", 1, ProtocolJson.NodeFields), sent, ct);

        var render = this.parameters.Render;
        Console.WriteLine(
            $"STARPARAMS source={this.parameters.Source} step={this.parameters.Layout.StepDegrees} " +
            $"pointSize={render.PointSize} cameraZ={render.CameraZ}");
        Console.Out.Flush();

        await SendParamsAsync(socket, sent, ct);

        var maxNodes = Math.Clamp(this.parameters.Layout.MaxNodes, 1, RenderMaxNodes);
        StarGraph? preview = null;

        if (maxNodes > PreviewNodes)
        {
            // 先发一个 1000 节点的预览图，避免 100k 仓库在“握手”阶段长时间空白。
            preview = await StarMapBuilder.BuildAsync(
                this.RepositoryPath, PreviewNodes, ct, this.parameters.Layout);
            Console.WriteLine(
                $"STARPREVIEW path={this.RepositoryPath} nodes={preview.Nodes.Length} edges={preview.Edges.Length}");
            Console.Out.Flush();
            await SendGraphAsync(socket, preview, sent, ct, false);
        }

        var graph = await StarMapBuilder.BuildAsync(
            this.RepositoryPath, maxNodes, ct, this.parameters.Layout);
        Console.WriteLine(
            $"STARMAP path={this.RepositoryPath} nodes={graph.Nodes.Length} edges={graph.Edges.Length}");
        Console.Out.Flush();

        if (preview is null || preview.Nodes.Length != graph.Nodes.Length)
        {
            await SendGraphAsync(socket, graph, sent, ct, true);
        }
        else
        {
            // The preview already contained the complete node set, but its chunks
            // were sent with isFinal=false. Without a final marker the WebView
            // would stay on "接收中..." forever for small repositories.
            await SendAsync(
                socket,
                new ChunkMessage(
                    ProtocolJson.Version, "chunk", graph.RepoId, 0, true,
                    Array.Empty<StarNode>(), Array.Empty<StarEdge>()),
                sent,
                ct);
            Console.WriteLine($"FINAL_MARKER nodes={graph.Nodes.Length}");
            Console.Out.Flush();
        }

        Console.WriteLine($"CHUNKS_DONE bytes={sent.Value}");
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
                if (IsReloadRequest(message))
                {
                    Console.WriteLine("RELOAD");
                    Console.Out.Flush();
                    await SendParamsAsync(socket, sent, ct);
                    var reloadMaxNodes = Math.Clamp(this.parameters.Layout.MaxNodes, 1, RenderMaxNodes);
                    var reloadGraph = await StarMapBuilder.BuildAsync(
                        this.RepositoryPath, reloadMaxNodes, ct, this.parameters.Layout);
                    await SendGraphAsync(socket, reloadGraph, sent, ct, true);
                    continue;
                }

                if (TryReadNavigateRequest(message, out var navigateSha, out var navigateRepoId))
                {
                    this.HandleNavigate(navigateRepoId, navigateSha);
                }
            }
        }
        catch (Exception)
        {
            // Client disconnected; the using scope releases the socket.
        }
    }

    private void HandleNavigate(string? repoId, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha) || string.IsNullOrWhiteSpace(this.RepositoryPath))
        {
            return;
        }

        // 星图可能来自旧仓库；repoId 不匹配时直接丢弃，避免跳到错误仓库。
        var currentRepoId = StarMapBuilder.ComputeRepoId(this.RepositoryPath);
        if (!string.IsNullOrEmpty(repoId) &&
            !string.Equals(repoId, currentRepoId, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"NAVIGATE STALE repo={repoId} current={currentRepoId}");
            return;
        }

        Console.WriteLine($"NAVIGATE sha={sha}");
        this.NavigationRequested?.Invoke(this.RepositoryPath, sha);
    }

    private static bool TryReadNavigateRequest(
        string message,
        out string sha,
        out string? repoId)
    {
        sha = string.Empty;
        repoId = null;
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type) ||
                !string.Equals(type.GetString(), "navigate", StringComparison.Ordinal))
            {
                return false;
            }

            sha = root.TryGetProperty("sha", out var shaElement)
                ? shaElement.GetString() ?? string.Empty
                : string.Empty;
            repoId = root.TryGetProperty("repoId", out var repoElement)
                ? repoElement.GetString()
                : null;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReloadRequest(string message)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            return document.RootElement.TryGetProperty("type", out var type) &&
                   string.Equals(type.GetString(), "reload", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private async Task SendParamsAsync(
        WebSocket socket,
        ByteCounter sent,
        CancellationToken ct)
    {
        var render = this.parameters.Render;
        await SendAsync(
            socket,
            new ParamsMessage(
                ProtocolJson.Version,
                "params",
                render.PointSize,
                render.MainPointSize,
                render.ForkPointSize,
                render.PointColor,
                render.MainPointColor,
                render.BranchPalette,
                render.LineColor,
                render.LineOpacity,
                render.MergeLineColor,
                render.MergeLineOpacity,
                render.CameraZ,
                render.ZoomMin,
                render.ZoomMax,
                render.RotateSensitivity,
                render.CoordinateScale,
                render.GlowRadius,
                render.TrailLength,
                render.CardsEnabled,
                render.CardDistance),
            sent,
            ct);
    }

    private static async Task SendGraphAsync(
        WebSocket socket,
        StarGraph graph,
        ByteCounter sent,
        CancellationToken ct,
        bool isFinal)
    {
        await SendAsync(
            socket,
            new SnapshotMessage(
                ProtocolJson.Version, "snapshot", graph.RepoId, graph.Nodes.Length, graph.Edges.Length),
            sent,
            ct);

        var sw = Stopwatch.StartNew();
        var chunkCount = 0;

        if (graph.Nodes.Length == 0)
        {
            await SendAsync(
                socket,
                new ChunkMessage(
                    ProtocolJson.Version, "chunk", graph.RepoId, 0, isFinal,
                    Array.Empty<StarNode>(), Array.Empty<StarEdge>()),
                sent,
                ct);
            chunkCount = 1;
        }
        else
        {
            for (var start = 0; start < graph.Nodes.Length; start += ChunkSize)
            {
                var count = Math.Min(ChunkSize, graph.Nodes.Length - start);
                var nodes = graph.Nodes.Skip(start).Take(count).ToArray();
                var edges = graph.Edges
                    .Where(e => e.A >= start && e.A < start + count)
                    .ToArray();

                await SendAsync(
                    socket,
                    new ChunkMessage(
                        ProtocolJson.Version, "chunk", graph.RepoId, chunkCount,
                        isFinal && start + count >= graph.Nodes.Length, nodes, edges),
                    sent,
                    ct);
                chunkCount++;
            }
        }

        Console.WriteLine($"GRAPH_DONE nodes={graph.Nodes.Length} chunks={chunkCount} ms={sw.ElapsedMilliseconds}");
        Console.Out.Flush();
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
