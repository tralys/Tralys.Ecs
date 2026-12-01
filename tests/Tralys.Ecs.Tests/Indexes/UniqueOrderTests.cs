namespace Tralys.Ecs.Tests;

public sealed class UniqueOrderTests
{
    [Test]
    public async Task A_parallel_set_takes_its_key_at_playback_even_beside_an_older_serial_record()
    {
        using var world = TestWorlds.Create();
        var returning = world.Create();
        world.Detach(returning);
        var rival = world.Create();
        var buffer = world.RentBuffer(-1, 0);
        buffer.Commands.Set(returning, new Badge { Number = 1 });
        world.Submit(buffer);
        RecordReattach(world, returning);
        world.Set(rival, new Badge { Number = 1 });

        world.Playback();

        await Assert.That(world.BadgeByNumber().Get(1)).IsEqualTo(returning);
    }

    [Test]
    public async Task A_recorded_write_that_keeps_a_key_leaves_it_at_the_write_that_took_it()
    {
        using var world = TestWorlds.Create();
        var rewritten = world.Create();
        var rival = world.Create();
        var buffer = world.RentBuffer(-1, 0);
        buffer.Commands.Set(rewritten, new Lot { Code = 7 });
        buffer.Commands.Set(rival, new Lot { Code = 7 });
        buffer.Commands.Set(rewritten, new Lot { Code = 7, Zone = 1 });
        world.Submit(buffer);

        world.Playback();

        await Assert.That(world.LotByCodeUnderParent().Get((default, 7))).IsEqualTo(rival);
    }

    [Test]
    public async Task A_reparent_applied_after_a_later_key_write_keeps_the_key_at_that_write()
    {
        using var world = TestWorlds.Create();
        var parent = world.Create();
        var rival = world.Create();
        world.SetParent(rival, parent);
        world.Set(rival, new Lot { Code = 1 });
        var moved = world.Create();
        world.Set(moved, new Lot { Code = 2 });
        world.Set(world.Create(), new Scratchpad());
        foreach (var chunk in world.Query(QueryDesc.Builder().Read<Scratchpad>().Build()))
        foreach (var _ in chunk.Rows)
        {
            world.SetParent(moved, parent);
            world.Set(rival, new Lot { Code = 7 });
            world.Set(moved, new Lot { Code = 7 });
        }

        await Assert.That(world.LotByCodeUnderParent().Get((parent, 7))).IsEqualTo(moved);
    }

    static void RecordReattach(World world, Entity entity)
    {
        using var delivery = world.BeginDelivery();
        world.Reattach(entity);
    }
}
