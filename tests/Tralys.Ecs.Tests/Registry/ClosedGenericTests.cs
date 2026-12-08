namespace Tralys.Ecs.Tests;

public sealed class ClosedGenericTests
{
    [Test]
    public async Task Two_instantiations_of_one_generic_component_are_two_types()
    {
        var ofInt = TestWorlds.Registry.Get<Sent<int>>();
        var ofPosition = TestWorlds.Registry.Get<Sent<Position>>();
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, new Sent<int> { Payload = 4, Count = 1 });
        world.Set(
            entity,
            new Sent<Position>
            {
                Payload = new Position { X = 2 },
                Count = 2,
            }
        );

        await Assert.That(ofInt.Index).IsNotEqualTo(ofPosition.Index);
        await Assert.That(world.Get<Sent<int>>(entity).Count).IsEqualTo(1);
        await Assert.That(world.Get<Sent<Position>>(entity).Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_closed_instance_names_a_field_of_its_type_parameter_by_the_type_argument()
    {
        var payload = TestWorlds.Registry.Get<Sent<int>>().Fields[0];
        var value = TestWorlds.Registry.Get<Health>().Fields[0];

        await Assert.That(payload.TypeName).IsEqualTo(value.TypeName);
    }

    [Test]
    public async Task A_closed_instance_of_another_assembly_s_generic_with_an_auto_property_names_its_field_by_the_type_argument()
    {
        var item = TestWorlds
            .Registry.Get<Downstream.Fixture.Crate<Position>>()
            .Fields.Single(f => f.Name == "Item");
        var position = TestWorlds.Registry.Get<Sent<Position>>().Fields[0];

        await Assert.That(item.TypeName).IsEqualTo(position.TypeName);
    }
}
