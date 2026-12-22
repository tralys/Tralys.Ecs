namespace Tralys.Ecs.Tests;

public sealed class WorldClearTests
{
    [Test]
    public async Task An_edit_open_across_clear_throws_on_dispose()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Position { X = 1 });

        await Assert.That(DisposeAfterClear(world, entity)).IsTrue();
    }

    static bool DisposeAfterClear(World world, Entity entity)
    {
        var edit = world.Edit<Position>(entity);
        return DisposeAfterClear(world, edit);
    }

#pragma warning disable TECS0019
    static bool DisposeAfterClear(World world, ComponentEdit<Position> edit)
    {
        world.Clear();
        try
        {
            edit.Dispose();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
#pragma warning restore TECS0019

    sealed class FailsOnClear : IWorldAttachment
    {
        public void OnWorldCleared(World world) => throw new ApplicationException();

        public void OnWorldRestored(World world, in RestoreInfo info) { }
    }

    sealed class CountsClears : IWorldAttachment
    {
        public int Clears;

        public void OnWorldCleared(World world) => Clears++;

        public void OnWorldRestored(World world, in RestoreInfo info) { }
    }

    [Test]
    public async Task A_clear_hook_that_throws_stops_no_later_attachment()
    {
        using var world = TestWorlds.Create();
        var counts = new CountsClears();
        world.SetAttachment(new FailsOnClear());
        world.SetAttachment(counts);

        await Assert.That(() => world.Clear()).Throws<ApplicationException>();
        await Assert.That(counts.Clears).IsEqualTo(1);
    }

    [Test]
    public async Task A_handle_taken_before_a_clear_stays_dead_when_its_slot_is_reused()
    {
        using var world = TestWorlds.Create();
        var before = world.Create();
        world.Clear();

        var after = world.Create();

        await Assert
            .That((after.Index, world.Exists(before), after == before))
            .IsEqualTo((before.Index, false, false));
    }

    interface ISpare : IWorldAttachment;

    sealed record Tally(int Start) : ISpare
    {
        public int Clears;

        public void OnWorldCleared(World world) => Clears++;

        public void OnWorldRestored(World world, in RestoreInfo info) { }
    }

    [Test]
    public async Task Replacing_an_attachment_leaves_an_equal_one_in_another_slot_attached()
    {
        using var world = TestWorlds.Create();
        var kept = new Tally(1);
        var replaced = new Tally(1);
        world.SetAttachment(kept);
        world.SetAttachment<ISpare>(replaced);
        world.SetAttachment<ISpare>(new Tally(2));

        world.Clear();

        await Assert.That((kept.Clears, replaced.Clears)).IsEqualTo((1, 0));
    }
}
