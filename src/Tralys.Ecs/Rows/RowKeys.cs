using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

internal static class RowKeys
{
    public static bool HasPresenceMask(ComponentDescriptor descriptor) =>
        (descriptor.Traits & ComponentTraits.PresenceMask) != 0;

    public static bool HasReverseIndex(ComponentDescriptor descriptor) =>
        (descriptor.Traits & ComponentTraits.ReverseKeyIndex) != 0;

    public static void CheckKeyType<TKey>(ComponentDescriptor descriptor)
        where TKey : notnull
    {
        if (
            HasPresenceMask(descriptor)
            && (
                RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()
                || Unsafe.SizeOf<TKey>() is not (1 or 2 or 4 or 8)
            )
        )
            throw new NotSupportedException(
                $"{descriptor.Name}: a presence mask needs an integer or enum key."
            );
    }

    public static void CheckAdded<TKey>(ComponentDescriptor descriptor, in TKey key)
        where TKey : notnull
    {
        if (key is null)
            throw new ArgumentException($"{descriptor.Name}: a row's key cannot be null.");
        if (!HasPresenceMask(descriptor))
            return;
        CheckKeyType<TKey>(descriptor);
        _ = Bit(key);
    }

    public static ulong Bit<TKey>(in TKey key)
        where TKey : notnull =>
        TryBit(key, out var bit)
            ? bit
            : throw new InvalidOperationException($"Presence-mask key {key} is outside 0..63.");

    public static bool TryBit<TKey>(in TKey key, out ulong bit)
        where TKey : notnull
    {
        long value = Unsafe.SizeOf<TKey>() switch
        {
            1 => Unsafe.As<TKey, byte>(ref Unsafe.AsRef(in key)),
            2 => Unsafe.As<TKey, short>(ref Unsafe.AsRef(in key)),
            4 => Unsafe.As<TKey, int>(ref Unsafe.AsRef(in key)),
            _ => Unsafe.As<TKey, long>(ref Unsafe.AsRef(in key)),
        };
        bit = (ulong)value < 64 ? 1UL << (int)value : 0;
        return bit != 0;
    }

    public static InvalidOperationException NoReverseIndex(ComponentDescriptor descriptor) =>
        new(
            $"{descriptor.Name} has no reverse key index; declare it [Rows(ReverseKeyIndex = true)]."
        );
}
