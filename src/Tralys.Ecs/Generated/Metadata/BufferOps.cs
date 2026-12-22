namespace Tralys.Ecs.Generated;

/// <summary>Frees, copies and reallocates the buffer behind one buffer-handle field; emitted by the generator beside each buffer-handle
/// offset.</summary>
public readonly unsafe struct BufferOps
{
    [Effect(Effects.Mutates)]
    readonly delegate* <World, ref byte, void> free;

    [Effect(Effects.None)]
    readonly delegate* <World, ref byte, byte[]?> copy;

    [Effect(Effects.Mutates)]
    readonly delegate* <World, ReadOnlySpan<byte>, ref byte, void> allocate;
    internal readonly int ElementSize;

    // Equal for two fields whose handles index the same arena, so the same slot and generation name the same buffer.
    internal readonly int HandleType;
    internal readonly bool HoldsEntities;
    readonly int[] elementPadding;

    BufferOps(
        delegate* <World, ref byte, void> free,
        delegate* <World, ref byte, byte[]?> copy,
        delegate* <World, ReadOnlySpan<byte>, ref byte, void> allocate,
        int elementSize,
        int handleType,
        bool holdsEntities,
        int[] elementPadding
    )
    {
        this.free = free;
        this.copy = copy;
        this.allocate = allocate;
        ElementSize = elementSize;
        HandleType = handleType;
        HoldsEntities = holdsEntities;
        this.elementPadding = elementPadding;
    }

    /// <summary>The operations of buffer-handle type <typeparamref name="THandle"/>; generated metadata emits one per buffer-handle field.</summary>
    public static BufferOps For<THandle>()
        where THandle : struct, IOwnedBuffer => For<THandle>([]);

    /// <summary>As <see cref="For{THandle}()"/> for elements whose layout leaves <paramref name="elementPadding"/> between or after their
    /// fields, as <see cref="FieldBytes{T}.Padding"/> finds it.</summary>
    public static BufferOps For<THandle>(int[] elementPadding)
        where THandle : struct, IOwnedBuffer =>
        new(
            &Free<THandle>,
            &Copy<THandle>,
            &Allocate<THandle>,
            THandle.ElementSize,
            HandleTypeOf<THandle>.Id,
            typeof(THandle) == typeof(BufferHandle<Entity>),
            elementPadding
        );

    static int handleTypes;

    static class HandleTypeOf<THandle>
    {
        public static readonly int Id = Interlocked.Increment(ref handleTypes);
    }

    static void Free<THandle>(World world, ref byte handle)
        where THandle : struct, IOwnedBuffer => THandle.Free(world, ref handle);

    static byte[]? Copy<THandle>(World world, ref byte handle)
        where THandle : struct, IOwnedBuffer => THandle.Copy(world, ref handle);

    static void Allocate<THandle>(World world, ReadOnlySpan<byte> contents, ref byte handle)
        where THandle : struct, IOwnedBuffer => THandle.Allocate(world, contents, ref handle);

    internal void Free(World world, ref byte handle) => free(world, ref handle);

    // A copy goes into an image, whose bytes may be written out.
    internal byte[]? Copy(World world, ref byte handle)
    {
        var contents = copy(world, ref handle);
        if (contents is null || elementPadding.Length == 0)
            return contents;
        for (var element = 0; element < contents.Length; element += ElementSize)
        {
            for (var i = 0; i < elementPadding.Length; i += 2)
                contents
                    .AsSpan(element + elementPadding[i], elementPadding[i + 1] - elementPadding[i])
                    .Clear();
        }
        return contents;
    }

    internal bool SameContents(byte[] a, byte[] b)
    {
        if (a.Length != b.Length)
            return false;
        if (elementPadding.Length == 0)
            return a.AsSpan().SequenceEqual(b);
        for (var element = 0; element < a.Length; element += ElementSize)
        {
            if (!Padding.SameData(ref a[element], ref b[element], ElementSize, elementPadding))
                return false;
        }
        return true;
    }

    internal void Allocate(World world, ReadOnlySpan<byte> contents, ref byte handle) =>
        allocate(world, contents, ref handle);
}
