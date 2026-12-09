using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Desktop.Diagnostics;
using GitOrbita.Repository.Structures;
using Repo = GitOrbita.Repository.Repository;

namespace GitOrbita.Desktop.Remote;

public enum RemoteProbeFailure
{
    None,
    GitMissing,
    ProtocolRejected,
    Unauthenticated,
    NotFoundOrPrivate,
    Network,
    Timeout,
    Canceled,
    LimitExceeded,
    Unknown,
}

public sealed record RemoteProbeRef(string Name, string Address);

public sealed record RemoteProbeSymref(string Name, string Target);

public sealed class RemoteProbeResult
{
    public required DiagnosticApplicability Applicability { get; init; }

    public required RemoteProbeFailure Failure { get; init; }

    public required IReadOnlyList<RemoteProbeRef> Refs { get; init; }

    public required IReadOnlyList<RemoteProbeSymref> SymbolicRefs { get; init; }

    public TimeSpan Duration { get; init; }

    public int? ExitCode { get; init; }

    public string? Message { get; init; }

    public string? RemoteUrl { get; set; }

    public bool Succeeded => this.Failure == RemoteProbeFailure.None;
}

public interface IRemoteProbe
{
    Task<RemoteProbeResult> ProbeAsync(
        string repositoryPath,
        string remoteName,
        bool allowCredential,
        CancellationToken ct);
}

/// <summary>
/// 唯一的外联实现：受 D19 约束的只读 `git ls-remote`。
/// 只读 refs，不 fetch、不写 refs、不写系统目录。
/// </summary>
public sealed class GitLsRemoteProbe : IRemoteProbe
{
    private const int MaxRefs = 100_000;
    private const int MaxStdoutBytes = 32 * 1024 * 1024;
    private const int MaxStderrBytes = 256 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    public async Task<RemoteProbeResult> ProbeAsync(
        string repositoryPath,
        string remoteName,
        bool allowCredential,
        CancellationToken ct)
    {
        var started = Stopwatch.StartNew();

        string? remoteUrl;
        try
        {
            using var repository = await Repo.Factory.OpenStructureAsync(repositoryPath);
            remoteUrl = repository.RemoteUrls.Keys.Contains(remoteName)
                ? repository.RemoteUrls[remoteName]
                : null;
        }
        catch (Exception ex)
        {
            return Failure(
                DiagnosticApplicability.Error,
                RemoteProbeFailure.Unknown,
                started,
                null,
                $"无法读取仓库配置：{ex.GetType().Name}: {ex.Message}");
        }

        if (string.IsNullOrEmpty(remoteUrl))
        {
            return Failure(
                DiagnosticApplicability.NotApplicable,
                RemoteProbeFailure.None,
                started,
                null,
                $"仓库未配置远端：{remoteName}");
        }

        var paths = RemotePaths.Ensure();
        var arguments = BuildArguments(remoteUrl, allowCredential);

        var psi = new ProcessStartInfo
        {
            FileName = "git",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = repositoryPath,
        };

        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = paths.EmptyConfigPath;
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_ALLOW_PROTOCOL"] = "https:ssh:file";
        psi.Environment["GIT_SSH_COMMAND"] =
            $"ssh -o UserKnownHostsFile=\"{paths.KnownHostsPath}\" -o StrictHostKeyChecking=accept-new";

        Process? process = null;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return Failure(
                DiagnosticApplicability.Error,
                RemoteProbeFailure.GitMissing,
                started,
                null,
                $"无法启动 git：{ex.GetType().Name}: {ex.Message}");
        }

        if (process is null)
        {
            return Failure(
                DiagnosticApplicability.Error,
                RemoteProbeFailure.GitMissing,
                started,
                null,
                "无法启动 git 进程。");
        }

        using (process)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DefaultTimeout);

            var stdoutTask = ReadCappedAsync(process.StandardOutput, MaxStdoutBytes);
            var stderrTask = ReadCappedAsync(process.StandardError, MaxStderrBytes);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);

                if (ct.IsCancellationRequested)
                {
                    return Failure(
                        DiagnosticApplicability.Unknown,
                        RemoteProbeFailure.Canceled,
                        started,
                        null,
                        "探测已取消。");
                }

                return Failure(
                    DiagnosticApplicability.Unknown,
                    RemoteProbeFailure.Timeout,
                    started,
                    null,
                    $"探测超时（{DefaultTimeout.TotalSeconds:0} 秒）。");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (stdout.Overflow)
            {
                ReturnOrKill(process);
                return Failure(
                    DiagnosticApplicability.Error,
                    RemoteProbeFailure.LimitExceeded,
                    started,
                    process.ExitCode,
                    $"远端 refs 输出超过上限（{MaxStdoutBytes / (1024 * 1024)} MiB）。");
            }

            if (process.ExitCode != 0)
            {
                var failure = Classify(stderr.Text);
                return Failure(
                    failure.Applicability,
                    failure.Kind,
                    started,
                    process.ExitCode,
                    failure.Message ?? Sanitize(stderr.Text, remoteUrl));
            }

            var (refs, symrefs) = Parse(stdout.Text);
            if (refs.Count >= MaxRefs)
            {
                return Failure(
                    DiagnosticApplicability.Error,
                    RemoteProbeFailure.LimitExceeded,
                    started,
                    process.ExitCode,
                    $"远端 ref 数超过上限（{MaxRefs:N0}）。");
            }

            return new RemoteProbeResult
            {
                Applicability = DiagnosticApplicability.Applicable,
                Failure = RemoteProbeFailure.None,
                Refs = refs,
                SymbolicRefs = symrefs,
                Duration = started.Elapsed,
                ExitCode = process.ExitCode,
                Message = $"读取 {refs.Count} 个 ref。",
                RemoteUrl = remoteUrl,
            };
        }
    }

    private static List<string> BuildArguments(string remoteUrl, bool allowCredential)
    {
        var arguments = new List<string>
        {
            "-c", "protocol.allow=never",
            "-c", "protocol.https.allow=always",
            "-c", "protocol.ssh.allow=always",
            "-c", "protocol.file.allow=always",
            "-c", "protocol.ext.allow=never",
            "-c", "core.sshCommand=",
            "-c", "core.fsmonitor=",
            "-c", "core.hooksPath=",
            "-c", "http.proxy=",
        };

        // 默认匿名：清空 credential helper。仅显式重试时临时放开（D19.8）。
        if (!allowCredential)
        {
            arguments.Add("-c");
            arguments.Add("credential.helper=");
        }

        arguments.Add("ls-remote");
        arguments.Add("--symref");
        arguments.Add(remoteUrl);
        return arguments;
    }

    private static (IReadOnlyList<RemoteProbeRef> Refs, IReadOnlyList<RemoteProbeSymref> Symrefs) Parse(
        string stdout)
    {
        var refs = new List<RemoteProbeRef>();
        var symrefs = new List<RemoteProbeSymref>();

        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("ref: ", StringComparison.Ordinal))
            {
                var rest = trimmed[5..];
                var tab = rest.IndexOf('\t');
                if (tab > 0)
                {
                    symrefs.Add(new RemoteProbeSymref(rest[(tab + 1)..], rest[..tab]));
                }

                continue;
            }

            var separator = trimmed.IndexOf('\t');
            if (separator <= 0)
            {
                continue;
            }

            refs.Add(new RemoteProbeRef(trimmed[(separator + 1)..], trimmed[..separator]));
            if (refs.Count >= MaxRefs)
            {
                break;
            }
        }

        return (refs, symrefs);
    }

    private static (DiagnosticApplicability Applicability, RemoteProbeFailure Kind, string? Message)
        Classify(string stderr)
    {
        var text = stderr.ToLowerInvariant();

        if (text.Contains("not allowed", StringComparison.Ordinal) ||
            text.Contains("protocol 'ext'", StringComparison.Ordinal) ||
            text.Contains("transport 'ext'", StringComparison.Ordinal) ||
            text.Contains("disallowed protocol", StringComparison.Ordinal))
        {
            return (DiagnosticApplicability.Error, RemoteProbeFailure.ProtocolRejected,
                "远端协议被策略拒绝（仅允许 https / ssh / file）。");
        }

        if (text.Contains("authentication failed", StringComparison.Ordinal) ||
            text.Contains("could not read username", StringComparison.Ordinal) ||
            text.Contains("terminal prompts disabled", StringComparison.Ordinal) ||
            text.Contains("http 401", StringComparison.Ordinal) ||
            text.Contains("http 403", StringComparison.Ordinal) ||
            text.Contains("returned error: 401", StringComparison.Ordinal) ||
            text.Contains("returned error: 403", StringComparison.Ordinal))
        {
            return (DiagnosticApplicability.NotApplicable, RemoteProbeFailure.Unauthenticated,
                "该远端需要认证；默认匿名读取未成功。");
        }

        if (text.Contains("repository not found", StringComparison.Ordinal) ||
            text.Contains("http 404", StringComparison.Ordinal) ||
            text.Contains("returned error: 404", StringComparison.Ordinal) ||
            text.Contains("not found", StringComparison.Ordinal))
        {
            return (DiagnosticApplicability.Unknown, RemoteProbeFailure.NotFoundOrPrivate,
                "无法匿名读取：可能不存在，也可能是私有仓库（服务器不区分）。");
        }

        if (text.Contains("could not resolve host", StringComparison.Ordinal) ||
            text.Contains("unable to access", StringComparison.Ordinal) ||
            text.Contains("failed to connect", StringComparison.Ordinal) ||
            text.Contains("connection timed out", StringComparison.Ordinal) ||
            text.Contains("connection refused", StringComparison.Ordinal) ||
            text.Contains("network is unreachable", StringComparison.Ordinal))
        {
            return (DiagnosticApplicability.NotApplicable, RemoteProbeFailure.Network,
                "无法连接远端。");
        }

        return (DiagnosticApplicability.Unknown, RemoteProbeFailure.Unknown, null);
    }

    private static RemoteProbeResult Failure(
        DiagnosticApplicability applicability,
        RemoteProbeFailure failure,
        Stopwatch started,
        int? exitCode,
        string message,
        string? remoteUrl = null) => new()
    {
        RemoteUrl = remoteUrl,
        Applicability = applicability,
        Failure = failure,
        Refs = Array.Empty<RemoteProbeRef>(),
        SymbolicRefs = Array.Empty<RemoteProbeSymref>(),
        Duration = started.Elapsed,
        ExitCode = exitCode,
        Message = message,
    };

    private static string Sanitize(string text, string remoteUrl)
    {
        var sanitized = text.Trim();
        if (sanitized.Length > 800)
        {
            sanitized = sanitized[..800] + "…";
        }

        return RedactUrl(sanitized, remoteUrl);
    }

    private static string RedactUrl(string text, string remoteUrl)
    {
        try
        {
            var uri = new Uri(remoteUrl);
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                return text.Replace(uri.UserInfo + "@", "***@", StringComparison.Ordinal);
            }
        }
        catch
        {
            // 非标准 URL（scp 风格）不处理。
        }

        return text;
    }

    private static void ReturnOrKill(Process process)
    {
        if (!process.HasExited)
        {
            TryKill(process);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch
        {
            // 进程可能已退出。
        }
    }

    private static async Task<CappedText> ReadCappedAsync(StreamReader reader, int limit)
    {
        var builder = new StringBuilder();
        var buffer = new char[8192];
        var total = 0;

        while (true)
        {
            var read = await reader.ReadAsync(buffer);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total <= limit)
            {
                builder.Append(buffer, 0, read);
                continue;
            }

            return new CappedText(builder.ToString(), true);
        }

        return new CappedText(builder.ToString(), false);
    }

    private sealed record CappedText(string Text, bool Overflow);

    private sealed class RemotePaths
    {
        public required string EmptyConfigPath { get; init; }

        public required string KnownHostsPath { get; init; }

        public static RemotePaths Ensure()
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GitOrbita",
                "remote");
            Directory.CreateDirectory(root);

            var emptyConfig = Path.Combine(root, "empty.gitconfig");
            if (!File.Exists(emptyConfig))
            {
                File.WriteAllText(emptyConfig, string.Empty);
            }

            return new RemotePaths
            {
                EmptyConfigPath = emptyConfig,
                KnownHostsPath = Path.Combine(root, "known_hosts"),
            };
        }
    }
}
