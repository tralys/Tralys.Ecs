using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tralys.Ecs;

// The bytes no field covers, as [start, end) pairs in offset order. They hold whatever the stack did, so equal values may differ in them.
internal static class Padding
{
    public static bool SameData(ref byte a, ref byte b, int size, ReadOnlySpan<int> padding)
    {
        var from = 0;
        for (var i = 0; i < padding.Length; i += 2)
        {
            if (!SameBytes(ref a, ref b, from, padding[i]))
                return false;
            from = padding[i + 1];
        }
        return SameBytes(ref a, ref b, from, size);
    }

    static bool SameBytes(ref byte a, ref byte b, int from, int to) =>
        MemoryMarshal
            .CreateReadOnlySpan(ref Unsafe.Add(ref a, from), to - from)
            .SequenceEqual(
                MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref b, from), to - from)
            );
}
