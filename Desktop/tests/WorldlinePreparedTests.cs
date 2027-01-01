using System.Collections.Generic;
using GitOrbita.Worldline;
using NUnit.Framework;

namespace GitOrbita.Desktop.Tests;

[TestFixture]
public sealed class WorldlinePreparedTests
{
    /// <summary>
    /// before 与 after 共享未改数组（模拟 copy-on-write Clone），只改 Refs。
    /// 增量路径和完整转换路径必须给出相同的档位和两个单调谓词。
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
