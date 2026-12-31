using System;

namespace GitOrbita.Desktop.History;

/// <summary>
/// 提交/节点上限的集中定义。
///
/// 这些值现在都等于 50,000，但语义不同：
/// - 闭包上限决定命令判定覆盖多少历史；
/// - 流式图上限决定加载多少行；
/// - 轨道图上限决定站点数；
/// - 星图上限决定节点数。
///
/// 之所以分开命名，是为了以后可以把“模型上限”和“显示上限”拆开，
/// 而不需要全局搜索数字。
/// </summary>
public static class SharedLimits
{
    /// <summary>模型闭包、命令判定覆盖的最大提交数。</summary>
    public const int MaxClosureCommits = 50000;

    /// <summary>命令分类器为了检测截断而多读一条的请求上限。</summary>
    public const int ReadCommitsLimit = MaxClosureCommits + 1;

    /// <summary>流式图加载的最大行数。</summary>
    public const int MaxGraphRows = 50000;

    /// <summary>轨道图最多保留的站点数。</summary>
    public const int MaxTrackStations = 50000;

    /// <summary>轨道图每条轨道最多保留的站点数。</summary>
    public const int MaxTrackPerTrack = 50000;

    /// <summary>星图最多显示的节点数。</summary>
    public const int MaxStarNodes = 50000;

    /// <summary>把常量格式化成界面文案，避免界面写死数字。</summary>
    public static string DescribeClosure() => MaxClosureCommits.ToString("N0");
}
