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

/// <summary>
/// 优化前的参考实现。
///
/// 这里刻意保留旧的"每个 ref 单独求祖先闭包、再逐次并集"写法，
/// 用来和新的多源遍历做逐元素对照。
/// 只有对照用的代码才允许存在两份实现；生产代码里只有一份。
/// </summary>
module private Reference =
    /// <summary>旧版：单个起点的祖先闭包。</summary>
    let ancestors (commits: Map<string, string list>) (start: string) : Set<string> =
        let rec visit (seen: Set<string>) (stack: string list) =
            match stack with
            | [] -> seen
            | head :: tail ->
                if Set.contains head seen then
                    visit seen tail
                else
                    let parents = commits |> Map.tryFind head |> Option.defaultValue []
                    visit (Set.add head seen) (parents @ tail)

        visit Set.empty [ start ]

    /// <summary>旧版：逐 ref 求闭包再 Set.union。</summary>
    let reachable (world: World) : Set<string> =
        world.Refs
        |> Map.toSeq
        |> Seq.map snd
        |> Seq.fold (fun acc target -> Set.union acc (ancestors world.Commits target)) Set.empty

    /// <summary>旧版：两个单调谓词分别独立计算。</summary>
    let classifyDetailed (before: World) (after: World) : Verdict * bool * bool =
        let guarantees =
            Set.isSubset (World.guaranteed before) (World.guaranteed after)
        let holdings =
            Set.isSubset (World.holdings before) (World.holdings after)
        let verdict =
            if not holdings then Erase
            elif not guarantees then Rewrite
            else Advance
        verdict, guarantees, holdings

/// <summary>集合相等：用排序后的列表比较，避免 NUnit EqualTo 的重载歧义。</summary>
module private AssertSet =
    let same (left: Set<string>) (right: Set<string>) =
        left |> Set.toList |> List.sort = (right |> Set.toList |> List.sort)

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
    member _.``multi-source reachable equals per-ref union``() =
        // 属性测试：随机 DAG 上，新的多源遍历必须与旧的逐 ref 并集完全一致。
        let property (world: World) =
            let expected = Reference.reachable world
            let actual = World.reachable world
            actual = expected

        Check.One(Config.value, property)

    [<Test>]
    member _.``multi-source reachable matches per-ref union on diamond history``() =
        // 菱形历史：两条分支共享底部，旧实现会把底部走两遍。
        // 结果必须与"逐 ref 求并集"相同，且不能漏掉任何祖先。
        let world =
            { ContentStore = set [ "c0"; "c1"; "c2"; "c3"; "c4" ]
              Refs = Map.ofList [ "main", "c2"; "feature", "c4" ]
              Commits =
                Map.ofList [
                    "c4", [ "c3" ]
                    "c3", [ "c0" ]
                    "c2", [ "c1" ]
                    "c1", [ "c0" ]
                    "c0", [] ]
              Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        Assert.That(
            World.reachable world,
            Is.EquivalentTo(set [ "c0"; "c1"; "c2"; "c3"; "c4" ]))
        Assert.That(AssertSet.same (World.reachable world) (Reference.reachable world), Is.True)

    [<Test>]
    member _.``multi-source reachable handles duplicate tips and missing parents``() =
        // 多个 ref 指向同一提交，以及父提交缺失，都不应影响结果。
        let world =
            { ContentStore = set [ "c0"; "c1" ]
              Refs = Map.ofList [ "a", "c1"; "b", "c1"; "tag", "c1" ]
              Commits = Map.ofList [ "c1", [ "missing"; "c0" ]; "c0", [] ]
              Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        // 缺失的父提交也会被遍历到（旧实现如此）：它只是没有自己的父列表。
        Assert.That(
            World.reachable world,
            Is.EquivalentTo(set [ "c0"; "c1"; "missing" ]))
        Assert.That(AssertSet.same (World.reachable world) (Reference.reachable world), Is.True)

    [<Test>]
    member _.``classifyDetailed agrees with the two predicates``() =
        // 属性测试：合并计算后的结果必须与旧的两个谓词 + 档位公式逐项一致。
        let property (before: World) (after: World) =
            let expected = Reference.classifyDetailed before after
            let actual = Classification.classifyDetailed before after
            actual = expected

        Check.One(Config.value, property)

    [<Test>]
    member _.``classifyDetailed verdict matches classify``() =
        let property (before: World) (after: World) =
            let verdict, _, _ = Classification.classifyDetailed before after
            verdict = Classification.classify before after

        Check.One(Config.value, property)

    [<Test>]
    member _.``classifyDetailed reuses reachability only when refs are unchanged``() =
        // refs 相同但 Commits 增加：H 不变，G 只应因 Contents 等集合变化而变化。
        let before =
            { ContentStore = set [ "c0" ]
              Refs = Map.ofList [ "HEAD", "c0" ]
              Commits = Map.ofList [ "c0", [] ]
              Worktree = Set.empty; Index = Set.empty; Stash = Set.empty; Contents = Set.empty }

        let after =
            { before with
                Commits = before.Commits.Add("new", [ "c0" ])
                Contents = set [ "blob" ] }

        Assert.That(AssertSet.same (World.reachable before) (World.reachable after), Is.True)
        Assert.That(
            Classification.classifyDetailed before after,
            Is.EqualTo((Advance, true, true)))
    [<Test>]
    member _.``classifyPrepared agrees with classifyDetailed``() =
        // 属性测试：调用方缓存 before 的 H/G/Rec 后，结果必须与普通路径完全一致。
        // 这条性质覆盖了 D32 的增量路径：
        // - before 的 H/G/Rec 由调用方传入；
        // - after 可能共享 before 的某些 F# 集合引用；
        // - 无论走哪条复用分支，都必须与没有缓存的 classifyDetailed 相同。
        let property (before: World) (after: World) =
            let beforeReachable = World.reachable before
            let beforeGuarantees = World.guaranteedFrom beforeReachable before
            let beforeHoldings = World.holdings before
            let expected = Classification.classifyDetailed before after
            let actual =
                Classification.classifyPrepared
                    before
                    beforeReachable
                    beforeGuarantees
                    beforeHoldings
                    after
            actual = expected

        Check.One(Config.value, property)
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


