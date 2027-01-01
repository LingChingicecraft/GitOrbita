using System;

namespace GitOrbita.Desktop.History;

/// <summary>
/// 三个“上限”的集中定义。
///
/// 它们回答三个不同的问题，不能互相推导：
/// - 浏览窗口：流式图 / 轨道图最多加载多少条提交；
/// - 体检窗口：命令判定与 Contents 闭包最多相信最近多少条提交；
/// - 渲染上限：星图一次最多渲染多少个节点。
///
/// 三个值当前都等于 50,000，但语义不同。改其中任何一个，
/// 只应影响它自己的调用方；不要拿浏览窗口当体检窗口，
/// 也不要拿体检窗口当星图渲染上限。
/// </summary>
public static class SharedLimits
{
    /// <summary>流式图 / 轨道图加载的最大提交数。</summary>
    public const int BrowseWindowCommits = 50000;

    /// <summary>命令判定、G/Rec 与 Contents 闭包覆盖的最大提交数。</summary>
    public const int CheckupWindowCommits = 50000;

    /// <summary>星图一次最多渲染的节点数。</summary>
    public const int RenderMaxNodes = 50000;

    /// <summary>命令分类器为了检测截断而多读一条的请求上限。</summary>
    public const int ReadCommitsLimit = CheckupWindowCommits + 1;

    /// <summary>把浏览窗口格式化成界面文案，避免界面写死数字。</summary>
    public static string DescribeBrowseWindow() => BrowseWindowCommits.ToString("N0");

    /// <summary>把体检窗口格式化成界面文案，避免界面写死数字。</summary>
    public static string DescribeCheckupWindow() => CheckupWindowCommits.ToString("N0");

    /// <summary>把渲染上限格式化成界面文案，避免界面写死数字。</summary>
    public static string DescribeRenderMaxNodes() => RenderMaxNodes.ToString("N0");
}
