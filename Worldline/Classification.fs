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
    /// Adv = Gmon ∧ RecMon; Rw = ¬Gmon ∧ RecMon; Er = ¬RecMon.
    /// </summary>
    let classify (before: World) (after: World) : Verdict =
        let guarantees = guaranteesMonotonic before after
        let holdings = holdingsMonotonic before after

        if not holdings then
            Erase
        elif not guarantees then
            Rewrite
        else
            Advance
