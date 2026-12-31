namespace GitOrbita.Worldline

/// <summary>Object / commit hash. The pure core treats it as an opaque string.</summary>
type Hash = string

/// <summary>Reference name (branch, tag, HEAD, …). The core does not care about the kind.</summary>
type RefName = string

/// <summary>
/// A world state W = (O, R, X) plus the commit graph needed to compute reachability.
/// </summary>
type World =
    { ContentStore: Set<Hash>
      Refs: Map<RefName, Hash>
      Commits: Map<Hash, Hash list>
      Worktree: Set<Hash>
      Index: Set<Hash>
      Stash: Set<Hash>
      Contents: Set<Hash> }

/// <summary>The three world-line verdicts.</summary>
type Verdict =
    | Advance
    | Rewrite
    | Erase

[<RequireQualifiedAccess>]
module World =
    /// <summary>
    /// 从一组起点同时出发，求所有可达提交的并集（含起点自身）。
    ///
    /// 旧实现是"对每个 ref 单独求祖先闭包，再逐次 Set.union"。
    /// 那样做在多分支仓库里会把共享历史重复走 B 遍（B = ref 数量），
    /// 复杂度带一个 O(B) 的乘数，而 B 在真实仓库里可以到几十。
    ///
    /// 祖先闭包对集合并集满足分配律：
    ///
    ///     ⋃ ancestors(tip_i) = ancestors({ tip_i })
    ///
    /// 所以把所有 tips 一次性压入初始栈、共用同一个 seen 集合即可。
    /// 每个提交最多访问一次，B 这个乘数被完全消掉；
    /// 剩下的只是 F# 不可变 Set 的 O(log V) 因子，整体 O((V + E) · log V)。
    ///
    /// 语义与旧实现逐元素相同：父提交缺失时按"无父"处理，环也能终止，
    /// 因为 seen 在访问前就登记，重复访问会直接跳过。
    /// </summary>
    let private ancestorsMany (commits: Map<Hash, Hash list>) (starts: Hash list) : Set<Hash> =
        /// 用显式栈做深度优先遍历，避免递归过深。
        /// `seen` 是不可变 Set，`stack` 是待展开的提交列表。
        let rec visit (seen: Set<Hash>) (stack: Hash list) =
            match stack with
            | [] -> seen
            | head :: tail ->
                if Set.contains head seen then
                    // 已经访问过：跳过，避免重复展开父提交。
                    visit seen tail
                else
                    // 先登记再展开，保证每个提交只进入 seen 一次。
                    let parents = commits |> Map.tryFind head |> Option.defaultValue []
                    visit (Set.add head seen) (parents @ tail)

        visit Set.empty starts

    /// <summary>H(W): commits guaranteed by at least one ref.</summary>
    let reachable (world: World) : Set<Hash> =
        // 所有 ref 目标作为同一个遍历的起点；不再按 ref 分别求闭包。
        let starts = world.Refs |> Map.toList |> List.map snd
        ancestorsMany world.Commits starts

    /// <summary>
    /// 用已经算好的 H(W) 求 G(W)。
    ///
    /// 单独拆出来是为了让调用方在一次分类里只遍历一次提交图；
    /// 集合定义与 guaranteed 完全一致，只是把 reachable 的结果作为参数传进来。
    /// </summary>
    let guaranteedFrom (reachableCommits: Set<Hash>) (world: World) : Set<Hash> =
        reachableCommits
        |> Set.union world.Contents
        |> Set.union world.Worktree
        |> Set.union world.Index
        |> Set.union world.Stash

    /// <summary>G(W): ref-guaranteed commits, snapshot contents, worktree/index/stash content.</summary>
    let guaranteed (world: World) : Set<Hash> =
        guaranteedFrom (reachable world) world

    /// <summary>Rec(W): every object in the database plus worktree/index content.</summary>
    let holdings (world: World) : Set<Hash> =
        world.ContentStore
        |> Set.union world.Worktree
        |> Set.union world.Index
