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

    static member Classify(before: WorldData, after: WorldData) : ClassificationResult =
        let beforeWorld = CSharpApi.ToWorld(before)
        let afterWorld = CSharpApi.ToWorld(after)
        let guarantees = Classification.guaranteesMonotonic beforeWorld afterWorld
        let holdings = Classification.holdingsMonotonic beforeWorld afterWorld
        let verdict =
            match Classification.classify beforeWorld afterWorld with
            | Advance -> "Advance"
            | Rewrite -> "Rewrite"
            | Erase -> "Erase"
        ClassificationResult(verdict, guarantees, holdings)
