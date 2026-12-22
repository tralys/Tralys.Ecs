using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

/// <summary>One chunk of a query run: up to 64 consecutive rows of one archetype. <see cref="Rows"/> lists the rows the query visits, as
/// indices into the spans; rows filtered out by the query are skipped.</summary>
public ref struct ChunkView
{
    internal readonly World world;
    readonly CachedQuery query;
    readonly Archetype archetype;
    readonly ArchetypeMatch match;
    readonly int start;
    readonly CommandBuffer? buffer;
    readonly bool tracking;
    internal bool stopped;
    internal bool enumerated;

    internal ChunkView(
        CachedQuery query,
        scoped in Matched entry,
        int start,
        int count,
        ulong rows,
        int chunkIndex,
        int worker,
        CommandBuffer? buffer
    )
    {
        world = query.world;
        this.query = query;
        archetype = entry.Archetype;
        match = entry.Match;
        this.start = start;
        this.buffer = buffer;
        tracking = world.Tracking;
        Count = count;
        RowMask = rows;
        ChunkIndexInQuery = chunkIndex;
        Worker = worker;
    }

    /// <summary>The reads a kernel may make of the world the query runs on.</summary>
    public readonly WorldReader Reader => new(world);

    /// <summary>Rows in the chunk, visited or not; the length of its spans.</summary>
    public int Count { get; }

    /// <summary>The rows the query visits. Write <c>foreach (var row in chunk.Rows)</c>, not a loop to <see cref="Count"/>: a row whose entity
    /// the walk has since recorded out of the query is skipped.</summary>
    public readonly RowSet Rows => new(RowMask, Filter);

    internal ulong RowMask { get; }

    readonly RowFilter Filter => new(query, archetype, match, start);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly bool Visits(int row) => !Filter.Skips(row);

    /// <summary>The chunk's position in this run, counting chunks the query skipped. Commands recorded in a partitioned run play back in this order.</summary>
    public int ChunkIndexInQuery { get; }

    /// <summary>The executor worker running the chunk; 0 in a serial run.</summary>
    public int Worker { get; }

    /// <summary>The chunk's entities, one per row, visited or not.</summary>
    public readonly ReadOnlySpan<Entity> Entities => archetype.Entities.AsSpan(start, Count);

    /// <summary>This worker's command buffer in a partitioned run; a serial run changes structure through the world, so it has none.</summary>
    /// <exception cref="InvalidOperationException">The run is serial: change structure through the world, which records the change until
    /// the walk closes.</exception>
    public readonly Commands Commands => (buffer ?? throw SerialCommands()).Commands;

    static InvalidOperationException SerialCommands() =>
        new(
            "A serial run has no Commands; change structure through the World, which records the change until the walk closes."
        );

    /// <summary>The chunk's position and worker.</summary>
    public readonly ChunkContext Context => new(world, ChunkIndexInQuery, Worker);

    /// <summary>Ends a serial kernel run after this chunk.</summary>
    /// <exception cref="InvalidOperationException">The run is parallel, so which chunks had run would depend on the workers; or the chunk
    /// comes from a <c>foreach</c> over the query, which ends with <c>break</c>.</exception>
    public void Stop()
    {
        if (buffer is not null)
            throw new InvalidOperationException(
                "A parallel run cannot stop early, since which chunks had run would depend on the workers; filter the rows or make the query serial."
            );
        if (enumerated)
            throw new InvalidOperationException(
                "A foreach over a query cannot be stopped from its chunk; break out of the loop instead."
            );
        stopped = true;
    }

    /// <summary>Whether the chunk's archetype holds <typeparamref name="T"/>, enabled or not; false for a sparse type.</summary>
    public readonly bool Has<T>()
        where T : struct, IComponent => archetype.Signature.Has(ComponentType<T>.Index);

    /// <summary>The column of <typeparamref name="T"/> for reading, as stored: a value recorded for a row's entity since is read through the
    /// world. Throws <see cref="InvalidOperationException"/> when the archetype lacks it.</summary>
    public readonly ReadOnlySpan<T> Read<T>()
        where T : struct, IComponent => ColumnOf<T>();

    /// <summary>The column of <typeparamref name="T"/> for writing through <see cref="TrackedSpan{T}.Edit"/>, which stamps a row and moves
    /// its index entries only if its value changed. The query must declare <typeparamref name="T"/> with <c>Write</c> or
    /// <c>OptionalWrite</c>. It holds stored values: a value recorded for a row's entity since is written through the world.</summary>
    [Writes]
    public readonly TrackedSpan<T> Write<T>()
        where T : struct, IMutableComponent
    {
        CheckDeclaredWrite<T>();
        var type = ComponentType<T>.Index;
        return Tracked<T>(ColumnOf<T>(), archetype.TrackedSlot(type), archetype.EnableSlot(type));
    }

    /// <summary>Writes that stamp nothing; consumers never see them as changes. Not for indexed or buffer-owning types, whose writes must be
    /// released through <see cref="Write{T}"/>. It writes stored values only: a value recorded for a row's entity since ignores the write
    /// and replaces it when it applies.</summary>
    [Writes]
    public readonly Span<T> WriteUntracked<T>()
        where T : struct, IMutableComponent
    {
        CheckDeclaredWrite<T>();
        var type = ComponentType<T>.Index;
        if (world.layout.IndexBase[type] >= 0 || world.layout.OwnsBuffers[type])
            throw new InvalidOperationException(
                $"{typeof(T).Name} is indexed or owns buffers, so an untracked write would skip its index or leak a buffer; write it with Write<{typeof(T).Name}>()."
            );
        return ColumnOf<T>();
    }

    /// <summary>Whether <paramref name="row"/> holds <typeparamref name="T"/> enabled, counting what has been recorded for its entity since:
    /// false when it lacks it or <typeparamref name="T"/> is sparse, true when it is not enableable.</summary>
    public readonly bool IsEnabled<T>(int row)
        where T : struct, IComponent
    {
        var type = ComponentType<T>.Index;
        if (archetype.IsPending(start + row))
            return world.layout.Class[type] is StorageClass.Column or StorageClass.SignatureTag
                && world.IsPresent(archetype.Entities[start + row], type);
        var at = archetype.IndexOf(type);
        if (at < 0)
            return false;
        var enable = archetype.SlotAt(at).Enable;
        return enable < 0 || archetype.IsEnabled(enable, start + row);
    }

    /// <summary>The world's sparse storage of <typeparamref name="T"/>; throws <see cref="InvalidOperationException"/> when it is not stored sparse.</summary>
    public readonly SparseTerm<T> Sparse<T>()
        where T : struct, IComponent => SparseOf<T>(world.registry.IndexOf<T>());

    internal readonly Span<T> Column<T>(int term)
    {
        var column = match.Column[term];
        return column < 0 ? default : archetype.Values<T>(column).AsSpan(start, Count);
    }

    internal readonly TrackedSpan<T> Tracked<T>(int term)
        where T : struct, IMutableComponent =>
        Tracked<T>(Column<T>(term), match.Tracked[term], match.Enable[term]);

    internal readonly bool HasRow(int term, int row)
    {
        if (!match.Present[term])
            return false;
        var enable = match.Enable[term];
        return enable < 0 || archetype.IsEnabled(enable, start + row);
    }

    internal readonly SparseTerm<T> Sparse<T>(int term)
        where T : struct, IComponent => SparseOf<T>(query.shape.Types[term]);

    internal readonly bool IsPending(int row) => archetype.IsPending(start + row);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly ref readonly T Get<T>(Span<T> column, int term, int row, bool pending)
        where T : struct
    {
        if (pending)
        {
            ref var waiting = ref Waiting<T>(term, row);
            if (!Unsafe.IsNullRef(ref waiting))
                return ref waiting;
        }
        return ref column[row];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly ref readonly T Find<T>(Span<T> column, int term, int row, bool pending)
        where T : struct
    {
        if (pending)
            return ref Waiting<T>(term, row);
        return ref HasRow(term, row) ? ref column[row] : ref Unsafe.NullRef<T>();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    readonly ref T Waiting<T>(int term, int row)
        where T : struct =>
        ref world.Locate<T>(archetype.Entities[start + row], query.shape.Types[term], out _);

    internal readonly void Collect(int row) => query.AddToSnapshot(Entities[row]);

    readonly Span<T> ColumnOf<T>()
        where T : struct
    {
        var type = ComponentType<T>.Index;
        var column = archetype.ColumnSlot(type);
        if (column < 0)
            throw new InvalidOperationException(
                world.layout.Class[type] == StorageClass.Sparse
                    ? $"{typeof(T).Name} is sparse, so no chunk has a column for it; read it through Sparse<{typeof(T).Name}>()."
                    : $"This chunk's archetype has no {typeof(T).Name} column."
            );
        return archetype.Values<T>(column).AsSpan(start, Count);
    }

    readonly TrackedSpan<T> Tracked<T>(Span<T> values, int tracked, int enable)
        where T : struct, IMutableComponent =>
        new(
            values,
            archetype,
            start,
            tracking || buffer is null ? tracked : -1,
            enable,
            world,
            buffer
        );

    readonly SparseTerm<T> SparseOf<T>(int type)
        where T : struct, IComponent
    {
        var slot = world.layout.SparseSlot[type];
        if (slot < 0)
            throw new InvalidOperationException($"{typeof(T).Name} is not stored sparse.");
        var storage = Unsafe.As<SparseStorage<T>>(world.sparse[slot]);
        return new SparseTerm<T>(
            storage,
            (tracking || buffer is null) && world.registry[type].IsStamped,
            world,
            buffer
        );
    }

    readonly void CheckDeclaredWrite<T>()
        where T : struct
    {
        var type = ComponentType<T>.Index;
        foreach (var term in query.desc.Terms)
        {
            if (term.Write && term.Key.Index == type)
                return;
        }
        throw new InvalidOperationException(
            $"The query does not declare a write of {typeof(T).Name}; build it with Write<{typeof(T).Name}>() or OptionalWrite<{typeof(T).Name}>()."
        );
    }
}

/// <summary>Where a query body is running: the chunk's position and the worker running it.</summary>
public readonly ref struct ChunkContext
{
    readonly World world;

    internal ChunkContext(World world, int chunkIndex, int worker)
    {
        this.world = world;
        ChunkIndex = chunkIndex;
        Worker = worker;
    }

    /// <summary>The reads a body may make of the world the query runs on.</summary>
    public WorldReader Reader => new(world);

    /// <summary>The chunk's position in the run, counting chunks the query skipped.</summary>
    public int ChunkIndex { get; }

    /// <summary>The executor worker running the chunk; 0 in a serial run.</summary>
    public int Worker { get; }
}

/// <summary>A chunk's column of <typeparamref name="T"/>. The indexer reads; <see cref="Edit"/> writes one row and, on dispose, stamps it
/// and moves its index entries only if its value changed.</summary>
[Borrow(WalkOnly = true)]
public readonly ref struct TrackedSpan<T>
    where T : struct, IMutableComponent
{
    readonly Span<T> values;
    readonly Archetype archetype;
    readonly int start;
    readonly int tracked;
    readonly int enable;
    readonly World world;
    readonly CommandBuffer? buffer;
    readonly bool compares;
    readonly ref readonly int refreshes;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal TrackedSpan(
        Span<T> values,
        Archetype archetype,
        int start,
        int tracked,
        int enable,
        World world,
        CommandBuffer? buffer
    )
    {
        this.values = values;
        this.archetype = archetype;
        this.start = start;
        this.tracked = tracked;
        this.enable = enable;
        this.world = world;
        this.buffer = buffer;
        var type = ComponentType<T>.Index;
        // Not the slot: a row whose component is only recorded is compared though its archetype has no column.
        compares =
            ((buffer is null || world.Tracking) && world.registry[type].IsStamped)
            || world.layout.IndexBase[type] >= 0
            || world.layout.OwnsBuffers[type];
        refreshes = ref world.RefreshCounter(type, buffer is null);
    }

    /// <summary>Rows in the chunk, visited or not.</summary>
    public int Length => values.Length;

    /// <summary>Whether writes through this span are stamped: the type is tracked and no untracked scope is open.</summary>
    public bool Tracks => tracked >= 0 && (buffer is not null || world.Tracking);

    /// <summary>The value at <paramref name="row"/>, read-only.</summary>
    public ref readonly T this[int row] => ref values[row];

    /// <summary>A write to <paramref name="row"/>, through the value its entity recorded when it has one; dispose it to stamp the row and
    /// move its index entries if the value changed.</summary>
    public ColumnEdit<T> Edit(int row)
    {
        ref var value = ref Open(row, archetype.IsPending(start + row), false, out var write);
        return new ColumnEdit<T>(world, Slot(row, ref value, write.Recorded, write.Refreshes));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T Open(int row, bool pending, bool optional, out TermWrite<T> write)
    {
        if (pending)
            return ref OpenWaiting(row, optional, out write);
        ref var value = ref optional && !Holds(row) ? ref Unsafe.NullRef<T>() : ref values[row];
        write = new TermWrite<T>(
            compares && (!optional || !Unsafe.IsNullRef(ref value)) ? value : default,
            -1,
            refreshes,
            false
        );
        return ref value;
    }

    // A pending row reads as its waiting changes leave it; storage answers for a component they leave absent from a row the query visits.
    [MethodImpl(MethodImplOptions.NoInlining)]
    ref T OpenWaiting(int row, bool optional, out TermWrite<T> write)
    {
        ref var value = ref world.Locate<T>(
            archetype.Entities[start + row],
            ComponentType<T>.Index,
            out var location
        );
        var recorded = !Unsafe.IsNullRef(ref value) && location.Kind == LocationKind.Overlay;
        if (!optional && Unsafe.IsNullRef(ref value))
            value = ref values[row];
        write = new TermWrite<T>(
            compares && !Unsafe.IsNullRef(ref value) ? value : default,
            -1,
            refreshes,
            recorded
        );
        return ref value;
    }

    bool Holds(int row) =>
        !values.IsEmpty && (enable < 0 || archetype.IsEnabled(enable, start + row));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Owes(in TermWrite<T> write, scoped in T value) =>
        WriteScope.Owes(compares, in write, in value, refreshes);

    internal void Release(int row, ref T value, in TermWrite<T> write)
    {
        var slot = Slot(row, ref value, write.Recorded, write.Refreshes);
        WriteScope.Release(ref slot, 0, in write.Before);
        world.HoldKeyFailures();
    }

    ComponentSlot<T> Slot(int row, ref T value, bool recorded, int refreshes) =>
        new(
            world,
            archetype.Entities[start + row],
            ComponentType<T>.Index,
            ref value,
            recorded
                ? new ValueLocation { Kind = LocationKind.Overlay }
                : new ValueLocation
                {
                    Kind = LocationKind.Column,
                    Archetype = archetype,
                    Row = start + row,
                    Tracked = tracked,
                },
            buffer,
            refreshes
        );
}

/// <summary>A write to one row of a <see cref="TrackedSpan{T}"/>.</summary>
[MustDispose("its change stamp and index update are lost")]
[Borrow(WalkOnly = true)]
public ref struct ColumnEdit<T>
    where T : struct, IMutableComponent
{
    readonly World world;
    readonly ComponentSlot<T> slot;
    readonly T before;
    bool disposed;

    internal ColumnEdit(World world, ComponentSlot<T> slot)
    {
        this.world = world;
        this.slot = slot;
        before = WriteScope.Before<T, ComponentSlot<T>>(ref Unsafe.AsRef(in this.slot), 0);
    }

    /// <summary>The row's value, writable until the edit is disposed.</summary>
    public readonly ref T Value => ref slot.Value;

    /// <summary>Stamps the row, moves its index entries and frees replaced buffers if its value changed; a second dispose does nothing.</summary>
    [Effect(Effects.Mutates)]
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        WriteScope.Release(ref Unsafe.AsRef(in slot), 0, in before);
        world.HoldKeyFailures();
    }
}

/// <summary>Sparse storage of <typeparamref name="T"/> seen from a query body. <see cref="Find"/> reads; <see cref="Edit"/> writes and, on
/// dispose, stamps and moves index entries only if the value changed.</summary>
[Borrow(WalkOnly = true)]
public readonly ref struct SparseTerm<T>
    where T : struct, IComponent
{
    readonly SparseStorage<T>? storage;
    readonly bool stamped;
    readonly World world;
    readonly CommandBuffer? buffer;
    readonly bool compares;
    readonly ref readonly int refreshes;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal SparseTerm(SparseStorage<T>? storage, bool stamped, World world, CommandBuffer? buffer)
    {
        this.storage = storage;
        this.stamped = stamped;
        this.world = world;
        this.buffer = buffer;
        var type = ComponentType<T>.Index;
        compares = stamped || world.layout.IndexBase[type] >= 0 || world.layout.OwnsBuffers[type];
        refreshes = ref world.RefreshCounter(type, buffer is null);
    }

    /// <summary>Whether writes are stamped: the type is tracked and no untracked scope is open.</summary>
    public bool Tracks => stamped && (buffer is not null || world.Tracking);

    /// <summary>The entity's value by <c>ref readonly</c>, as its recorded changes leave it, or an empty optional when it has none.</summary>
    public Optional<T> Find(Entity entity)
    {
        ref var slot = ref world.allocator.Current(entity);
        return new(in Read(entity, !Unsafe.IsNullRef(ref slot) && slot.Pending));
    }

    /// <summary>A write to the entity's value, through the value it recorded when it has one, or an edit without a value when it has
    /// none.</summary>
    [Writes]
    public SparseEdit<T> Edit(Entity entity)
    {
        ref var slot = ref world.allocator.Current(entity);
        ref var value = ref Open(
            entity,
            !Unsafe.IsNullRef(ref slot) && slot.Pending,
            out var write
        );
        return new SparseEdit<T>(
            world,
            Slot(write.Slot, ref value, write.Recorded, entity, write.Refreshes),
            !Unsafe.IsNullRef(ref value)
        );
    }

    ref T FindSlot(Entity entity, out int slot)
    {
        if (
            storage is null
            || storage.SlotOf(entity.Index) is not (var at and >= 0)
            || storage.Owners[at] != entity
        )
        {
            slot = -1;
            return ref Unsafe.NullRef<T>();
        }
        slot = at;
        return ref storage.Values[at];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref readonly T Read(Entity entity, bool pending)
    {
        if (pending)
            return ref Waiting(entity);
        return ref FindSlot(entity, out _);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    ref T Waiting(Entity entity) => ref world.Locate<T>(entity, ComponentType<T>.Index, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T Open(Entity entity, bool pending, out TermWrite<T> write)
    {
        if (pending)
            return ref OpenWaiting(entity, out write);
        ref var value = ref FindSlot(entity, out var slot);
        write = new TermWrite<T>(
            compares && !Unsafe.IsNullRef(ref value) ? value : default,
            slot,
            refreshes,
            false
        );
        return ref value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    ref T OpenWaiting(Entity entity, out TermWrite<T> write)
    {
        ref var value = ref world.Locate<T>(entity, ComponentType<T>.Index, out var location);
        var held = !Unsafe.IsNullRef(ref value);
        write = new TermWrite<T>(
            compares && held ? value : default,
            location.Kind == LocationKind.Sparse ? location.Row : -1,
            refreshes,
            held && location.Kind == LocationKind.Overlay
        );
        return ref value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Owes(in TermWrite<T> write, scoped in T value) =>
        WriteScope.Owes(compares, in write, in value, refreshes);

    internal void Release(Entity entity, ref T value, in TermWrite<T> write)
    {
        if (!write.Recorded && storage is null)
            return;
        var released = Slot(write.Slot, ref value, write.Recorded, entity, write.Refreshes);
        WriteScope.Release(ref released, 0, in write.Before);
        world.HoldKeyFailures();
    }

    ComponentSlot<T> Slot(int slot, ref T value, bool recorded, Entity entity, int refreshes) =>
        new(
            world,
            recorded || storage is null || slot < 0 ? entity : storage.Owners[slot],
            ComponentType<T>.Index,
            ref value,
            recorded
                ? new ValueLocation { Kind = LocationKind.Overlay }
                : new ValueLocation
                {
                    Kind = LocationKind.Sparse,
                    Sparse = storage,
                    Row = slot,
                    Tracked = stamped ? 0 : -1,
                },
            buffer,
            refreshes
        );
}

/// <summary>A write to one entity's value of a <see cref="SparseTerm{T}"/>.</summary>
[MustDispose("its change stamp and index update are lost")]
[Borrow(WalkOnly = true)]
public ref struct SparseEdit<T>
    where T : struct, IComponent
{
    readonly World world;
    readonly ComponentSlot<T> slot;
    readonly T before;
    readonly bool held;
    bool disposed;

    internal SparseEdit(World world, ComponentSlot<T> slot, bool held)
    {
        this.world = world;
        this.slot = slot;
        this.held = held;
        before = held
            ? WriteScope.Before<T, ComponentSlot<T>>(ref Unsafe.AsRef(in this.slot), 0)
            : default;
    }

    /// <summary>Whether the entity holds a value to edit.</summary>
    public readonly bool HasValue => held;

    /// <summary>The entity's value, writable until the edit is disposed; throws <see cref="InvalidOperationException"/> when <see cref="HasValue"/> is false.</summary>
    public readonly ref T Value
    {
        get
        {
            if (!held)
                Optional<T>.ThrowEmpty();
            return ref slot.Value;
        }
    }

    /// <summary>Stamps the value, moves its index entries and frees replaced buffers if it changed; a second dispose does nothing.</summary>
    [Effect(Effects.Mutates)]
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (!held)
            return;
        WriteScope.Release(ref Unsafe.AsRef(in slot), 0, in before);
        world.HoldKeyFailures();
    }
}
