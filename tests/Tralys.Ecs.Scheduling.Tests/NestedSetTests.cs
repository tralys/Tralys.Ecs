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

    const TUnit.Assertions.Enums.CollectionOrdering Ordered = TUnit
        .Assertions
        .Enums
        .CollectionOrdering
        .Matching;
}
