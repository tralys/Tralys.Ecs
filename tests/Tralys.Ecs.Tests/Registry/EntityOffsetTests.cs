using System.Runtime.CompilerServices;

namespace Tralys.Ecs.Tests;

public sealed class EntityOffsetTests
{
    [Test]
    public async Task Every_inline_array_element_has_its_own_entity_offset()
    {
        var squad = new Squad();
        for (var i = 0; i < 4; i++)
            squad.Members[i] = new Entity((uint)i + 1, 7);

        var read = new List<Entity>();
        foreach (var offset in TestWorlds.Registry.Get<Squad>().EntityRefOffsets)
            read.Add(
                Unsafe.As<byte, Entity>(
                    ref Unsafe.Add(ref Unsafe.As<Squad, byte>(ref squad), offset)
                )
            );

        await Assert
            .That(read)
            .IsEquivalentTo([
                squad.Members[0],
                squad.Members[1],
                squad.Members[2],
                squad.Members[3],
            ]);
    }

    [Test]
    public async Task A_nested_struct_field_has_its_entity_offset()
    {
        var escort = new Escort
        {
            Ward = new Ward { Rank = 3, Charge = new Entity(9, 2) },
        };

        var read = new List<Entity>();
        foreach (var offset in TestWorlds.Registry.Get<Escort>().EntityRefOffsets)
            read.Add(
                Unsafe.As<byte, Entity>(
                    ref Unsafe.Add(ref Unsafe.As<Escort, byte>(ref escort), offset)
                )
            );

        await Assert.That(read).IsEquivalentTo([escort.Ward.Charge]);
    }

    [Test]
    public async Task Every_stored_entity_has_one_offset_however_its_field_is_declared()
    {
        var one = new Entity(1, 7);
        var two = new Entity(2, 7);
        var three = new Entity(3, 7);
        var trio = new Trio();
        trio[0] = one;
        trio[1] = two;
        trio[2] = three;
        IOwned heirloom = new Heirloom(one) { Heir = two };
        heirloom.Owner = three;

        await Assert.That(Read(trio)).IsEquivalentTo([one, two, three]);
        await Assert.That(Read(new Claim { By = new(one) })).IsEquivalentTo([one]);
        await Assert.That(Read((Heirloom)heirloom)).IsEquivalentTo([one, two, three]);
        await Assert.That(Read(new Either { Foe = one })).IsEquivalentTo([one]);
    }

    static List<Entity> Read<T>(T value)
        where T : struct
    {
        var read = new List<Entity>();
        foreach (var offset in TestWorlds.Registry.Get<T>().EntityRefOffsets)
            read.Add(
                Unsafe.As<byte, Entity>(ref Unsafe.Add(ref Unsafe.As<T, byte>(ref value), offset))
            );
        return read;
    }
}
