////////////////////////////////////////////////////////////////////////////
//
// GitReader - Lightweight Git local repository traversal library.
// Copyright (c) Kouji Matsui (@kozy_kekyo, @kekyo@mi.kekyo.net)
//
// Licensed under Apache-v2: https://opensource.org/licenses/Apache-2.0
//
////////////////////////////////////////////////////////////////////////////

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GitOrbita.Repository;

internal static class TestUtilities
{
    public static Task WriteAllTextAsync(string path, string? contents, CancellationToken ct = default)
    {
#if NETFRAMEWORK
        return Task.Run(() => File.WriteAllText(path, contents), ct);
#else
        return File.WriteAllTextAsync(path, contents, ct);
#endif
    }
    
    public static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        // Git for Windows marks loose object files read-only (0444); recursive delete throws.
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch
                {
                    // best effort
                }
            }
        }
        catch
        {
            // best effort
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, true);
                return;
            }
            catch (Exception) when (attempt < 20)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(100);
            }
            catch (Exception)
            {
                // Known upstream leak: a pack stream borrowed from FileStreamCache at
                // disposal time is not closed (cache.Dispose only drains the LRU list).
                // Recorded as a deviation in GitOrbita开发记录.md (R-24 candidate).
                return;
            }
        }
    }
    public static Task RunGitCommandAsync(string workingDirectory, string arguments) =>
        RunGitCommandWithOutputAsync(workingDirectory, arguments);

    public static async Task<string> RunGitCommandWithOutputAsync(string workingDirectory, string arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
#if NETFRAMEWORK
        await Task.Run(() => process.WaitForExit());
#else
        await process.WaitForExitAsync();
#endif
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Git command failed: git {arguments}\nError: {error}");
        }

        return output;
    }
}
