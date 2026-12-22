namespace Tralys.Ecs.Generated;

/// <summary>The runtime entry points generated code calls. Hand-written code uses the generated typed accessors and the <see cref="World"/>
/// API instead.</summary>
public static class Plumbing
{
    /// <summary>Opens a run for <paramref name="system"/> unless one is already open, as when a scheduler or another system's run called in.</summary>
    [Effect(Effects.Mutates)]
    public static SystemRunScope EnsureSystemRun(World world, SystemId system) =>
        world.EnsureSystemRun(system);

    /// <summary>Opens a run for <paramref name="system"/> as <see cref="EnsureSystemRun(World, SystemId)"/> does, and binds
    /// <paramref name="host"/>'s lookup fields to <paramref name="world"/>.</summary>
    [Effect(Effects.Mutates)]
    public static SystemRunScope EnsureSystemRun(World world, SystemId system, SystemBase host)
    {
        host.Bind(world);
        return world.EnsureSystemRun(system);
    }

    /// <summary>A description of <paramref name="builder"/>'s terms that no other build returns, so a generated query with <c>Changed</c>
    /// terms keeps watermarks of its own instead of sharing them with every query of equal terms.</summary>
    [Effect(Effects.None)]
    public static QueryDesc OwnDesc(QueryDescBuilder builder) => builder.BuildOwn();

    /// <summary>The descriptor of <typeparamref name="T"/> built from its generated metadata, once per type in a generated module.</summary>
    [Effect(Effects.None)]
    public static ComponentDescriptor CreateDescriptor<T>(ComponentInfo info)
        where T : struct => ComponentDescriptor.Create<T>(info);

    /// <summary>As <see cref="CreateDescriptor{T}(ComponentInfo)"/> for a type whose layout leaves <paramref name="padding"/> between or after
    /// its fields, as <see cref="FieldBytes{T}.Padding"/> finds it.</summary>
    [Effect(Effects.None)]
    public static ComponentDescriptor CreateDescriptor<T>(ComponentInfo info, int[] padding)
        where T : struct => ComponentDescriptor.Create<T>(info, padding);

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

    /// <summary>Whether <paramref name="row"/>'s entity has recorded changes storage does not show yet; pass it to each value term's read
    /// or edit.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static bool Pending(in ChunkView chunk, int row) => chunk.IsPending(row);

    /// <summary>The column of value term <paramref name="term"/>, or an empty span when the archetype lacks it.</summary>
    [Writes]
    [Effect(Effects.None)]
    public static Span<T> Column<T>(in ChunkView chunk, int term) => chunk.Column<T>(term);

    /// <summary>The column of value term <paramref name="term"/> for writing through <see cref="Edit{T}"/> or
    /// <see cref="FindEdit{T}(in TrackedSpan{T}, int, bool, out TermWrite{T})"/>.</summary>
    [Writes]
    [Effect(Effects.None)]
    public static TrackedSpan<T> Tracked<T>(in ChunkView chunk, int term)
        where T : struct, IMutableComponent => chunk.Tracked<T>(term);

    /// <summary>The sparse storage of value term <paramref name="term"/>.</summary>
    [Effect(Effects.None)]
    public static SparseTerm<T> Sparse<T>(in ChunkView chunk, int term)
        where T : struct, IComponent => chunk.Sparse<T>(term);

    /// <summary>Adds <paramref name="row"/>'s entity to the snapshot of a collect-then-act run.</summary>
    [Effect(Effects.None)]
    public static void Collect(in ChunkView chunk, int row) => chunk.Collect(row);

    /// <summary>Value term <paramref name="term"/> of <paramref name="row"/>, read from <paramref name="column"/> or, for a
    /// <see cref="Pending"/> row, as its waiting changes leave it.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static ref readonly T Get<T>(
        in ChunkView chunk,
        Span<T> column,
        int term,
        int row,
        bool pending
    )
        where T : struct => ref chunk.Get(column, term, row, pending);

    /// <summary>As <see cref="Get{T}"/> for an optional term: a null ref when the row lacks the component or holds it disabled.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static ref readonly T Find<T>(
        in ChunkView chunk,
        Span<T> column,
        int term,
        int row,
        bool pending
    )
        where T : struct => ref chunk.Find(column, term, row, pending);

    /// <summary>The entity's value of a sparse term, as its waiting changes leave it when <paramref name="pending"/>, or a null ref when it
    /// has none.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static ref readonly T Find<T>(in SparseTerm<T> term, Entity entity, bool pending)
        where T : struct, IComponent => ref term.Read(entity, pending);

    /// <summary>The writable value of <paramref name="row"/>, which stamps nothing until <see cref="Release{T}(in TrackedSpan{T}, int, ref T, in TermWrite{T})"/>;
    /// <paramref name="write"/> is what that release needs.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Writes]
    [Effect(Effects.None)]
    public static ref T Edit<T>(
        in TrackedSpan<T> span,
        int row,
        bool pending,
        out TermWrite<T> write
    )
        where T : struct, IMutableComponent => ref span.Open(row, pending, false, out write);

    /// <summary>As <see cref="Edit{T}"/> for an optional term: a null ref when the row lacks the component or holds it disabled.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Writes]
    [Effect(Effects.None)]
    public static ref T FindEdit<T>(
        in TrackedSpan<T> span,
        int row,
        bool pending,
        out TermWrite<T> write
    )
        where T : struct, IMutableComponent => ref span.Open(row, pending, true, out write);

    /// <summary>The entity's writable value of a sparse term, or a null ref when it has none; <paramref name="write"/> is what
    /// <see cref="Release{T}(in SparseTerm{T}, Entity, ref T, in TermWrite{T})"/> needs.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Writes]
    [Effect(Effects.None)]
    public static ref T FindEdit<T>(
        in SparseTerm<T> term,
        Entity entity,
        bool pending,
        out TermWrite<T> write
    )
        where T : struct, IComponent => ref term.Open(entity, pending, out write);

    /// <summary>Whether releasing a row opened as <paramref name="write"/> and now holding <paramref name="value"/> has work to do; the rows
    /// it is false for need no call.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static bool Owes<T>(in TrackedSpan<T> span, in TermWrite<T> write, in T value)
        where T : struct, IMutableComponent => span.Owes(in write, in value);

    /// <summary>As <see cref="Owes{T}(in TrackedSpan{T}, in TermWrite{T}, in T)"/> for a sparse term.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining
    )]
    [Effect(Effects.None)]
    public static bool Owes<T>(in SparseTerm<T> term, in TermWrite<T> write, in T value)
        where T : struct, IComponent => term.Owes(in write, in value);

    /// <summary>Frees replaced buffers, stamps <paramref name="row"/> and moves its index entries if its value changed, and reindexes it if
    /// its type's indexes were refreshed while the body ran; a value held by a waiting change is marked for that change's apply instead.</summary>
    [Writes]
    [Effect(Effects.Mutates)]
    public static void Release<T>(
        in TrackedSpan<T> span,
        int row,
        ref T value,
        in TermWrite<T> write
    )
        where T : struct, IMutableComponent => span.Release(row, ref value, in write);

    /// <summary>As <see cref="Release{T}(in TrackedSpan{T}, int, ref T, in TermWrite{T})"/> for <paramref name="entity"/>'s value of a
    /// sparse term.</summary>
    [Writes]
    [Effect(Effects.Mutates)]
    public static void Release<T>(
        in SparseTerm<T> term,
        Entity entity,
        ref T value,
        in TermWrite<T> write
    )
        where T : struct, IComponent => term.Release(entity, ref value, in write);

    /// <summary>An optional term over <paramref name="value"/>; a null ref makes it empty.</summary>
    [Effect(Effects.None)]
    public static Optional<T> Optional<T>(ref readonly T value)
        where T : struct, IDeclared => new(in value);

    /// <summary>A writable optional term over <paramref name="value"/>; a null ref makes it empty.</summary>
    [Writes]
    [Effect(Effects.None)]
    public static OptionalRef<T> OptionalRef<T>(ref T value)
        where T : struct, IMutableComponent => new(ref value);
}
