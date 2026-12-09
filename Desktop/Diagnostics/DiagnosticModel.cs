using System;
using System.Collections.Generic;
using System.Linq;

namespace GitOrbita.Desktop.Diagnostics;

public enum DiagnosticApplicability
{
    Applicable,
    NotApplicable,
    Unknown,
    Error,
}

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error,
}

public sealed class DiagnosticFinding
{
    public required DiagnosticSeverity Severity { get; init; }

    public required string Rule { get; init; }

    public required string Title { get; init; }

    public required string Detail { get; init; }

    public string? CommitSha { get; init; }

    public string? RelatedSha { get; init; }

    public string? Path { get; init; }
}

public sealed class DiagnosticResult
{
    public required DiagnosticApplicability Applicability { get; init; }

    public string? ApplicabilityReason { get; init; }

    public required IReadOnlyList<DiagnosticFinding> Findings { get; init; }

    public int ScannedCommits { get; init; }

    public string ScopeDescription { get; init; } = string.Empty;

    public int Warnings => this.Findings.Count(f => f.Severity == DiagnosticSeverity.Warning);

    public int Infos => this.Findings.Count(f => f.Severity == DiagnosticSeverity.Info);

    public string ApplicabilityText => this.Applicability switch
    {
        DiagnosticApplicability.Applicable => "适用",
        DiagnosticApplicability.NotApplicable => "不适用",
        DiagnosticApplicability.Unknown => "未知",
        _ => "错误",
    };
}
