using System.Collections.Generic;

namespace GitOrbita.Desktop.Diagnostics;

/// <summary>
/// 诊断列表的一行：Finding + 所属仓库路径，供“跳转提交 / 跳转文件”按钮使用。
/// </summary>
public sealed class FindingItem
{
    public FindingItem(DiagnosticFinding finding, string repositoryPath)
    {
        this.Finding = finding;
        this.RepositoryPath = repositoryPath;
    }

    public DiagnosticFinding Finding { get; }

    public string RepositoryPath { get; }

    public bool HasCommit => !string.IsNullOrEmpty(this.Finding.CommitSha);

    public bool HasPath => !string.IsNullOrEmpty(this.Finding.Path);

    public IReadOnlyList<string> CommandIds => DiagnosticCommandMap.ForRule(this.Finding.Rule);

    public bool HasCommands => this.CommandIds.Count > 0;

    public string Display =>
        $"{(this.Finding.Severity == DiagnosticSeverity.Warning ? "[警告]" : "[提示]")} " +
        $"{this.Finding.Title} · {this.Finding.Detail}";

    public override string ToString() => this.Display;
}
