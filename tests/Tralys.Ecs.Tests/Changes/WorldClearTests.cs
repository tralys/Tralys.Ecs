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
        return DisposeAfterClear(world, ref edit);
    }

#pragma warning disable TECS0019
    static bool DisposeAfterClear(World world, ref ComponentEdit<Position> edit)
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
}
