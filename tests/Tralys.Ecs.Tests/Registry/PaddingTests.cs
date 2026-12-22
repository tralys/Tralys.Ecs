using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tralys.Ecs.Layouts;

namespace Tralys.Ecs.Tests;

public sealed class PaddingTests
{
    // The value with every byte its fields leave uncovered set to fill, as an uninitialized local may hold it.
    static T Dirty<T>(T value, byte fill)
        where T : struct
    {
        var bytes = MemoryMarshal.CreateSpan(ref Unsafe.As<T, byte>(ref value), Unsafe.SizeOf<T>());
        var padding = TestWorlds.Registry.Get<T>().Padding;
        if (padding.Length == 0)
            throw new InvalidOperationException($"{typeof(T).Name} has no padding.");
        for (var i = 0; i < padding.Length; i += 2)
            bytes[padding[i]..padding[i + 1]].Fill(fill);
        return value;
    }

    [Test]
    public async Task Padding_is_what_no_field_covers_through_nested_structs()
    {
        var registry = TestWorlds.Registry;

        await Assert.That(registry.Get<Gauge>().Padding).IsEquivalentTo([1, 8, 17, 24]);
        await Assert
            .That(registry.Get<Toothed>().Padding)
            .IsEquivalentTo([1, 8, 9, 16, 25, 32, 41, 48]);
        await Assert.That(registry.Get<Opaque>().Padding).IsEmpty();
        await Assert.That(PaddedBytes(registry.Get<Dated>())).IsEqualTo(7 + 4 + 7);
        await Assert.That(registry.Get<Position>().Padding).IsEmpty();
    }

    // DateTimeOffset's own layout belongs to the framework, so only how much of it is padding is known: 16 bytes hold 12.
    static int PaddedBytes(ComponentDescriptor descriptor)
    {
        var bytes = 0;
        for (var i = 0; i < descriptor.Padding.Length; i += 2)
            bytes += descriptor.Padding[i + 1] - descriptor.Padding[i];
        return bytes;
    }

    [Test]
    public async Task Writing_an_equal_value_with_other_padding_is_no_change()
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        var other = world.Create();
        var gauge = new Gauge { Kind = 1, Value = 2 };
        var rate = new Rates { Kind = 1, Value = 2 };
        var reading = new Reading { Slot = 1, Value = 2 };
        world.Set(entity, gauge);
        world.Relate(entity, other, rate);
        world.ReadingRows(entity).Set(reading);
        world.AdvanceVersion();
        var before = Versions(world, entity);

        world.Set(entity, Dirty(gauge, 0xAA));
        world.Relate(entity, other, Dirty(rate, 0xAA));
        world.ReadingRows(entity).Set(Dirty(reading, 0xAA));

        await Assert.That(Versions(world, entity)).IsEqualTo(before);
    }

    static (ulong, ulong, ulong) Versions(World world, Entity entity) =>
        (
            world.Changes.VersionOf<Gauge>(entity),
            world.Changes.RelatedVersionOf<Rates>(entity),
            world.Changes.VersionOf<byte, Reading>(entity, 1)
        );

    static CaptureImage Captured(byte fill)
    {
        using var world = TestWorlds.Create();
        var entity = world.Create();
        world.Set(entity, Dirty(new Gauge { Kind = 1 }, fill));
        var samples = world.Buffers<Notch>().Allocate(2);
        var held = world.Buffers<Notch>().Get(samples);
        MemoryMarshal.AsBytes(held).Fill(fill);
        foreach (ref var notch in held)
        {
            notch.Kind = 1;
            WidthOf(ref notch) = 2;
        }
        world.Set(entity, new Samples { Notches = samples });
        return world.Capture([entity]);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "width")]
    static extern ref long WidthOf(ref Notch notch);

    [Test]
    public async Task Equal_worlds_write_equal_images_whatever_their_padding_holds()
    {
        using var clean = new MemoryStream();
        using var dirty = new MemoryStream();

        Captured(0).Write(clean);
        Captured(0xAA).Write(dirty);

        await Assert.That(dirty.ToArray().SequenceEqual(clean.ToArray())).IsTrue();
    }
}
