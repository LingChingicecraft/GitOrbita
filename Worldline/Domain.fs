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
    /// <summary>All commits reachable from a starting commit, including itself.</summary>
    let private ancestors (commits: Map<Hash, Hash list>) (start: Hash) : Set<Hash> =
        let rec visit (seen: Set<Hash>) (stack: Hash list) =
            match stack with
            | [] -> seen
            | head :: tail ->
                if Set.contains head seen then
                    visit seen tail
                else
                    let parents = commits |> Map.tryFind head |> Option.defaultValue []
                    visit (Set.add head seen) (parents @ tail)

        visit Set.empty [ start ]

    /// <summary>H(W): commits guaranteed by at least one ref.</summary>
    let reachable (world: World) : Set<Hash> =
        world.Refs
        |> Map.toSeq
        |> Seq.map snd
        |> Seq.fold (fun acc target -> Set.union acc (ancestors world.Commits target)) Set.empty

    /// <summary>G(W): ref-guaranteed commits, snapshot contents, worktree/index/stash content.</summary>
    let guaranteed (world: World) : Set<Hash> =
        reachable world
        |> Set.union world.Contents
        |> Set.union world.Worktree
        |> Set.union world.Index
        |> Set.union world.Stash

    /// <summary>Rec(W): every object in the database plus worktree/index content.</summary>
    let holdings (world: World) : Set<Hash> =
        world.ContentStore
        |> Set.union world.Worktree
        |> Set.union world.Index
