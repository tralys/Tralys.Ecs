namespace Tralys.Ecs.Aot.Smoke.Examples;

static class ExampleChecks
{
    public static void Run(Action<bool, string> check)
    {
        using var world = WorldBasics.CreateWorld();
        var moved = new MovedPositions(world);
        var scout = WorldBasics.Spawn(world, 7, 0, 0);
        WorldBasics.Nudge(world, scout);
        check(WorldBasics.XOf(world, scout) == 1, "an example edit writes its component");
        check(WorldBasics.FindByCode(world, 7) == scout, "an example unique index finds its unit");

        WorldBasics.Freeze(world, scout);
        check(
            !world.Has<Visible>(scout) && world.Has<Selected>(scout),
            "an example freeze disables an enableable tag and adds a sparse one"
        );
        check(
            WorldBasics.Thaw(world, scout)
                && world.Has<Visible>(scout)
                && !world.Has<Selected>(scout),
            "an example thaw enables its tag again and removes the others"
        );

        WorldBasics.AdvanceClock(world, 1.5);
        WorldBasics.AdvanceClock(world, 1);
        check(world.GetSingleton<Clock>().Seconds == 2.5, "an example singleton accumulates");

        var sentry = WorldBasics.Spawn(world, 8, 0, 0);
        WorldBasics.Freeze(world, sentry);
        var schedule = Game.BuildSchedule(world);
        Game.Step(schedule, 0, 2);
        check(
            WorldBasics.XOf(world, scout) == 3 && WorldBasics.XOf(world, sentry) == 0,
            "the example move system advances only an unfrozen unit"
        );
        var changed = new List<Entity>();
        moved.Drain(changed);
        check(
            changed.Contains(scout) && changed.Contains(sentry) && changed.Count == 2,
            "an example change cursor drains each moved entity once"
        );

        var graveyard = new Graveyard();
        var watching = Reactions.WatchDestroys(world, graveyard);
        var leader = Structure.SpawnSquad(world, 3);
        check(Structure.CountMembers(world, leader) == 3, "an example squad parents its members");
        var members = new List<Entity>();
        foreach (var member in world.Children(leader))
            members.Add(member);
        check(
            members
                .Select(m => Structure.PriorityOf(world, m, leader))
                .Order()
                .SequenceEqual([0, 1, 2]),
            "an example relation keeps each edge's payload"
        );
        Structure.Retarget(world, members[0], scout);
        check(
            Structure.PriorityOf(world, members[0], scout) == 0
                && Structure.PriorityOf(world, members[0], leader) == -1,
            "an example exclusive relation moves its one edge to the new target"
        );
        check(
            Structure.StandDown(world, members[1])
                && Structure.PriorityOf(world, members[1], leader) == -1,
            "an example unrelate drops the edge"
        );
        Structure.Stock(world, leader, 1, 2);
        Structure.Stock(world, leader, 1, 3);
        check(
            world.ItemRows(leader).TryGet(1, out var item) && item.Count == 5,
            "an example keyed row accumulates"
        );
        Structure.Disband(world, leader);
        check(
            graveyard.Buried.Count == 4 && !world.Exists(leader) && !world.Exists(members[2]),
            "an example disband destroys the squad and its members"
        );
        Reactions.StopWatching(world, watching);

        WorldBasics.Damage(world, scout, 10);
        WorldBasics.Damage(world, sentry, 10);
        Game.Step(schedule, 1, 1);
        world.Playback();
        check(
            !world.Exists(scout) && !world.Exists(sentry),
            "the example cleanup systems end units out of health"
        );
        check(graveyard.Buried.Count == 4, "a removed example observer hears nothing more");
    }
}
