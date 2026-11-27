namespace Tralys.Ecs.Generated;

/// <summary>The runtime entry points generated code calls. Hand-written code uses the generated typed accessors and the <see cref="World"/>
/// API instead.</summary>
public static class Plumbing
{
    /// <summary>Opens a run for <paramref name="system"/> unless one is already open, as when a scheduler or another system's run called in.</summary>
    [Effect(Effects.Mutates)]
    public static SystemRunScope EnsureSystemRun(World world, SystemId system) =>
        world.EnsureSystemRun(system);

    /// <summary>The descriptor of <typeparamref name="T"/> built from its generated metadata, once per type in a generated module.</summary>
    [Effect(Effects.None)]
    public static ComponentDescriptor CreateDescriptor<T>(ComponentInfo info)
        where T : struct => ComponentDescriptor.Create<T>(info);

    /// <summary>The world <paramref name="lookup"/> is bound to, behind the generated typed index accessors.</summary>
    [Effect(Effects.None)]
    public static World WorldOf<T>(IndexLookup<T> lookup)
        where T : struct, IComponent => lookup.World;

    /// <summary>The unique index at position <paramref name="ordinal"/> among <typeparamref name="TComponent"/>'s declared indexes, behind its generated accessor.</summary>
    [Effect(Effects.None)]
    public static UniqueIndex<TKey> UniqueIndexOf<TComponent, TKey>(World world, int ordinal)
        where TComponent : struct, IComponent
        where TKey : notnull => world.UniqueIndexOf<TComponent, TKey>(ordinal);

    /// <summary>The multi index at position <paramref name="ordinal"/> among <typeparamref name="TComponent"/>'s declared indexes, behind its generated accessor.</summary>
    [Effect(Effects.None)]
    public static MultiIndex<TKey> MultiIndexOf<TComponent, TKey>(World world, int ordinal)
        where TComponent : struct, IComponent
        where TKey : notnull => world.MultiIndexOf<TComponent, TKey>(ordinal);

    /// <summary>The ordered index at position <paramref name="ordinal"/> among <typeparamref name="TComponent"/>'s declared indexes, behind its generated accessor.</summary>
    [Effect(Effects.None)]
    public static OrderedIndex<TKey> OrderedIndexOf<TComponent, TKey>(World world, int ordinal)
        where TComponent : struct, IComponent
        where TKey : notnull => world.OrderedIndexOf<TComponent, TKey>(ordinal);

    /// <summary>The value of <typeparamref name="T"/> on <paramref name="entity"/>'s parent, for generated <see cref="Parent{T}"/> terms.</summary>
    [Effect(Effects.None)]
    public static Parent<T> ParentTerm<T>(in ChunkView chunk, Entity entity)
        where T : struct, IComponent => chunk.world.ParentTerm<T>(entity);

    /// <summary>The keyed rows of <typeparamref name="TRow"/> on <paramref name="entity"/>, behind the generated per-row-type accessor
    /// such as <c>world.EffectRows(entity)</c>. Reading never creates storage.</summary>
    [Effect(Effects.None)]
    public static Rows<TKey, TRow> Rows<TKey, TRow>(World world, Entity entity)
        where TKey : notnull
        where TRow : struct, IRow<TKey> => world.Rows<TKey, TRow>(entity);

    /// <summary>As <see cref="Rows{TKey, TRow}(World, Entity)"/>, behind <c>entity.EffectRows()</c>; for <c>default(WorldEntity)</c>, rows
    /// bound to no world.</summary>
    [Effect(Effects.None)]
    public static Rows<TKey, TRow> Rows<TKey, TRow>(WorldEntity entity)
        where TKey : notnull
        where TRow : struct, IRow<TKey> =>
        entity.World is null ? default : entity.World.Rows<TKey, TRow>(entity.Entity);

    /// <summary>The recorded form of <see cref="Rows{TKey, TRow}(World, Entity)"/>, behind <c>commands.EffectRows(entity)</c>.</summary>
    [Effect(Effects.None)]
    public static CommandRows<TKey, TRow> Rows<TKey, TRow>(Commands commands, Entity entity)
        where TKey : notnull
        where TRow : struct, IRow<TKey> => commands.Rows<TKey, TRow>(entity);

    /// <summary>The rows the query visits in <paramref name="chunk"/>, one bit per row, as the chunk opened; pass each to <see cref="Visits"/>.</summary>
    [Effect(Effects.None)]
    public static ulong RowMask(in ChunkView chunk) => chunk.RowMask;

    /// <summary>False for a row of <see cref="RowMask"/> whose entity has since recorded a change that takes it out of the query, or whose
    /// ancestor has recorded a destroy or detach.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static bool Visits(in ChunkView chunk, int row) => chunk.Visits(row);

    /// <summary>Whether <paramref name="row"/>'s entity has recorded changes storage does not show yet; its value terms then read through
    /// <see cref="Overlay"/>.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static bool Pending(in ChunkView chunk, int row) => chunk.IsPending(row);

    /// <summary>What a <see cref="Pending"/> row's recorded changes say of value term <paramref name="term"/>: -1 nothing, so storage
    /// decides; 0 absent or disabled; 1 present, read through <see cref="Overlaid{T}"/>.</summary>
    [Effect(Effects.None)]
    public static int Overlay(in ChunkView chunk, int term, int row) => chunk.Overlay(term, row);

    /// <summary>Value term <paramref name="term"/> of a row <see cref="Overlay"/> reports present. When <paramref name="recorded"/>, the
    /// value lives in the recorded change, whose apply stamps it; otherwise it is in storage, at sparse <paramref name="slot"/>, or -1 for a
    /// column.</summary>
    [Effect(Effects.None)]
    public static ref T Overlaid<T>(
        in ChunkView chunk,
        int term,
        int row,
        out bool recorded,
        out int slot
    )
        where T : struct => ref chunk.Overlaid<T>(term, row, out recorded, out slot);

    /// <summary>The column of value term <paramref name="term"/>, or an empty span when the archetype lacks it.</summary>
    [Effect(Effects.None)]
    public static Span<T> Column<T>(in ChunkView chunk, int term) => chunk.Column<T>(term);

    /// <summary>The column of value term <paramref name="term"/> for writing; pass each written row that <see cref="Owes{T}(in TrackedSpan{T}, in T, in T)"/>
    /// to <see cref="Release{T}(in TrackedSpan{T}, int, ref T, bool, in T)"/>.</summary>
    [Effect(Effects.None)]
    public static TrackedSpan<T> Tracked<T>(in ChunkView chunk, int term)
        where T : struct, IMutableComponent => chunk.Tracked<T>(term);

    /// <summary>Whether value term <paramref name="term"/> is present and enabled on <paramref name="row"/>.</summary>
    [Effect(Effects.None)]
    public static bool HasRow(in ChunkView chunk, int term, int row) => chunk.HasRow(term, row);

    /// <summary>The sparse storage of value term <paramref name="term"/>.</summary>
    [Effect(Effects.None)]
    public static SparseTerm<T> Sparse<T>(in ChunkView chunk, int term)
        where T : struct, IComponent => chunk.Sparse<T>(term);

    /// <summary>Adds <paramref name="row"/>'s entity to the snapshot of a collect-then-act run.</summary>
    [Effect(Effects.None)]
    public static void Collect(in ChunkView chunk, int row) => chunk.Collect(row);

    /// <summary>A writable ref to <paramref name="row"/>'s value that stamps nothing until the row is released.</summary>
    [Effect(Effects.None)]
    public static ref T Unstamped<T>(in TrackedSpan<T> span, int row)
        where T : struct, IMutableComponent => ref span.Unstamped(row);

    /// <summary><paramref name="value"/> as a release of the span's rows will compare it, or <c>default</c> when a release has nothing to
    /// compare.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static T Before<T>(in TrackedSpan<T> span, in T value)
        where T : struct, IMutableComponent => WriteScope.Before(span.Compares, in value);

    /// <summary>Whether releasing a row whose value went from <paramref name="before"/> to <paramref name="value"/> has work to do; the
    /// rows it is false for need no call.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static bool Owes<T>(in TrackedSpan<T> span, in T before, in T value)
        where T : struct, IMutableComponent =>
        WriteScope.Owes(span.Compares, false, in before, in value, out _);

    /// <summary>If <paramref name="row"/>'s value differs from <paramref name="before"/>, frees replaced buffers, stamps it and moves its
    /// index entries; a <paramref name="recorded"/> value, held by a waiting change, is marked for that change's apply instead.</summary>
    [Effect(Effects.Mutates)]
    public static void Release<T>(
        in TrackedSpan<T> span,
        int row,
        ref T value,
        bool recorded,
        in T before
    )
        where T : struct, IMutableComponent => span.Release(row, ref value, recorded, in before);

    /// <summary>The entity's value, or a null ref with <paramref name="slot"/> -1 when it has none.</summary>
    [Effect(Effects.None)]
    public static ref T Find<T>(in SparseTerm<T> term, Entity entity, out int slot)
        where T : struct, IComponent => ref term.FindSlot(entity, out slot);

    /// <summary><paramref name="value"/> as a release of the term's values will compare it, or <c>default</c> when a release has nothing
    /// to compare.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static T Before<T>(in SparseTerm<T> term, in T value)
        where T : struct, IComponent => WriteScope.Before(term.Compares, in value);

    /// <summary>Whether releasing a value that went from <paramref name="before"/> to <paramref name="value"/> has work to do; the values
    /// it is false for need no call.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static bool Owes<T>(in SparseTerm<T> term, in T before, in T value)
        where T : struct, IComponent =>
        WriteScope.Owes(term.Compares, false, in before, in value, out _);

    /// <summary>If the value in <paramref name="slot"/> differs from <paramref name="before"/>, frees replaced buffers, stamps it and moves
    /// its index entries; a <paramref name="recorded"/> value of <paramref name="entity"/>, held by a waiting change, is marked for that
    /// change's apply instead.</summary>
    [Effect(Effects.Mutates)]
    public static void Release<T>(
        in SparseTerm<T> term,
        int slot,
        ref T value,
        bool recorded,
        Entity entity,
        in T before
    )
        where T : struct, IComponent => term.Release(slot, ref value, recorded, entity, in before);

    /// <summary>An optional term over <paramref name="value"/>; a null ref makes it empty.</summary>
    [Effect(Effects.None)]
    public static Optional<T> Optional<T>(ref readonly T value)
        where T : struct, IDeclared => new(in value);

    /// <summary>A writable optional term over <paramref name="value"/>; a null ref makes it empty.</summary>
    [Effect(Effects.None)]
    public static OptionalRef<T> OptionalRef<T>(ref T value)
        where T : struct, IMutableComponent => new(ref value);
}
