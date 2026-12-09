namespace Tralys.Ecs.Tests;

public sealed class PresenceTests
{
    [Test]
    public async Task A_disabled_component_reads_as_absent_except_to_the_stored_reads()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Burning { Ticks = 5 });
        world.SetEnabled<Burning>(entity, false);

        var read = world.TryGet<Burning>(entity, out _);
        var stored = world.TryGetStored<Burning>(entity, out var kept);
        var hasStored = world.HasStored<Burning>(entity);

        await Assert.That(read).IsFalse();
        await Assert.That(stored && kept.Ticks == 5).IsTrue();
        await Assert.That(hasStored).IsTrue();
        await Assert
            .That(() =>
            {
                using var edit = world.Edit<Burning>(entity);
            })
            .Throws<InvalidOperationException>();
        await Assert
            .That(() => world.Replace(entity, new Burning { Ticks = 6 }))
            .Throws<InvalidOperationException>();
        await Assert.That(world.Remove<Burning>(entity)).IsTrue();
        await Assert.That(world.HasStored<Burning>(entity)).IsFalse();
    }
}
