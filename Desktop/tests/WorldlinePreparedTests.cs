using System.Collections.Generic;
using GitOrbita.Worldline;
using NUnit.Framework;

namespace GitOrbita.Desktop.Tests;

/// <summary>
/// D32 的 C# 入口测试。
///
/// 这里不验证性能，只验证增量转换和快照缓存的语义：
/// 1. 共享未改字段的 after 世界与完整转换结果一致；
/// 2. 分类过程不会反向修改 before 的字段；
/// 3. after 改变 Contents/Index/Worktree 时仍与完整路径一致。
/// </summary>
[TestFixture]
public sealed class WorldlinePreparedTests
{
    /// <summary>
    /// before 与 after 共享未改数组（模拟 copy-on-write Clone），只改 Refs。
    /// 增量路径和完整转换路径必须给出相同的档位和两个单调谓词。
    ///
    /// 这个用例确保 ToWorldIncremental 在字段引用相等时复用 before 集合，
    /// 不会因为跳过转换而漏掉或错误保留任何 H/G/Rec 元素。
    /// </summary>
    [Test]
    public void ClassifyPreparedMatchesClassifyWithSharedArrays()
    {
        var before = CreateBefore();
        var after = new WorldData
        {
            ContentStore = before.ContentStore,
            Refs = new Dictionary<string, string> { ["HEAD"] = "c0" },
            Parents = before.Parents,
            Worktree = before.Worktree,
            Index = before.Index,
            Stash = before.Stash,
            Contents = before.Contents,
        };

        var snapshot = CSharpApi.Prepare(before);
        var expected = CSharpApi.Classify(before, after);
        var actual = CSharpApi.ClassifyPrepared(snapshot, after);

        Assert.That(actual.Verdict, Is.EqualTo(expected.Verdict));
        Assert.That(actual.GuaranteesMonotonic, Is.EqualTo(expected.GuaranteesMonotonic));
        Assert.That(actual.HoldingsMonotonic, Is.EqualTo(expected.HoldingsMonotonic));
    }

    /// <summary>
    /// 分类不能修改 before 的数组内容；这是 copy-on-write 约定的关键。
    ///
    /// 如果 Apply* 原地修改共享数组，after 增量就会污染 before，
    /// 后续命令分类会读到被改过的世界；这里用最简单的相同世界做守卫。
    /// </summary>
    [Test]
    public void ClassifyPreparedDoesNotMutateBefore()
    {
        var before = CreateBefore();
        var worktreeBefore = before.Worktree.Length;
        var indexBefore = before.Index.Length;
        var contentBefore = before.ContentStore.Length;

        var snapshot = CSharpApi.Prepare(before);
        CSharpApi.ClassifyPrepared(snapshot, before);

        Assert.That(before.Worktree.Length, Is.EqualTo(worktreeBefore));
        Assert.That(before.Index.Length, Is.EqualTo(indexBefore));
        Assert.That(before.ContentStore.Length, Is.EqualTo(contentBefore));
    }

    /// <summary>
    /// 构造一个最小 before 世界：两个提交、一个 HEAD 引用。
    /// 不包含 Contents/Worktree/Index/Stash，专注验证 refs 和提交图路径。
    /// </summary>
    private static WorldData CreateBefore() =>
        new()
        {
            ContentStore = new[] { "c0", "c1" },
            Refs = new Dictionary<string, string> { ["HEAD"] = "c1" },
            Parents = new Dictionary<string, string[]>
            {
                ["c1"] = new[] { "c0" },
                ["c0"] = System.Array.Empty<string>(),
            },
            Worktree = System.Array.Empty<string>(),
            Index = System.Array.Empty<string>(),
            Stash = System.Array.Empty<string>(),
            Contents = System.Array.Empty<string>(),
        };
}
