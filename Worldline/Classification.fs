namespace GitOrbita.Worldline

/// <summary>
/// The two independent monotonic predicates and the three-way classification.
/// </summary>
[<RequireQualifiedAccess>]
module Classification =
    /// <summary>G(W) is a subset of G(W').</summary>
    let guaranteesMonotonic (before: World) (after: World) : bool =
        Set.isSubset (World.guaranteed before) (World.guaranteed after)

    /// <summary>Rec(W) is a subset of Rec(W').</summary>
    let holdingsMonotonic (before: World) (after: World) : bool =
        Set.isSubset (World.holdings before) (World.holdings after)

    /// <summary>
    /// 用调用方缓存的 before 集合完成分类。
    ///
    /// 这是 D32 的增量入口：
    /// - before 的 H/G/Rec 由 WorldSnapshot 只算一次；
    /// - after 的 H 在 refs 未变时直接复用；
    /// - after 的 G/Rec 在对应 F# 集合按引用相等时直接复用；
    /// - 其余情况才真正构造 after 的集合。
    ///
    /// 所有复用都依赖 F# Set/Map 的不可变性，以及 after 世界对未改字段
    /// 共享 before 引用（copy-on-write Clone）的约定。
    /// </summary>
    let classifyPrepared
        (before: World)
        (beforeReachable: Set<Hash>)
        (beforeGuarantees: Set<Hash>)
        (beforeHoldings: Set<Hash>)
        (after: World) : Verdict * bool * bool =
        // refs 相同意味着提交图的可达集合相同，直接复用 before 的 H。
        // 这是 D32 的第二个复用点：多分支仓库里大多数命令不改 refs。
        let afterReachable =
            if before.Refs = after.Refs then
                beforeReachable
            else
                World.reachable after

        // G(after) 只有在 H 与所有内容来源都没变时才复用 beforeG；
        // 否则用增量后的字段重新求并集。
        // 这里的 ReferenceEquals 依赖 F# Set 不可变 + C# 侧共享未改数组。
        let afterGuarantees =
            if obj.ReferenceEquals(afterReachable, beforeReachable) &&
               obj.ReferenceEquals(after.Contents, before.Contents) &&
               obj.ReferenceEquals(after.Worktree, before.Worktree) &&
               obj.ReferenceEquals(after.Index, before.Index) &&
               obj.ReferenceEquals(after.Stash, before.Stash) then
                beforeGuarantees
            else
                World.guaranteedFrom afterReachable after

        // Rec(after) 只看对象库、工作区和索引；三者都没变时直接复用。
        let afterHoldings =
            if obj.ReferenceEquals(after.ContentStore, before.ContentStore) &&
               obj.ReferenceEquals(after.Worktree, before.Worktree) &&
               obj.ReferenceEquals(after.Index, before.Index) then
                beforeHoldings
            else
                World.holdings after

        // 复用同一个集合对象时，包含关系恒为真，不必再比较。
        // 这一步把集合比较从 O(n) 降到引用比较。
        let guarantees =
            if obj.ReferenceEquals(beforeGuarantees, afterGuarantees) then
                true
            else
                Set.isSubset beforeGuarantees afterGuarantees

        let holdings =
            if obj.ReferenceEquals(beforeHoldings, afterHoldings) then
                true
            else
                Set.isSubset beforeHoldings afterHoldings

        // 档位公式不变：先问 Rec，再问 G。
        let verdict =
            if not holdings then
                Erase
            elif not guarantees then
                Rewrite
            else
                Advance

        verdict, guarantees, holdings

    /// <summary>
    /// 一次算完 G(before)、G(after)、Rec(before)、Rec(after)，返回：
    /// (档位, G 单调, Rec 单调)。
    ///
    /// 旧路径是 `guaranteesMonotonic` + `holdingsMonotonic` + `classify`，
    /// 而 `classify` 内部又各算一遍两个谓词，等于一次分类里 G/Rec 算了多遍。
    /// 这里把它们合并，所有调用方共用同一份计算结果。
    ///
    /// 另外利用一个恒等式：refs 没有变化时，H(after) 必然等于 H(before)，
    /// 因此不需要重新遍历提交图。比较 refs 比遍历 5 万提交便宜得多。
    /// 注意只能比较 `Refs`，不能比较整个 World——`Commits` 可能新增
    /// commit/amend/merge 节点，但 refs 没变时 H 仍然不变。
    /// </summary>
    let classifyDetailed (before: World) (after: World) : Verdict * bool * bool =
        // before 的三个集合先算一次；没有快照的普通调用也走同一套增量逻辑。
        let beforeReachable = World.reachable before
        let beforeGuarantees = World.guaranteedFrom beforeReachable before
        let beforeHoldings = World.holdings before
        classifyPrepared before beforeReachable beforeGuarantees beforeHoldings after

    /// <summary>
    /// Adv = Gmon ∧ RecMon; Rw = ¬Gmon ∧ RecMon; Er = ¬RecMon.
    /// </summary>
    let classify (before: World) (after: World) : Verdict =
        let verdict, _, _ = classifyDetailed before after
        verdict
