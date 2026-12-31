using System.Text.Encodings.Web;
using System.Text.Json;

namespace GitOrbita.Protocol;

/// <summary>Star-map node. Field list follows D16 / V2 §11.7.</summary>
public sealed record StarNode(
    string Sha,
    int Index,
    float X,
    float Y,
    float Z,
    int ColorKey,
    float Size,
    int ParentCount,
    string Message,
    string AuthorName,
    string AuthorEmail,
    string AuthorTime,
    string CommitTime,
    int FileCount,
    int Additions,
    int Deletions);

/// <summary>Edge: <paramref name="A"/> = child index, <paramref name="B"/> = parent index.</summary>
/// <summary>Kind: 0 = 同一分支的父子边；1 = 分叉边；2 = 合并边。</summary>
public sealed record StarEdge(int A, int B, int Kind);

public sealed record SchemaMessage(int V, string Type, int SchemaVersion, string[] Fields);

/// <summary>星图渲染参数（来自 starmap.json 的 render 段）。</summary>
public sealed record ParamsMessage(
    int V,
    string Type,
    double PointSize,
    double MainPointSize,
    double ForkPointSize,
    string PointColor,
    string MainPointColor,
    string[] BranchPalette,
    string LineColor,
    double LineOpacity,
    string MergeLineColor,
    double MergeLineOpacity,
    double CameraZ,
    double ZoomMin,
    double ZoomMax,
    double RotateSensitivity,
    double CoordinateScale,
    double GlowRadius,
    double TrailLength,
    bool CardsEnabled,
    double CardDistance);

public sealed record SnapshotMessage(int V, string Type, string RepoId, int TotalNodes, int TotalEdges);

public sealed record ChunkMessage(
    int V,
    string Type,
    string RepoId,
    int ChunkId,
    bool Last,
    StarNode[] Nodes,
    StarEdge[] Edges);

public static class ProtocolJson
{
    /// <summary>Protocol version. Bumped on breaking changes; peers reject mismatches.</summary>
    public const int Version = 4;

    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly string[] NodeFields =
    [
        "sha", "index", "x", "y", "z", "colorKey", "size", "parentCount",
        "message", "authorName", "authorEmail", "authorTime", "commitTime",
        "fileCount", "additions", "deletions",
    ];
}
