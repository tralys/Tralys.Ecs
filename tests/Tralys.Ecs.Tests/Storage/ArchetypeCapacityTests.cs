namespace Tralys.Ecs.Tests;

public sealed class ArchetypeCapacityTests
{
    [Test]
    public async Task An_archetype_left_empty_between_visits_keeps_its_storage()
    {
        using var world = TestWorlds.Create();

        var bytes = AllocationAssert.BytesPerCall(() =>
        {
            var entity = world.Create();
            world.Set(entity, new Position { X = 1 });
            world.Destroy(entity);
            for (var i = 0; i < 100; i++)
                world.Playback();
        });

        await Assert.That(bytes).IsEqualTo(0);
    }

    [Test]
    public async Task Trimming_releases_an_empty_archetypes_storage_and_the_next_entity_regrows_it()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Position { X = 1 });
        world.Set(entity, new Burning());
        var archetype = await Assert
            .That(world.allocator.Slots[entity.Index].Archetype)
            .IsNotNull();
        world.Destroy(entity);
        world.Playback();

        world.TrimExcess();

        await Assert.That(archetype.Capacity).IsEqualTo(0);
        var next = world.Create();
        world.Set(next, new Position { X = 2 });
        world.Set(next, new Burning());
        world.SetEnabled<Burning>(next, false);
        await Assert
            .That(
                (
                    world.allocator.Slots[next.Index].Archetype,
                    world.Get<Position>(next).X,
                    world.Has<Burning>(next)
                )
            )
            .IsEqualTo((archetype, 2f, false));
    }
}
