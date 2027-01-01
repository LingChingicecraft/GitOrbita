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
/// 已经转换成 F# 世界的 before 快照，并缓存一次分类所需的三个集合。
///
/// 命令面板会针对同一个 before 世界分类几十到几百条命令。
/// - 旧实现每条命令都重新 `ToWorld(before)`，在 50k 世界里这一步约占总时间一半；
/// - 旧实现每条命令也重新计算 before 的 H/G/Rec。
/// 现在由调用方在构造 RepoState 时准备一次，之后所有分类直接复用。
///
/// 同时保存原始 `WorldData` 引用，用于 after 的字段级引用比较：
/// 未改动的字段会共享 before 的数组/字典，因此可以直接复用其 F# 集合。
///
/// 对 C# 不透明：构造函数和值都不公开，C# 只保存引用、传递引用。
/// </summary>
[<Sealed>]
type WorldSnapshot internal
    (data: WorldData,
     world: World,
     reachable: Set<Hash>,
     guarantees: Set<Hash>,
     holdings: Set<Hash>) =

    /// <summary>构造快照时的原始 C# 世界；用于字段引用比较。</summary>
    member internal _.Data = data

    /// <summary>转换后的 F# 世界。</summary>
    member internal _.World = world

    /// <summary>H(before)：refs 可达的提交。</summary>
    member internal _.Reachable = reachable

    /// <summary>G(before)：引用保证的提交 + 内容来源。</summary>
    member internal _.Guarantees = guarantees

    /// <summary>Rec(before)：对象库 + 工作区/index。</summary>
    member internal _.Holdings = holdings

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
    /// 增量转换 after：未改字段按引用比较直接复用 before 的 F# 集合。
    ///
    /// 约定（见 D32）：Clone 采用 copy-on-write，只替换被修改的字段，
    /// 未修改的数组/字典与 before 共享同一个引用。
    /// 因此这里可以用 `ReferenceEquals` 判断字段是否变化；
    /// 如果引用不同，就按普通路径重新转换。
    ///
    /// Refs 很小，总是重新转换；其他大字段（ContentStore、Parents、Contents）
    /// 在多数命令下都不变，是这次优化的主要收益。
    /// </summary>
    static member private ToWorldIncremental(snapshot: WorldSnapshot, after: WorldData) : World =
        let before = snapshot.World
        let beforeData = snapshot.Data

        /// 两个引用相同，就复用 before 中对应的 F# 集合；
        /// 否则把新数组转成集合。
        /// 这条规则只在 copy-on-write 约定成立时安全：
        /// 未修改的字段必须保持和 before 同一个数组/字典引用。
        let reuseSet (current: string[]) (previous: string[]) (cached: Set<Hash>) : Set<Hash> =
            if obj.ReferenceEquals(current, previous) then
                cached
            else
                current |> Set.ofArray

        /// Parents 是字典，引用相同且未修改时复用 before 的 Commits Map。
        /// 50k 提交的 Parents 转换是 ToWorld 的大头之一，命中引用比较时省掉整张 Map。
        let commits =
            if obj.ReferenceEquals(after.Parents, beforeData.Parents) then
                before.Commits
            else
                after.Parents
                |> Seq.map (fun pair -> pair.Key, pair.Value |> Array.toList)
                |> Map.ofSeq

        { ContentStore =
            reuseSet after.ContentStore beforeData.ContentStore before.ContentStore
          Refs =
            after.Refs
            |> Seq.map (fun pair -> pair.Key, pair.Value)
            |> Map.ofSeq
          Commits = commits
          Worktree = reuseSet after.Worktree beforeData.Worktree before.Worktree
          Index = reuseSet after.Index beforeData.Index before.Index
          Stash = reuseSet after.Stash beforeData.Stash before.Stash
          Contents = reuseSet after.Contents beforeData.Contents before.Contents }

    /// <summary>
    /// 把 C# 的 WorldData 转成可复用的 before 快照，并预先算好 H/G/Rec。
    /// 同一仓库状态只应调用一次。
    /// </summary>
    static member Prepare(before: WorldData) : WorldSnapshot =
        let world = CSharpApi.ToWorld(before)
        let reachable = World.reachable world
        let guarantees = World.guaranteedFrom reachable world
        let holdings = World.holdings world
        WorldSnapshot(before, world, reachable, guarantees, holdings)

    /// <summary>
    /// 用准备好的 before 快照分类；只转换 after 中真正变化的字段，
    /// 并复用快照里的 H/G/Rec。
    ///
    /// 调用约定：
    /// - snapshot 必须来自同一仓库状态的 before；
    /// - after 必须由 copy-on-write Clone 产生，未改字段与 before 共享引用；
    /// - 不要在两次分类之间修改 snapshot.Data 指向的数组/字典；
    /// - 如果 after 的某个字段被替换成新数组，ToWorldIncremental 会走完整转换，
    ///   不会错误地复用旧集合。
    /// </summary>
    static member ClassifyPrepared(snapshot: WorldSnapshot, after: WorldData) : ClassificationResult =
        let afterWorld = CSharpApi.ToWorldIncremental(snapshot, after)
        let verdict, guarantees, holdings =
            Classification.classifyPrepared
                snapshot.World
                snapshot.Reachable
                snapshot.Guarantees
                snapshot.Holdings
                afterWorld
        // F# 的判决类型转回协议/UI 使用的字符串；映射与旧入口保持一致。
        let verdictText =
            match verdict with
            | Advance -> "Advance"
            | Rewrite -> "Rewrite"
            | Erase -> "Erase"
        ClassificationResult(verdictText, guarantees, holdings)

    /// <summary>
    /// 旧入口：两边都转换。保留给没有快照的调用方和对照测试。
    /// 它内部走 Prepare + ClassifyPrepared，确保新旧路径共享同一套判定公式。
    /// </summary>
    static member Classify(before: WorldData, after: WorldData) : ClassificationResult =
        let snapshot = CSharpApi.Prepare(before)
        CSharpApi.ClassifyPrepared(snapshot, after)
