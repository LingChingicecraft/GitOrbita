using System.Collections.Generic;

namespace GitOrbita.Desktop.Worldline;

public enum CommandParameterKind
{
    Text,
    Select,
    Path,
    Branch,
    Remote,
    RemoteBranch,
    Tag,
}

public sealed record CommandOption(string Value, string? Description = null);

/// <summary>
/// Generic command parameter schema. The builder renders each parameter by kind
/// and the template substitutes <c>{id}</c> placeholders.
/// </summary>
public sealed class CommandParameter
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    public required CommandParameterKind Kind { get; init; }

    public string Placeholder { get; init; } = string.Empty;

    public bool Optional { get; init; }

    public bool Required { get; init; }

    /// <summary>Optional wrapper shown only when the value is non-empty.</summary>
    public string Prefix { get; init; } = string.Empty;

    public string Suffix { get; init; } = string.Empty;

    public IReadOnlyList<CommandOption> Options { get; init; } = [];

    public string Pattern { get; init; } = string.Empty;

    public string PatternError { get; init; } = string.Empty;

    /// <summary>Escape embedded double quotes when substituting into the shell command.</summary>
    public bool EscapeQuotes { get; init; }
}
