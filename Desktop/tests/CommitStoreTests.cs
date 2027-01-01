using System;
using GitOrbita.Desktop.History;
using GitOrbita.Repository;
using GitOrbita.Repository.Session;
using NUnit.Framework;

namespace GitOrbita.Desktop.Tests;

// These tests pin the storage contract rather than the renderer:
//
// 1. Rows are topological (child before parent), and a Loaded edge always has
//    a row number greater than its child's row number.
// 2. A single-parent chain occupies one lane and the projection reconstructs
//    LanesBefore/LanesAfter from checkpoints without stored per-row arrays.
// 3. Missing and Boundary are different facts: a complete window can say the
//    parent object is absent, while a truncated window must say the parent is
//    merely outside the requested window.
// 4. Duplicate ref identities from the snapshot are deduplicated, not thrown.
//
// The fixture builds CommitRecord-shaped inputs directly so the tests do not
// depend on a temporary Git repository or on the GUI. This also keeps the
// contract independent of the loader optimization that will replace the
// current CommitCache source later.
[TestFixture]
public sealed class CommitStoreTests
{
    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string C = "cccccccccccccccccccccccccccccccccccccccc";
    private const string Missing = "dddddddddddddddddddddddddddddddddddddddd";

    [Test]
    public void StoreUsesParentAfterChildOrderAndResolvesLoadedEdges()
    {
        var records = new[]
        {
            Record(A, new[] { B }, "A", "Alice", 3),
            Record(B, new[] { C }, "B", "Bob", 2),
            Record(C, Array.Empty<string>(), "C", "Carol", 1),
        };

        var store = CommitStoreLoader.LoadFromRecords(records, EmptySnapshot(), 10);

        Assert.That(store.Count, Is.EqualTo(3));
        Assert.That(store.State, Is.EqualTo(CommitLoadState.Complete));
        Assert.That(store.HasErrors, Is.False);

        Assert.That(store.TryGetRow(ContentAddress.Parse(A), out var rowA), Is.True);
        Assert.That(store.TryGetRow(ContentAddress.Parse(B), out var rowB), Is.True);
        Assert.That(store.TryGetRow(ContentAddress.Parse(C), out var rowC), Is.True);

        // The graph contract requires child rows before their loaded parents.
        Assert.That(rowA, Is.LessThan(rowB));
        Assert.That(rowB, Is.LessThan(rowC));

        var edgeA = store.Parent(rowA, 0);
        Assert.That(edgeA.State, Is.EqualTo(CommitParentState.Loaded));
        Assert.That(edgeA.Row, Is.EqualTo(rowB));
        Assert.That(edgeA.Oid, Is.EqualTo(ContentAddress.Parse(B)));

        var edgeB = store.Parent(rowB, 0);
        Assert.That(edgeB.State, Is.EqualTo(CommitParentState.Loaded));
        Assert.That(edgeB.Row, Is.EqualTo(rowC));

        Assert.That(store.ParentCount(rowC), Is.Zero);
        Assert.That(store.Subject(rowA), Is.EqualTo("A"));
        Assert.That(store.AuthorName(rowA), Is.EqualTo("Alice"));
        Assert.That(store.AuthorTimestamp(rowA).Seconds, Is.EqualTo(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(8))
                .AddDays(3)
                .ToUnixTimeSeconds()));
    }

    [Test]
    public void ProjectionKeepsOneLaneForASingleParentChain()
    {
        var records = new[]
        {
            Record(A, new[] { B }, "A", "Alice", 3),
            Record(B, new[] { C }, "B", "Bob", 2),
            Record(C, Array.Empty<string>(), "C", "Carol", 1),
        };

        var store = CommitStoreLoader.LoadFromRecords(records, EmptySnapshot(), 10);
        var projection = GraphProjection.Build(store);
        Assert.That(projection.MaxLanes, Is.EqualTo(1));

        Assert.That(store.TryGetRow(ContentAddress.Parse(A), out var rowA), Is.True);
        Assert.That(store.TryGetRow(ContentAddress.Parse(B), out var rowB), Is.True);

        var stateA = projection.GetLaneState(rowA);
        Assert.That(stateA.Lane, Is.EqualTo(0));
        Assert.That(stateA.LanesBefore, Has.Length.EqualTo(1));
        Assert.That(stateA.LanesBefore[0], Is.Null);
        Assert.That(stateA.LanesAfter[0], Is.Not.Null);
        Assert.That(stateA.LanesAfter[0].GetValueOrDefault(), Is.EqualTo(ContentAddress.Parse(B)));

        var stateB = projection.GetLaneState(rowB);
        Assert.That(stateB.LanesBefore, Has.Length.EqualTo(1));
        Assert.That(stateB.LanesBefore[0].GetValueOrDefault(), Is.EqualTo(ContentAddress.Parse(B)));
        Assert.That(stateB.LanesAfter[0].GetValueOrDefault(), Is.EqualTo(ContentAddress.Parse(C)));
    }

    [Test]
    public void MissingAndBoundaryParentsAreKeptSeparate()
    {
        var records = new[]
        {
            Record(A, new[] { Missing }, "A", "Alice", 1),
        };

        var complete = CommitStoreLoader.LoadFromRecords(records, EmptySnapshot(), 10);
        Assert.That(complete.State, Is.EqualTo(CommitLoadState.Complete));
        Assert.That(complete.Parent(0, 0).State, Is.EqualTo(CommitParentState.Missing));

        // A window stop turns the same outside parent edge into Boundary.
        var truncated = CommitStoreLoader.LoadFromRecords(records, EmptySnapshot(), 1);
        Assert.That(truncated.State, Is.EqualTo(CommitLoadState.Truncated));
        Assert.That(truncated.Parent(0, 0).State, Is.EqualTo(CommitParentState.Boundary));
    }

    [Test]
    public void DuplicateRefNamesAreDeduplicatedInsteadOfThrowing()
    {
        var snapshot = new RepoSnapshot(
            "main",
            A,
            new[]
            {
                new RefInfo("main", A),   // represented by the HEAD label
                new RefInfo("feature", A),
                new RefInfo("feature", A), // R-14 duplicate
            },
            new[] { new RefInfo("origin/main", A) },
            new[] { new RefInfo("v1", A) },
            Array.Empty<RemoteRefInfo>());

        var store = CommitStoreLoader.LoadFromRecords(
            new[] { Record(A, Array.Empty<string>(), "A", "Alice", 1) },
            snapshot,
            10);

        var refs = store.Refs(0);
        Assert.That(refs.Count, Is.EqualTo(4));
        Assert.That(refs[0], Is.EqualTo(new CommitRefEntry(CommitRefKind.Head, "main")));
        Assert.That(refs[1], Is.EqualTo(new CommitRefEntry(CommitRefKind.LocalBranch, "feature")));
        Assert.That(refs[2], Is.EqualTo(new CommitRefEntry(CommitRefKind.RemoteBranch, "origin/main")));
        Assert.That(refs[3], Is.EqualTo(new CommitRefEntry(CommitRefKind.Tag, "v1")));
    }

    private static CommitRecord Record(
        string sha,
        string[] parents,
        string subject,
        string author,
        int dayOffset)
    {
        var date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(8))
            .AddDays(dayOffset);
        var signature = new Signature(author, author.ToLowerInvariant() + "@example.com", date);
        return new CommitRecord(
            sha,
            parents,
            new string('0', 40),
            signature,
            signature,
            subject,
            "body");
    }

    private static RepoSnapshot EmptySnapshot() =>
        new(
            null,
            null,
            Array.Empty<RefInfo>(),
            Array.Empty<RefInfo>(),
            Array.Empty<RefInfo>(),
            Array.Empty<RemoteRefInfo>());
}
