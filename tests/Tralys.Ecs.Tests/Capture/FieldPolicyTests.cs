using System.Runtime.InteropServices;

namespace Tralys.Ecs.Tests;

public sealed class FieldPolicyTests
{
    sealed class Shift(double by) : IFieldRebaser
    {
        public void Rebase(FieldDescriptor field, Span<byte> value) =>
            MemoryMarshal.Write(value, MemoryMarshal.Read<double>(value) + by);
    }

    [Test]
    public async Task A_restore_defaults_skipped_fields_and_rebases_rebased_ones()
    {
        using var source = TestWorlds.Create();
        var entity = source.Create();
        source.Set(
            entity,
            new Cooldown
            {
                ReadyAt = 10,
                LocalTicket = 99,
                Charges = 3,
            }
        );
        var image = source.Capture([entity]);

        using var target = TestWorlds.Create();
        var restored = target
            .Restore(image, new RestoreOptions(Rebaser: new Shift(-4)))
            .Map(entity);
        var cooldown = target.Get<Cooldown>(restored);

        await Assert.That(cooldown.LocalTicket).IsEqualTo(0);
        await Assert.That(cooldown.Charges).IsEqualTo(3);
        await Assert.That(cooldown.ReadyAt).IsEqualTo(6);
    }

    [Test]
    public async Task A_policy_on_an_auto_property_backing_field_applies_at_restore()
    {
        using var source = TestWorlds.Create();
        var entity = source.Create();
        source.Set(entity, new Scanner { LastPing = 7, Range = 9 });
        var image = source.Capture([entity]);

        using var target = TestWorlds.Create();
        var scanner = target.Get<Scanner>(target.Restore(image).Map(entity));

        await Assert.That((scanner.LastPing, scanner.Range)).IsEqualTo((0, 9));
    }

    [Test]
    public async Task An_auto_property_without_a_policy_is_in_the_field_table()
    {
        var fields = TestWorlds.Registry.Get<Beacon>().Fields.Select(field => field.Name);

        await Assert.That(fields).IsEquivalentTo(["Range"]);
    }

    [Test]
    public async Task A_policy_on_an_inline_array_component_applies_to_every_element()
    {
        using var source = TestWorlds.Create();
        var entity = source.Create();
        var deadlines = new Deadlines();
        deadlines[0] = 10;
        deadlines[2] = 30;
        source.Set(entity, deadlines);

        using var target = TestWorlds.Create();
        var restored = target
            .Restore(source.Capture([entity]), new RestoreOptions(Rebaser: new Shift(-4)))
            .Map(entity);
        var rebased = target.Get<Deadlines>(restored);

        await Assert.That((rebased[0], rebased[1], rebased[2])).IsEqualTo((6, -4, 26));
    }

    [Test]
    public async Task A_fixed_buffer_is_in_the_field_table_with_its_whole_size()
    {
        var fields = TestWorlds
            .Registry.Get<Digits>()
            .Fields.Select(f => (f.Name, f.Offset, f.Size));

        await Assert.That(fields).IsEquivalentTo([("Length", 0, 4), ("Values", 4, 10)]);
    }

    sealed class Refuse : IFieldRebaser
    {
        public void Rebase(FieldDescriptor field, Span<byte> value) =>
            throw new InvalidOperationException("refused");
    }

    [Test]
    public async Task A_rebaser_that_throws_leaves_the_target_world_untouched()
    {
        using var source = TestWorlds.Create();
        var first = source.Create();
        source.Set(first, new Cooldown { ReadyAt = 1 });
        var second = source.Create();
        source.Set(second, new Cooldown { ReadyAt = 2 });
        var image = source.Capture([first, second]);

        using var target = TestWorlds.Create();
        var threw = false;
        try
        {
            target.Restore(image, new RestoreOptions(Rebaser: new Refuse()));
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        var next = target.Create();

        await Assert.That(threw).IsTrue();
        await Assert.That(next.Index).IsEqualTo(1u);
    }
}
