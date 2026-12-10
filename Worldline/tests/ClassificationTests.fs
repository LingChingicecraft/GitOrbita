namespace GitOrbita.Worldline.Tests

open FsCheck
open FsCheck.FSharp
open NUnit.Framework
open GitOrbita.Worldline

module private Generators =
    let private hashes = [| "c0"; "c1"; "c2"; "c3"; "c4" |]

    let private smallList (generator: Gen<'a>) : Gen<'a list> =
        gen {
            let! count = Gen.choose (0, 4)
            return! Gen.listOfLength count generator
        }

    let worldGen: Gen<World> =
        let hashGen = Gen.elements hashes
        let setGen = smallList hashGen |> Gen.map Set.ofList
        let refsGen =
            smallList (Gen.zip (Gen.elements [| "HEAD"; "main"; "tag"; "stash" |]) hashGen)
            |> Gen.map Map.ofList
        let commitsGen =
            smallList (Gen.zip hashGen (smallList hashGen |> Gen.map List.distinct))
            |> Gen.map Map.ofList
        gen {
            let! contentStore = setGen
            let! refs = refsGen
            let! commits = commitsGen
            let! worktree = setGen
            let! index = setGen
            return
                { ContentStore = contentStore
                  Refs = refs
                  Commits = commits
                  Worktree = worktree
                  Index = index
                  Stash = Set.empty
                  Contents = Set.empty }
        }

type WorldArbitrary =
    static member World() : Arbitrary<World> =
        Generators.worldGen |> Arb.fromGen

module private Config =
    let value =
        Config.Quick
            .WithMaxTest(200)
            .WithArbitrary([ typeof<WorldArbitrary> ])

[<TestFixture>]
type ClassificationTests() =

    [<Test>]
    member _.``reachable includes ancestors of every ref``() =
        let world =
            { ContentStore = set [ "c0"; "c1"; "c2" ]
              Refs = Map.ofList [ "HEAD", "c2" ]
              Commits = Map.ofList [ "c2", [ "c1" ]; "c1", [ "c0" ]; "c0", [] ]
              Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        Assert.That(World.reachable world, Is.EquivalentTo(set [ "c0"; "c1"; "c2" ]))

    [<Test>]
    member _.``classify matches the two-predicate truth table``() =
        let property (before: World) (after: World) =
            let guarantees = Classification.guaranteesMonotonic before after
            let holdings = Classification.holdingsMonotonic before after
            let expected = if not holdings then Erase elif not guarantees then Rewrite else Advance
            Classification.classify before after = expected

        Check.One(Config.value, property)

    [<Test>]
    member _.``advance implies both sets are monotonic``() =
        let property (before: World) (after: World) =
            match Classification.classify before after with
            | Advance ->
                Classification.guaranteesMonotonic before after
                && Classification.holdingsMonotonic before after
            | _ -> true

        Check.One(Config.value, property)

    [<Test>]
    member _.``rewrite implies guarantees shrink while holdings stay``() =
        let property (before: World) (after: World) =
            match Classification.classify before after with
            | Rewrite ->
                not (Classification.guaranteesMonotonic before after)
                && Classification.holdingsMonotonic before after
            | _ -> true

        Check.One(Config.value, property)

    [<Test>]
    member _.``erase implies holdings shrink``() =
        let property (before: World) (after: World) =
            match Classification.classify before after with
            | Erase -> not (Classification.holdingsMonotonic before after)
            | _ -> true

        Check.One(Config.value, property)

    [<Test>]
    member _.``adding a ref is advance``() =
        let before =
            { ContentStore = set [ "c0"; "c1" ]
              Refs = Map.ofList [ "HEAD", "c1" ]
              Commits = Map.ofList [ "c1", [ "c0" ]; "c0", [] ]
              Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        let after = { before with Refs = before.Refs.Add("feature", "c1") }

        Assert.That(Classification.classify before after, Is.EqualTo(Advance))

    [<Test>]
    member _.``deleting a ref with the object still present is rewrite``() =
        let before =
            { ContentStore = set [ "c0"; "c1" ]
              Refs = Map.ofList [ "HEAD", "c1" ]
              Commits = Map.ofList [ "c1", [ "c0" ]; "c0", [] ]
              Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        let after = { before with Refs = Map.empty }

        Assert.That(Classification.classify before after, Is.EqualTo(Rewrite))

    [<Test>]
    member _.``pruning a dangling object keeps guarantees but loses holdings``() =
        let before =
            { ContentStore = set [ "c0"; "c1"; "dangling" ]
              Refs = Map.ofList [ "HEAD", "c1" ]
              Commits = Map.ofList [ "c1", [ "c0" ]; "c0", [] ]
              Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        let after = { before with ContentStore = set [ "c0"; "c1" ] }

        Assert.That(Classification.guaranteesMonotonic before after, Is.True)
        Assert.That(Classification.holdingsMonotonic before after, Is.False)
        Assert.That(Classification.classify before after, Is.EqualTo(Erase))

    [<Test>]
    member _.``discarding uncommitted worktree content is erase``() =
        let before =
            { ContentStore = set [ "c0" ]
              Refs = Map.ofList [ "HEAD", "c0" ]
              Commits = Map.ofList [ "c0", [] ]
              Worktree = set [ "dirty" ]; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        let after = { before with Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        Assert.That(Classification.guaranteesMonotonic before after, Is.False)
        Assert.That(Classification.holdingsMonotonic before after, Is.False)
        Assert.That(Classification.classify before after, Is.EqualTo(Erase))

    [<Test>]
    member _.``all four predicate combinations are reachable``() =
        let baseWorld =
            { ContentStore = set [ "c0"; "c1" ]
              Refs = Map.ofList [ "HEAD", "c1" ]
              Commits = Map.ofList [ "c1", [ "c0" ]; "c0", [] ]
              Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        // Gmon ∧ RecMon
        let advance = { baseWorld with Refs = baseWorld.Refs.Add("feature", "c1") }
        Assert.That(Classification.classify baseWorld advance, Is.EqualTo(Advance))

        // ¬Gmon ∧ RecMon
        let rewrite = { baseWorld with Refs = Map.empty }
        Assert.That(Classification.classify baseWorld rewrite, Is.EqualTo(Rewrite))

        // Gmon ∧ ¬RecMon
        let prune =
            { baseWorld with
                ContentStore = set [ "c0"; "c1"; "dangling" ] }

        let pruned = { prune with ContentStore = set [ "c0"; "c1" ] }
        Assert.That(Classification.classify prune pruned, Is.EqualTo(Erase))

        // ¬Gmon ∧ ¬RecMon
        let dirty = { baseWorld with Worktree = set [ "dirty" ]; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }
        let cleaned = { dirty with Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }
        Assert.That(Classification.classify dirty cleaned, Is.EqualTo(Erase))
    [<Test>]
    member _.``index content is guaranteed and held``() =
        let world =
            { ContentStore = set [ "c0" ]
              Refs = Map.ofList [ "HEAD", "c0" ]
              Commits = Map.ofList [ "c0", [] ]
              Worktree = Set.empty
              Index = set [ "staged" ]
              Stash = Set.empty; Contents = Set.empty }

        Assert.That(World.guaranteed world, Does.Contain("staged"))
        Assert.That(World.holdings world, Does.Contain("staged"))
    [<Test>]
    member _.``snapshot contents enter the guarantee set``() =
        let world =
            { ContentStore = set [ "c0" ]
              Refs = Map.ofList [ "HEAD", "c0" ]
              Commits = Map.ofList [ "c0", [] ]
              Worktree = Set.empty
              Index = Set.empty
              Stash = Set.empty
              Contents = set [ "blob" ] }

        Assert.That(World.guaranteed world, Does.Contain("blob"))
    [<Test>]
    member _.``v3 guaranteed set is the union of modeled sources``() =
        let world =
            { ContentStore = set [ "c1"; "tree"; "blob"; "stash"; "object" ]
              Refs = Map.ofList [ "HEAD", "c1" ]
              Commits = Map.ofList [ "c1", [] ]
              Worktree = set [ "worktree" ]
              Index = set [ "index" ]
              Stash = set [ "stash" ]
              Contents = set [ "tree"; "blob" ] }

        Assert.That(
            World.guaranteed world,
            Is.EquivalentTo(set [ "c1"; "tree"; "blob"; "worktree"; "index"; "stash" ]))

    [<Test>]
    member _.``v3 holdings set is content store plus worktree and index``() =
        let world =
            { ContentStore = set [ "c1"; "tree"; "blob"; "stash"; "object" ]
              Refs = Map.ofList [ "HEAD", "c1" ]
              Commits = Map.ofList [ "c1", [] ]
              Worktree = set [ "worktree" ]
              Index = set [ "index" ]
              Stash = set [ "stash" ]
              Contents = set [ "tree"; "blob" ] }

        Assert.That(
            World.holdings world,
            Is.EquivalentTo(set [ "c1"; "tree"; "blob"; "stash"; "object"; "worktree"; "index" ]))

    [<Test>]
    member _.``v3 coherent snapshot keeps guarantees inside holdings``() =
        let world =
            { ContentStore = set [ "c1"; "tree"; "blob"; "stash"; "object" ]
              Refs = Map.ofList [ "HEAD", "c1" ]
              Commits = Map.ofList [ "c1", [] ]
              Worktree = set [ "worktree" ]
              Index = set [ "index" ]
              Stash = set [ "stash" ]
              Contents = set [ "tree"; "blob" ] }

        Assert.That(Set.isSubset (World.guaranteed world) (World.holdings world), Is.True)

    [<Test>]
    member _.``v3 contents are not commits``() =
        let world =
            { ContentStore = set [ "c1"; "tree"; "blob" ]
              Refs = Map.ofList [ "HEAD", "c1" ]
              Commits = Map.ofList [ "c1", [] ]
              Worktree = Set.empty
              Index = Set.empty
              Stash = Set.empty
              Contents = set [ "tree"; "blob" ] }

        Assert.That(World.reachable world, Is.EquivalentTo(set [ "c1" ]))
        Assert.That(World.guaranteed world, Does.Contain("tree"))
        Assert.That(World.guaranteed world, Does.Contain("blob"))


