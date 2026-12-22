using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Tralys.Ecs;

internal struct IndexEdit
{
    public Entity Entity;

    // -1 refreshes every index of the entity.
    public int Type;
    public int ChunkIndex;
    public int Sequence;
    public long Position;
}

public sealed partial class World
{
    internal readonly IndexStore[] indexStores;
    internal readonly bool hasIndexes;
    int indexBatch;
    readonly int[] indexRefreshes;
    static readonly int unwatched = -1;
    readonly List<IndexStore> contested = [];
    readonly List<Exception> keyFailures = [];

    // The leading failures are a walk's columns' own; no write its body makes answers for them.
    int heldKeyFailures;
    IndexEdit[] indexEdits = [];
    long indexClock;

    internal long IndexTick() => ++indexClock;

    // A serial edit compares this at release, so an index refresh of its type while the edit was open reindexes it whatever its value.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int RefreshMark(int type) =>
        hasIndexes && layout.IndexBase[type] >= 0 ? indexRefreshes[type] : -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool RefreshedSince(int type, int mark) => mark >= 0 && indexRefreshes[type] != mark;

    // Kept non-negative: a negative mark means unindexed.
    void CountRefresh(int type) => indexRefreshes[type] = (indexRefreshes[type] + 1) & int.MaxValue;

    // A query term reads its count through this once per chunk; an unindexed or parallel term reads a count that never moves.
    internal ref readonly int RefreshCounter(int type, bool serial) =>
        ref serial && hasIndexes && layout.IndexBase[type] >= 0
            ? ref indexRefreshes[type]
            : ref unwatched;

    // Playback applies a record at the position of its call, so an index orders it as the immediate call would have been.
    internal ApplyScope ApplyingAt(long position) => new(this, context.ApplyAt(position));

    internal readonly ref struct ApplyScope(World world, long previous)
    {
        public void Dispose() => world.context.ApplyAt(previous);
    }

    internal UniqueIndex<TKey> UniqueIndexOf<TComponent, TKey>(int ordinal)
        where TComponent : struct, IComponent
        where TKey : notnull => new(StoreOf<TComponent, UniqueStore<TKey>>(ordinal), false);

    internal MultiIndex<TKey> MultiIndexOf<TComponent, TKey>(int ordinal)
        where TComponent : struct, IComponent
        where TKey : notnull => new(StoreOf<TComponent, MultiStore<TKey>>(ordinal), false);

    internal OrderedIndex<TKey> OrderedIndexOf<TComponent, TKey>(int ordinal)
        where TComponent : struct, IComponent
        where TKey : notnull => new(StoreOf<TComponent, OrderedStore<TKey>>(ordinal), false);

    TStore? StoreOf<TComponent, TStore>(int ordinal)
        where TComponent : struct, IComponent
        where TStore : IndexStore
    {
        var type = registry.IndexOf<TComponent>();
        var slot = layout.IndexBase[type] + ordinal;
        if (layout.IndexBase[type] < 0 || ordinal < 0 || ordinal >= layout.IndexCount[type])
            throw new ArgumentOutOfRangeException(
                nameof(ordinal),
                $"{typeof(TComponent).Name} has no index {ordinal}."
            );
        return indexStores[slot] switch
        {
            TStore store => store,
            _ => throw new InvalidOperationException(
                $"Index {ordinal} of {typeof(TComponent).Name} is a {registry[type].Indexes[ordinal].Kind} index."
            ),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RefreshIndexes(Entity entity, int type)
    {
        if (!hasIndexes)
            return;
        var first = layout.IndexBase[type];
        if (first >= 0)
            RefreshSlots(entity, type, first);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [OwnedBy(typeof(World), nameof(IndexWritten))]
    internal void RefreshChangedIndexes<T>(Entity entity, int type, in T before, in T after)
        where T : struct
    {
        if (!hasIndexes)
            return;
        var first = layout.IndexBase[type];
        if (first < 0)
            return;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            RefreshSlots(entity, type, first);
        else
            RefreshMoved(
                entity,
                type,
                first,
                ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in before)),
                ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in after))
            );
    }

    void RefreshMoved(Entity entity, int type, int first, ref byte before, ref byte after)
    {
        // A pending entity's reads go through the overlay, which can hold a newer value; a disabled value is not indexed.
        var written =
            !allocator.Slots[entity.Index].Pending
            && (!layout.Enableable[type] || IsPresent(entity, type));
        for (var slot = first; slot < first + layout.IndexCount[type]; slot++)
        {
            if (!KeyMoved(slot, ref before, ref after))
                continue;
            CountRefresh(type);
            if (written)
                indexStores[slot].Refresh(entity, ref after, context.ApplyingAt);
            else
                indexStores[slot].Refresh(entity, context.ApplyingAt);
        }
    }

    bool AnyKeyChanged(int type, ref byte before, ref byte after)
    {
        var first = layout.IndexBase[type];
        for (var slot = first; slot < first + layout.IndexCount[type]; slot++)
        {
            if (KeyMoved(slot, ref before, ref after))
                return true;
        }
        return false;
    }

    internal bool KeyMoved(int slot, ref byte before, ref byte after) =>
        indexStores[slot].KeyChanged(ref before, ref after);

    void RefreshSlots(Entity entity, int type, int first)
    {
        for (var slot = first; slot < first + layout.IndexCount[type]; slot++)
            RefreshSlot(slot, type, entity);
    }

    void RefreshSlot(int slot, int type, Entity entity)
    {
        CountRefresh(type);
        indexStores[slot].Refresh(entity, context.ApplyingAt);
    }

    internal void RefreshIndex(Entity entity, int slot) =>
        RefreshSlot(slot, layout.IndexSlotType[slot], entity);

    internal void ClaimIndex(Entity entity, int slot, long position)
    {
        CountRefresh(layout.IndexSlotType[slot]);
        indexStores[slot].Claim(entity, position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RefreshAllIndexes(Entity entity)
    {
        if (hasIndexes)
            RefreshEveryIndex(entity);
    }

    // A pending entity may hold indexed values only in the overlay, which its archetype does not list.
    void RefreshEveryIndex(Entity entity)
    {
        ref var slot = ref allocator.Slots[entity.Index];
        if (slot.Pending || slot.Archetype is not { } archetype)
        {
            foreach (var type in layout.IndexedTypes)
                RefreshSlots(entity, type, layout.IndexBase[type]);
            return;
        }
        foreach (var type in archetype.Types)
        {
            var first = layout.IndexBase[type];
            if (first >= 0)
                RefreshSlots(entity, type, first);
        }
        foreach (var type in layout.SparseIndexedTypes)
            RefreshSlots(entity, type, layout.IndexBase[type]);
    }

    internal void RefreshParentIndexes(Entity entity)
    {
        foreach (var slot in layout.PerParentSlots)
            RefreshSlot(slot, layout.IndexSlotType[slot], entity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ReleaseIndexes(Entity entity, Archetype? held)
    {
        if (hasIndexes)
            RemoveFromIndexes(entity, held);
    }

    // Without the archetype the entity held, overlay values may be indexed under any type.
    void RemoveFromIndexes(Entity entity, Archetype? held)
    {
        if (held is null)
        {
            foreach (var store in indexStores)
                store.Remove(entity);
            return;
        }
        foreach (var type in held.Types)
            RemoveSlots(entity, type);
        foreach (var type in layout.SparseIndexedTypes)
            RemoveSlots(entity, type);
    }

    void RemoveSlots(Entity entity, int type)
    {
        var first = layout.IndexBase[type];
        for (var slot = first; slot < first + layout.IndexCount[type]; slot++)
            indexStores[slot].Remove(entity);
    }

    internal bool UnderPendingDestroy(Entity entity)
    {
        ref var slot = ref allocator.Slots[entity.Index];
        if (slot.Archetype is { } archetype)
            return archetype.HasDyingAncestor(slot.Row);
        for (var up = hierarchy.ParentOf(entity); !up.IsDefault; up = hierarchy.ParentOf(up))
        {
            ref var above = ref allocator.Slots[up.Index];
            if (above.State == LifecycleState.PendingDestroy)
                return true;
            if (above.Archetype is { } placed)
                return placed.HasDyingAncestor(above.Row);
        }
        return false;
    }

    internal KeyLane IndexLane(Entity entity)
    {
        ref var slot = ref allocator.Current(entity);
        if (Unsafe.IsNullRef(ref slot))
            return KeyLane.Gone;
        if (slot.State == LifecycleState.PendingDestroy)
            return KeyLane.Dormant;
        if (slot.State is not (LifecycleState.Alive or LifecycleState.Reserved))
            return KeyLane.Gone;
        if (UnderPendingDestroy(entity))
            return KeyLane.Dormant;
        return slot.Detached ? KeyLane.Detached : KeyLane.Live;
    }

    [OwnedBy(typeof(ComponentSlot<>))]
    internal void IndexWritten<T>(
        Entity entity,
        int type,
        CommandBuffer? buffer,
        in T before,
        in T after
    )
        where T : struct
    {
        if (buffer is null)
            RefreshChangedIndexes(entity, type, before, after);
        else if (
            RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            || AnyKeyChanged(
                type,
                ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in before)),
                ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in after))
            )
        )
            buffer.RecordIndexEdit(entity, type);
    }

    internal void Contested(IndexStore store) => contested.Add(store);

    // Held until the operation or batch finishes, so no index or walk is left half updated.
    internal void KeyFailed(Exception error)
    {
        if (keyFailuresReported > 0 && !context.Iterating)
            commandFailures.Add(error);
        else
            keyFailures.Add(error);
    }

    // An observer's or a walk body's own write throws its key failures inside a batch too; conflicts wait for the batch or the walk.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIndexFailures()
    {
        if (
            (keyFailures.Count > 0 && (indexBatch == 0 || context.Iterating))
            || (contested.Count > 0 && indexBatch == 0 && !context.Walking)
        )
            ThrowHeld();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void HoldKeyFailures()
    {
        if (keyFailures.Count > 0 && context.Walking)
            heldKeyFailures = keyFailures.Count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void ThrowHeld()
    {
        if (TakeIndexFailures() is { } failure)
            ExceptionDispatchInfo.Throw(failure);
    }

    Exception? TakeIndexFailures()
    {
        var failures = new List<Exception>();
        if (indexBatch == 0 || context.Iterating)
            TakeKeyFailures(failures);
        if (indexBatch == 0 && TakeConflicts() is { } conflict)
            failures.Add(conflict);
        return failures.Count == 0 ? null : Joined(failures, Reindexing);
    }

    void TakeKeyFailures(List<Exception> into)
    {
        if (!context.Walking)
            heldKeyFailures = 0;
        var own = keyFailures.Count - heldKeyFailures;
        if (own == 0)
            return;
        into.AddRange(keyFailures.GetRange(heldKeyFailures, own));
        keyFailures.RemoveRange(heldKeyFailures, own);
    }

    const string Reindexing = "Reindexing failed in more than one way.";

    static Exception Joined(List<Exception> failures, string message) =>
        failures.Count == 1 ? failures[0] : new AggregateException(message, failures);

    static AggregateException? KeyFailuresOf(List<Exception> failures) =>
        failures.Count == 0 ? null : new AggregateException("Index keys threw.", failures);

    static void ThrowJoined(List<Exception> failures)
    {
        if (failures.Count > 0)
            ExceptionDispatchInfo.Throw(Joined(failures, Reindexing));
    }

    // What a walk still records may settle a conflict, so its close judges them all.
    IndexConflictException? TakeConflicts()
    {
        if (contested.Count == 0 || context.Walking)
            return null;
        var found = new List<IndexConflict>();
        foreach (var store in contested)
            store.TakeConflicts(found);
        contested.RemoveAll(static store => !store.HasConflicts);
        return found.Count == 0 ? null : new IndexConflictException(found);
    }

    // Kept, not dropped: once the waiting destroy or detach has landed, a third holder may still share the key.
    internal bool ConflictWaits(Entity holder, Entity incoming, KeyLane lane)
    {
        if (!overlay.HasLifecycle)
            return false;
        var detached = lane == KeyLane.Live;
        return AwayAsRecorded(holder, dying: true, detached)
            || AwayAsRecorded(incoming, dying: true, detached);
    }

    internal void BeginIndexBatch() => indexBatch++;

    internal IndexConflictException? EndIndexBatch(List<Exception> failures)
    {
        if (--indexBatch > 0)
            return null;
        TakeKeyFailures(failures);
        return TakeConflicts();
    }

    internal Exception? ApplyIndexEdits(ReadOnlySpan<CommandBuffer> buffers)
    {
        var total = 0;
        foreach (var buffer in buffers)
            total += buffer.indexEditCount;
        if (total == 0)
            return null;
        if (indexEdits.Length < total)
            indexEdits = new IndexEdit[Math.Max(total, indexEdits.Length * 2)];
        var at = 0;
        foreach (var buffer in buffers)
        {
            if (buffer.indexEditCount == 0)
                continue;
            Array.Copy(buffer.indexEdits, 0, indexEdits, at, buffer.indexEditCount);
            at += buffer.indexEditCount;
            buffer.indexEditCount = 0;
        }
        var edits = indexEdits.AsSpan(0, total);
        edits.Sort(
            static (a, b) =>
                a.ChunkIndex != b.ChunkIndex
                    ? a.ChunkIndex.CompareTo(b.ChunkIndex)
                    : a.Sequence.CompareTo(b.Sequence)
        );
        List<Exception> failures = [];
        IndexConflictException? conflict;
        BeginIndexBatch();
        try
        {
            foreach (ref readonly var edit in edits)
                JoinIndexEdit(in edit);
        }
        finally
        {
            conflict = EndIndexBatch(failures);
        }
        if (conflict is not null)
            failures.Add(conflict);
        return failures.Count == 0
            ? null
            : Joined(failures, "Reindexing what a parallel run wrote failed in more than one way.");
    }

    void JoinIndexEdit(in IndexEdit edit)
    {
        using var at = ApplyingAt(edit.Position);
        if (edit.Type < 0)
            RefreshAllIndexes(edit.Entity);
        else
            RefreshIndexes(edit.Entity, edit.Type);
    }

    void ClearIndexes()
    {
        foreach (var store in indexStores)
            store?.Clear();
        contested.Clear();
        keyFailures.Clear();
        heldKeyFailures = 0;
    }
}
