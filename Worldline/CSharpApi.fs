namespace GitOrbita.Worldline

open System.Collections.Generic

/// <summary>
/// C#-friendly snapshot of a world state. The F# core stays hidden behind this DTO.
/// </summary>
type WorldData() =
    member val ContentStore: string[] = [||] with get, set
    member val Refs: IDictionary<string, string> = Dictionary<string, string>() with get, set
    member val Parents: IDictionary<string, string[]> = Dictionary<string, string[]>() with get, set
    member val Worktree: string[] = [||] with get, set
    member val Index: string[] = [||] with get, set
    member val Stash: string[] = [||] with get, set
    member val Contents: string[] = [||] with get, set

/// <summary>Result exposed to C#.</summary>
type ClassificationResult(verdict: string, guaranteesMonotonic: bool, holdingsMonotonic: bool) =
    member _.Verdict = verdict
    member _.GuaranteesMonotonic = guaranteesMonotonic
    member _.HoldingsMonotonic = holdingsMonotonic

/// <summary>
/// 已经转换成 F# 世界的 before 快照。
///
/// 命令面板会针对同一个 before 世界分类几十到几百条命令。
/// 旧实现每条命令都重新 `ToWorld(before)`，在 50k 世界里这一步约占总时间一半。
/// 现在由调用方在构造 RepoState 时准备一次，之后所有分类复用。
///
/// 对 C# 不透明：构造函数和值都不公开，C# 只保存引用、传递引用。
/// </summary>
[<Sealed>]
type WorldSnapshot internal (world: World) =
    member internal _.Value = world

[<AbstractClass; Sealed>]
type CSharpApi =
    static member private ToWorld(data: WorldData) : World =
        { ContentStore = data.ContentStore |> Set.ofArray
          Refs =
            data.Refs
            |> Seq.map (fun pair -> pair.Key, pair.Value)
            |> Map.ofSeq
          Commits =
            data.Parents
            |> Seq.map (fun pair -> pair.Key, pair.Value |> Array.toList)
            |> Map.ofSeq
          Worktree = data.Worktree |> Set.ofArray
          Index = data.Index |> Set.ofArray
          Stash = data.Stash |> Set.ofArray
          Contents = data.Contents |> Set.ofArray }

    /// <summary>
    /// 把 C# 的 WorldData 转成可复用的 before 快照。
    /// 同一仓库状态只应调用一次。
    /// </summary>
    static member Prepare(before: WorldData) : WorldSnapshot =
        WorldSnapshot(CSharpApi.ToWorld(before))

    /// <summary>
    /// 用准备好的 before 快照分类；只转换 after。
    /// </summary>
    static member ClassifyPrepared(snapshot: WorldSnapshot, after: WorldData) : ClassificationResult =
        let afterWorld = CSharpApi.ToWorld(after)
        let verdict, guarantees, holdings =
            Classification.classifyDetailed snapshot.Value afterWorld
        let verdictText =
            match verdict with
            | Advance -> "Advance"
            | Rewrite -> "Rewrite"
            | Erase -> "Erase"
        ClassificationResult(verdictText, guarantees, holdings)

    /// <summary>
    /// 旧入口：两边都转换。保留给没有快照的调用方和对照测试。
    /// </summary>
    static member Classify(before: WorldData, after: WorldData) : ClassificationResult =
        let beforeWorld = CSharpApi.ToWorld(before)
        let afterWorld = CSharpApi.ToWorld(after)
        let verdict, guarantees, holdings =
            Classification.classifyDetailed beforeWorld afterWorld
        let verdictText =
            match verdict with
            | Advance -> "Advance"
            | Rewrite -> "Rewrite"
            | Erase -> "Erase"
        ClassificationResult(verdictText, guarantees, holdings)
