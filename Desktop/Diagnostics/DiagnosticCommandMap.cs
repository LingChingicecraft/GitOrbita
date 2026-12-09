using System;
using System.Collections.Generic;

namespace GitOrbita.Desktop.Diagnostics;

/// <summary>Maps a diagnostic rule to the command definitions it suggests.</summary>
public static class DiagnosticCommandMap
{
    public static IReadOnlyList<string> ForRule(string rule) => rule switch
    {
        "dirty-worktree" => new[] { "status", "add", "commit", "restore" },
        "untracked-files" => new[] { "status", "add", "clean" },
        "tracking-out-of-sync" => new[] { "fetch", "pull", "push" },
        "remote-only-branch" => new[] { "fetch" },
        "tracking-only-branch" => new[] { "push" },
        "remote-ref-added" => new[] { "fetch" },
        "remote-ref-removed" => new[] { "fetch" },
        "remote-ref-changed" => new[] { "fetch" },
        _ => Array.Empty<string>(),
    };
}
