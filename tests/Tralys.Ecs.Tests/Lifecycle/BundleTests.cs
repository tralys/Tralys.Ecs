namespace Tralys.Ecs.Tests;

public sealed class BundleTests
{
    static readonly Tethered TetheredAt = new()
    {
        Anchored = new Anchored { Length = 1 },
        Position = new Position { X = 1 },
    };

    static readonly RareMover RareAt = new() { Position = new Position { X = 1 } };

    [Test]
    public async Task A_positional_bundle_spawns_each_of_its_members()
    {
        using var world = TestWorlds.Create();

        var glider = world.Create(new Glider(new Position { X = 2 }, new Velocity { Y = 3 }));

        await Assert
            .That((world.Get<Position>(glider).X, world.Get<Velocity>(glider).Y))
            .IsEqualTo((2f, 3f));
    }

    [Test]
    public async Task A_bundle_whose_requirement_follows_its_dependent_creates_when_deferred()
    {
        using var world = TestWorlds.Create();

        using (world.BeginDelivery())
            world.Create(TetheredAt);
        var buffer = world.RentBuffer(1, 0);
        buffer.Commands.Create(TetheredAt);
        world.Submit(buffer);
        world.Playback();

        await Assert.That(Holders<Anchored>(world)).Count().IsEqualTo(2);
    }

    [Test]
    public async Task A_bundle_installs_its_sparse_tag_in_every_creation_mode()
    {
        using var world = TestWorlds.Create();

        world.Create(RareAt);
        using (world.BeginDelivery())
            world.Create(RareAt);
        var buffer = world.RentBuffer(1, 0);
        buffer.Commands.Create(RareAt);
        world.Submit(buffer);
        world.Playback();

        var holders = Holders<Position>(world);
        await Assert.That(holders).Count().IsEqualTo(3);
        await Assert.That(holders.All(entity => world.Has<Rare>(entity))).IsTrue();
    }

    [Test]
    public async Task A_recorded_bundle_of_a_type_outside_the_registry_is_refused()
    {
        _ = TestWorlds.Registry;
        using var world = World.Create(Registry.Build(Downstream.Fixture.EcsModule.Module));
        var buffer = world.RentBuffer(1, 0);

        await Assert
            .That(() => buffer.Commands.Create(TetheredAt))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("outside this world's registry");
    }

    static List<Entity> Holders<T>(World world)
        where T : struct, IComponent
    {
        var type = TestWorlds.Registry.Get<T>().Index;
        return
        [
            .. world
                .archetypes.Where(a => a.Signature.Has(type))
                .SelectMany(a => a.Entities.Take(a.Count)),
        ];
    }
}
