namespace Tralys.Ecs.Scheduling.Tests;

public sealed partial class NestedSetTests
{
    [SystemSet]
    sealed class Gameplay;

    [SystemSet, InSet<Gameplay>]
    sealed class Motion;

    [SystemSet, InSet<Gameplay>, After<Motion>]
    sealed class Action;

    [SystemSet, InSet<Gameplay>, After<Gameplay>]
    sealed class Closing;

    abstract class Logged(List<string> log) : SystemBase
    {
        protected override void OnRun(in RunContext context) => log.Add(GetType().Name);
    }

    [System, InSet<Motion>]
    sealed partial class Walk(List<string> log) : Logged(log);

    [System, InSet<Action>]
    sealed partial class Swing(List<string> log) : Logged(log);

    [System, InSet<Closing>]
    sealed partial class Record(List<string> log) : Logged(log);

    [System, InSet<Closing>, After<Record>]
    sealed partial class Drain(List<string> log) : Logged(log);

    [Test]
    public async Task Set_edges_order_every_member_and_a_set_after_its_holder_runs_after_the_rest()
    {
        using var world = Worlds.Create();
        var log = new List<string>();
        var builder = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Groups", [typeof(Early)], [])
        );
        builder.Add(new Drain(log), c => c.InSet<Early>());
        builder.Add(new Record(log), c => c.InSet<Early>());
        builder.Add(new Swing(log), c => c.InSet<Early>());
        builder.Add(new Walk(log), c => c.InSet<Early>());

        builder.Build(world).Run(new Tick(0));

        await Assert.That(log).IsEquivalentTo(["Walk", "Swing", "Record", "Drain"], Ordered);
    }

    [Test]
    public async Task A_system_runs_in_the_listed_set_holding_its_own_and_fails_the_build_without_one()
    {
        using var world = Worlds.Create();
        var log = new List<string>();
        var held = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Held", [typeof(Gameplay)], [])
        );
        held.Add(new Walk(log));
        var stray = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Stray", [typeof(Early)], [])
        );
        stray.Add(new Walk([]));

        held.Build(world).RunSet<Gameplay>(new Tick(0));
        var rejected = Assert.Throws<ScheduleBuildException>(() => stray.Build(world));

        await Assert.That(log).IsEquivalentTo(["Walk"], Ordered);
        await Assert.That(rejected.Problems.Count).IsEqualTo(1);
        await Assert.That(rejected.Problems[0]).Contains(nameof(Motion));
    }

    [System]
    sealed partial class Idle(List<string> log) : Logged(log);

    [Test]
    public async Task Listing_a_set_and_the_set_holding_it_fails_the_build_for_members_configured_into_them()
    {
        using var world = Worlds.Create();
        var builder = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Overlap", [typeof(Motion), typeof(Gameplay)], [])
        );
        builder.Add(new Idle([]), c => c.InSet<Motion>());

        var rejected = Assert.Throws<ScheduleBuildException>(() => builder.Build(world));

        await Assert.That(rejected.Problems.Count).IsEqualTo(1);
        await Assert.That(rejected.Problems[0]).Contains($"set {nameof(Gameplay)}, which holds it");
    }

    [Test]
    public async Task A_set_no_module_of_the_world_s_registry_describes_fails_the_build()
    {
        using var world = World.Create(Registry.Build());
        var builder = new ScheduleBuilder<Tick>(
            new ScheduleDeclaration("Unpublished", [typeof(Gameplay)], [])
        );
        builder.Add(new Walk([]));

        var rejected = Assert.Throws<ScheduleBuildException>(() => builder.Build(world));

        await Assert.That(rejected.Problems.Count).IsEqualTo(2);
        await Assert.That(rejected.Problems[0]).StartsWith($"Set {nameof(Gameplay)} ");
        await Assert.That(rejected.Problems[1]).StartsWith($"Set {nameof(Motion)} ");
    }

    const TUnit.Assertions.Enums.CollectionOrdering Ordered = TUnit
        .Assertions
        .Enums
        .CollectionOrdering
        .Matching;
}
