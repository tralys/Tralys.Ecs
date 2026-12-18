namespace Tralys.Ecs.Scheduling.Tests;

public sealed partial class OrderingTests
{
    abstract class Logged(List<string> log) : SystemBase
    {
        protected override void OnRun(in RunContext context) => log.Add(GetType().Name);
    }

    [System, InSet<Early>]
    sealed partial class Alpha(List<string> log) : Logged(log);

    [System, InSet<Early>, After<Alpha>]
    sealed partial class Bravo(List<string> log) : Logged(log);

    [System, InSet<Early>]
    sealed partial class Charlie(List<string> log) : Logged(log);

    [Test]
    public async Task An_edge_orders_its_pair_and_the_rest_keep_their_add_order_or_its_reverse()
    {
        string[] Run(bool reverse)
        {
            using var world = Worlds.Create();
            var log = new List<string>();
            var builder = new ScheduleBuilder<Tick>(
                new ScheduleDeclaration("Ties", [typeof(Early)], [])
            );
            if (reverse)
                builder.ReverseTies();
            builder.Add(new Bravo(log));
            builder.Add(new Charlie(log));
            builder.Add(new Alpha(log));
            builder.Build(world).Run(new Tick(0));
            return [.. log];
        }

        await Assert.That(Run(false)).IsEquivalentTo(["Charlie", "Alpha", "Bravo"], Ordered);
        await Assert.That(Run(true)).IsEquivalentTo(["Alpha", "Charlie", "Bravo"], Ordered);
    }

    [System, InSet<Early>, After<Ring3>]
    sealed partial class Ring1(List<string> log) : Logged(log);

    [System, InSet<Early>, After<Ring1>]
    sealed partial class Ring2(List<string> log) : Logged(log);

    [System, InSet<Early>, After<Ring2>]
    sealed partial class Ring3(List<string> log) : Logged(log);

    [Test]
    public async Task A_cycle_fails_the_build_naming_each_link_in_order()
    {
        using var world = Worlds.Create();
        var builder = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Cycle", [typeof(Early)], [])
        );
        builder.Add(new Ring2([]));
        builder.Add(new Ring1([]));
        builder.Add(new Ring3([]));

        var rejected = Assert.Throws<ScheduleBuildException>(() => builder.Build(world));

        await Assert.That(rejected.Problems.Count).IsEqualTo(1);
        await Assert.That(rejected.Problems[0]).Contains("Ring2 runs before Ring3");
        await Assert.That(rejected.Problems[0]).Contains("Ring3 runs before Ring1");
        await Assert.That(rejected.Problems[0]).Contains("Ring1 runs before Ring2");
    }

    [System, InSet<Early>, After<Charlie>]
    sealed partial class Dependent(List<string> log) : Logged(log);

    [Test]
    public async Task An_edge_to_a_system_the_schedule_lacks_fails_unless_absent_targets_are_allowed()
    {
        using var world = Worlds.Create();
        var declaration = new ScheduleDeclaration("Subset", [typeof(Early)], []);
        var strict = new ScheduleBuilder<Tick>(declaration);
        strict.Add(new Dependent([]));
        var log = new List<string>();
        var subset = new ScheduleBuilder<Tick>(declaration).AllowAbsentTargets();
        subset.Add(new Dependent(log));

        var rejected = Assert.Throws<ScheduleBuildException>(() => strict.Build(world));
        var schedule = subset.Build(world);
        schedule.Add(new Alpha(log));
        schedule.Run(new Tick(0));

        await Assert.That(rejected.Problems.Count).IsEqualTo(1);
        await Assert.That(rejected.Problems[0]).Contains(nameof(Charlie));
        await Assert.That(log).IsEquivalentTo(["Dependent", "Alpha"], Ordered);
    }

    [System, InSet<Early>, After<Early>]
    sealed partial class Closer(List<string> log) : Logged(log);

    [System, InSet<Late>]
    sealed partial class Trailer(List<string> log) : Logged(log);

    [Test]
    public async Task A_system_ordered_after_its_own_set_runs_after_every_other_member()
    {
        using var world = Worlds.Create();
        var log = new List<string>();
        var builder = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Sets", [typeof(Early), typeof(Late)], [])
        );
        builder.Add(new Closer(log));
        builder.Add(new Trailer(log));
        builder.Add(new Alpha(log));
        builder.Add(new Charlie(log));

        builder.Build(world).Run(new Tick(0));

        await Assert.That(log).IsEquivalentTo(["Alpha", "Charlie", "Closer", "Trailer"], Ordered);
    }

    [System, InSet<Early>, After<Late>]
    sealed partial class Eager(List<string> log) : Logged(log);

    [Test]
    public async Task An_edge_against_the_set_order_fails_the_build()
    {
        using var world = Worlds.Create();
        var builder = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Against", [typeof(Early), typeof(Late)], [])
        );
        builder.Add(new Eager([]));

        var rejected = Assert.Throws<ScheduleBuildException>(() => builder.Build(world));

        await Assert.That(rejected.Problems.Count).IsEqualTo(1);
        await Assert.That(rejected.Problems[0]).Contains(nameof(Eager));
    }

    [SystemSet]
    sealed class Settled;

    [SystemSet, Before<Settled>]
    sealed class Settling;

    [Schedule, Set<Settled>, Set<Settling>]
    sealed partial class Backwards;

    [System]
    sealed partial class Hasty(List<string> log) : Logged(log);

    [Test]
    public async Task A_listed_sets_own_edge_against_the_set_order_fails_the_build_for_members_configured_into_it()
    {
        using var world = Worlds.Create();
        var builder = new ScheduleBuilder<Tick>(Backwards.Declaration);
        builder.Add(new Hasty([]), c => c.InSet<Settling>());

        var rejected = Assert.Throws<ScheduleBuildException>(() => builder.Build(world));

        await Assert.That(rejected.Problems.Count).IsEqualTo(1);
        await Assert.That(rejected.Problems[0]).Contains($"set {nameof(Settling)} declares");
    }

    const TUnit.Assertions.Enums.CollectionOrdering Ordered = TUnit
        .Assertions
        .Enums
        .CollectionOrdering
        .Matching;
}
