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
        // before 的可达提交；after 在 refs 相同的情况下直接复用。
        let beforeReachable = World.reachable before
        let afterReachable =
            if before.Refs = after.Refs then
                beforeReachable
            else
                World.reachable after

        // G 与 Rec 都只从已算好的 H 派生，不再重复遍历。
        let beforeG = World.guaranteedFrom beforeReachable before
        let afterG = World.guaranteedFrom afterReachable after
        let beforeRec = World.holdings before
        let afterRec = World.holdings after

        // 两个单调谓词：集合包含关系。
        let guarantees = Set.isSubset beforeG afterG
        let holdings = Set.isSubset beforeRec afterRec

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
    /// Adv = Gmon ∧ RecMon; Rw = ¬Gmon ∧ RecMon; Er = ¬RecMon.
    /// </summary>
    let classify (before: World) (after: World) : Verdict =
        let verdict, _, _ = classifyDetailed before after
        verdict
