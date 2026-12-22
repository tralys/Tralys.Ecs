using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Tralys.Ecs;

public sealed partial class World
{
    readonly List<Entity> pendingDestroys = [];
    readonly List<Entity> finalising = [];
    readonly List<Entity> cascadeRoots = [];

    static readonly LogKinds SpawnLogs =
        ComponentChange.Added.Logged | ComponentChange.Of(false, false, true, false).Logged;

    Archetype?[] bundleArchetypes = [];

    /// <summary>Creates an entity. Inside a query walk or an observer it is reserved: usable by handle at once, matched by queries once the
    /// walk closes or after playback.</summary>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    public Entity Create([CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        At(file, line);
        CheckWritable();
        return NewEntity();
    }

    internal Entity NewEntity()
    {
        Structural();
        if (RecordsCreate)
        {
            var reserved = allocator.Allocate(LifecycleState.Reserved);
            Record(CommandKind.Create, reserved);
            return reserved;
        }
        var entity = allocator.Allocate(LifecycleState.Alive);
        Place(entity, ref allocator.Slots[entity.Index], root);
        changes.Append(LogKind.Created, entity, -1, default);
        return entity;
    }

    /// <summary>Creates an entity with a whole bundle in one archetype move; inside a query walk or an observer it is reserved, as
    /// <see cref="Create(string, int)"/> makes it.</summary>
    /// <exception cref="InvalidOperationException">A singleton in the bundle is held, or the bundle holds a type outside the world's
    /// registry or one type twice.</exception>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public Entity Create<TBundle>(
        in TBundle bundle,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where TBundle : struct, IBundle
    {
        At(file, line);
        CheckWritable();
        Structural();
        var info = registry.BundleOf<TBundle>();
        foreach (var type in info.Singletons)
        {
            if (SingletonRival(default, layout.SingletonSlot[type]) is { IsDefault: false } holder)
                throw new InvalidOperationException(
                    SingletonConflict(type, holder, "a new entity")
                );
        }
        var entity = RecordsCreate ? Reserve(in bundle, info) : Spawn(in bundle, info);
        foreach (var type in info.IndexedTypes)
            RefreshIndexes(entity, type);
        ThrowIndexFailures();
        return entity;
    }

    Entity Reserve<TBundle>(in TBundle bundle, BundleInfo info)
        where TBundle : struct, IBundle
    {
        var entity = NewEntity();
        var recorder = new BundleWriter(stage, entity);
        bundle.Write(ref recorder);
        foreach (var type in info.Tags)
            Record(CommandKind.Set, entity, type);
        foreach (var type in info.Singletons)
            ClaimSingleton(entity, type);
        return entity;
    }

    Entity Spawn<TBundle>(in TBundle bundle, BundleInfo info)
        where TBundle : struct, IBundle
    {
        var archetype = ArchetypeOf(info);
        var entity = allocator.Allocate(LifecycleState.Alive);
        ref var slot = ref allocator.Slots[entity.Index];
        Place(entity, ref slot, archetype);
        changes.Append(LogKind.Created, entity, -1, default);
        var row = slot.Row;
        var writer = new BundleWriter(this, archetype, row);
        bundle.Write(ref writer);
        foreach (var type in info.SparseTags)
            AddStored(entity, ref slot, type, ref Unsafe.NullRef<byte>());
        Spawned(entity, archetype, row, info.SignatureTypes, default);
        return entity;
    }

    // A filled row's columns land whole: it claims their singletons, stamps them added and reports each, enabled or not, as added.
    internal void Spawned(
        Entity entity,
        Archetype archetype,
        int row,
        int[] types,
        LifecycleReason reason
    )
    {
        if (archetype.HasSingleton)
        {
            foreach (var type in types)
                ClaimSingleton(entity, type);
        }
        if (ComponentChange.Stamps(true, false, Tracking, false))
            archetype.StampAddedAll(row, version);
        if (!observers.AnyAdd && !changes.WantsAny(SpawnLogs))
            return;
        foreach (var type in types)
        {
            if (!observers.AnyAdd && !changes.Wants(type, SpawnLogs))
                continue;
            var enable = archetype.EnableSlot(type);
            var column = archetype.ColumnSlot(type);
            Report(
                ComponentChange.Of(
                    false,
                    false,
                    true,
                    enable < 0 || archetype.IsEnabled(enable, row)
                ),
                entity,
                type,
                reason,
                -1,
                -1,
                -1,
                ref column >= 0 ? ref archetype.RowRef(column, row) : ref Unsafe.NullRef<byte>()
            );
        }
    }

    Archetype ArchetypeOf(BundleInfo bundle)
    {
        if (bundle.Id >= bundleArchetypes.Length)
            Array.Resize(
                ref bundleArchetypes,
                Math.Max(bundle.Id + 1, bundleArchetypes.Length * 2)
            );
        return bundleArchetypes[bundle.Id] ??= ArchetypeFor(
            root.Signature.WithAll(bundle.SignatureTypes, detached: false)
        );
    }

    /// <summary>Marks the entity pending destroy: still readable by handle, excluded from queries by default, finalised by the next playback
    /// that finalises destroys. Inside a query walk the mark waits until the walk closes; for an entity an observer created, while it has
    /// changes waiting, or while a waiting destroy, cancel, reparent or edge decides what goes with it or what a target policy says of it,
    /// it waits for the next playback, or for the dispose of the entity's open <see cref="EntityBatch"/>; the target policy is checked
    /// then.</summary>
    /// <exception cref="TargetPolicyException">The entity, a descendant, or a source its destroy cascades to is the target of a
    /// <see cref="TargetPolicy.Throw"/> relation whose source is live and is not destroyed with it.</exception>
    [Effect(Effects.Structural | Effects.Mutates)]
    [Writes]
    public void Destroy(
        Entity entity,
        LifecycleReason reason = default,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
    {
        At(file, line);
        DestroyEntity(entity, reason);
        VerifyInvariants();
        ThrowIndexFailures();
    }

    /// <summary>As <see cref="Destroy"/>, for an entity whose lifetime the owner of <typeparamref name="T"/> runs: ownership checks the call
    /// as a write of <typeparamref name="T"/>, so only that owner ends the entity.</summary>
    /// <exception cref="InvalidOperationException">The entity exists but stores no <typeparamref name="T"/>.</exception>
    /// <exception cref="TargetPolicyException">As <see cref="Destroy"/>.</exception>
    [Effect(Effects.Structural | Effects.Mutates)]
    [Writes(Lifetime = true)]
    public void Destroy<T>(
        Entity entity,
        LifecycleReason reason = default,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, IComponent
    {
        At(file, line);
        CheckLifetimeOwner<T>(entity);
        DestroyEntity(entity, reason);
        VerifyInvariants();
        ThrowIndexFailures();
    }

    void CheckLifetimeOwner<T>(Entity entity)
        where T : struct, IComponent
    {
        if (allocator.IsCurrent(entity) && !HasStored<T>(entity))
            throw new InvalidOperationException(
                $"{entity} has no {typeof(T).Name}, so its lifetime is not {typeof(T).Name}'s owner's to end."
            );
    }

    void DestroyEntity(Entity entity, LifecycleReason reason)
    {
        CheckWritable();
        Structural();
        if (!allocator.IsCurrent(entity))
            return;
        ref var slot = ref allocator.Slots[entity.Index];
        // Guarded at playback, once the round's reparents have landed.
        if (RecordsLifecycle(slot) || DestroyWaits(entity))
        {
            Record(CommandKind.Destroy, entity, reason: reason);
            return;
        }
        if (OwnsDestroy(slot))
            return;
        CheckTargetPolicy(entity);
        MarkDestroyed(entity, ref slot, reason);
    }

    bool DestroyWaits(Entity root) =>
        (overlay.HasLifecycle || overlay.HasEdges) && DoomWaits(root, undecided: LifeWaits(root));

    static bool OwnsDestroy(in EntitySlot slot) => slot.State == LifecycleState.PendingDestroy;

    // A recorded mark is judged against target policies once its round has landed, and may yet be spared.
    void MarkDestroyed(
        Entity entity,
        ref EntitySlot slot,
        LifecycleReason reason,
        bool recorded = false,
        bool tag = true
    )
    {
        slot.State = LifecycleState.PendingDestroy;
        slot.DestroyReason = reason;
        slot.DestroyUntracked = !Tracking;
        slot.Archetype?.SetPendingDestroy(slot.Row, true);
        changes.structuralChanges++;
        RaiseAncestors(entity);
        if (!slot.DestroyQueued)
        {
            slot.DestroyQueued = true;
            pendingDestroys.Add(entity);
        }
        if (recorded)
        {
            destroyedRoots.Add(entity);
            provisional.Add(entity);
        }
        if (tag && attributed is { } log)
            log.TagDestroy(entity.Index, log.Current(currentSystem));
        RefreshAllIndexes(entity);
        if (hierarchy.HasChildren(entity))
            RefreshChildren(entity);
    }

    /// <summary>Takes the entity out of pending destroy, and returns false if it was not pending destroy. An entity pending only through
    /// an ancestor is spared by unparenting it. Inside a query walk the cancel waits until the walk closes, and for an entity an observer
    /// created, while it has changes waiting, while an ancestor's destroy, cancel or reparent waits, or while a waiting change decides what
    /// a target policy says of the revival, until the next playback; it then
    /// returns whether the changes waiting before it leave the entity dying, itself or through an ancestor. A destroy observer cannot rescue
    /// what a finalising playback is releasing: the cancel does nothing and returns false.</summary>
    /// <exception cref="TargetPolicyException">The spared entity or a descendant spared with it is the source of a
    /// <see cref="TargetPolicy.Throw"/> edge onto a dying target; nothing changed.</exception>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public bool CancelDestroy(
        Entity entity,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
    {
        At(file, line);
        return CancelEntity(entity);
    }

    /// <summary>As <see cref="CancelDestroy"/>, for an entity whose lifetime the owner of <typeparamref name="T"/> runs: ownership checks
    /// the call as a write of <typeparamref name="T"/>, so only that owner revives the entity.</summary>
    /// <exception cref="InvalidOperationException">The entity exists but stores no <typeparamref name="T"/>.</exception>
    /// <exception cref="TargetPolicyException">As <see cref="CancelDestroy"/>.</exception>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes(Lifetime = true)]
    public bool CancelDestroy<T>(
        Entity entity,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where T : struct, IComponent
    {
        At(file, line);
        CheckLifetimeOwner<T>(entity);
        return CancelEntity(entity);
    }

    bool CancelEntity(Entity entity)
    {
        CheckWritable();
        Structural();
        if (!allocator.IsCurrent(entity))
            return false;
        ref var slot = ref allocator.Slots[entity.Index];
        if (context.PlanFrozen && !IsLive(entity))
            return false;
        if (RecordsLifecycle(slot) || CancelWaits(entity))
            return StageCancel(entity);
        if (!ApplyCancel(entity, ref slot))
            return false;
        VerifyInvariants();
        ThrowIndexFailures();
        return true;
    }

    enum CancelKind : byte
    {
        None,
        Spare,
        Unparent,
    }

    // Both routes: an entity pending itself is spared, one pending only through an ancestor leaves it, and any other cancel does nothing.
    CancelKind CancelOf(Entity entity, bool asRecorded)
    {
        ref readonly var slot = ref allocator.Slots[entity.Index];
        if (asRecorded)
            return overlay.Marked(entity.Index, PendingOverlay.Destroying, OwnsDestroy(slot))
                    ? CancelKind.Spare
                : AwayAsRecorded(entity, dying: true, detached: false) ? CancelKind.Unparent
                : CancelKind.None;
        return OwnsDestroy(slot) ? CancelKind.Spare
            : slot.State == LifecycleState.Alive && UnderPendingDestroy(entity)
                ? CancelKind.Unparent
            : CancelKind.None;
    }

    bool ApplyCancel(Entity entity, ref EntitySlot slot)
    {
        switch (CancelOf(entity, asRecorded: false))
        {
            case CancelKind.Unparent:
                Reparent(entity, default, -1, default);
                return true;
            case CancelKind.Spare:
                if (!UnderPendingDestroy(entity) && RevivalFault(entity) is { } fault)
                    throw fault;
                Spare(entity, ref slot);
                return true;
        }
        return false;
    }

    internal void Spare(Entity entity, ref EntitySlot slot)
    {
        slot.State = LifecycleState.Alive;
        slot.DestroyReason = default;
        slot.DestroyUntracked = false;
        attributed?.TagDestroy(entity.Index, default);
        slot.Archetype?.SetPendingDestroy(slot.Row, false);
        RaiseAncestors(entity);
        RefreshAllIndexes(entity);
        if (hierarchy.HasChildren(entity))
            RefreshChildren(entity);
        LogSpared(entity);
    }

    internal bool AwayAsRecorded(Entity from, bool dying, bool detached)
    {
        for (var node = from; !node.IsDefault; node = ParentAsRecorded(node))
        {
            ref readonly var slot = ref allocator.Slots[node.Index];
            if (
                (dying && overlay.Marked(node.Index, PendingOverlay.Destroying, OwnsDestroy(slot)))
                || (
                    detached
                    && overlay.Marked(node.Index, PendingOverlay.Detaching, slot.DetachedSelf)
                )
            )
                return true;
        }
        return false;
    }

    /// <summary>Moves the entity and its descendants into the detached partition, out of queries and systems but still reachable by
    /// handle; each moved entity is logged <see cref="LogKind.Detached"/> with <paramref name="reason"/>. Relation edges and parent links
    /// stay. An entity stays detached while it or any ancestor is; a descendant parented later joins the partition too. Inside a query walk
    /// the move waits until the walk closes, and inside an observer until the next playback.</summary>
    /// <exception cref="InvalidOperationException">The entity does not exist, or the move collides in a unique index.</exception>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public void Detach(
        Entity entity,
        LifecycleReason reason = default,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
    {
        At(file, line);
        SetPartition(entity, true, reason);
    }

    /// <summary>Undoes this entity's own <see cref="Detach"/>: it and its descendants return where queries and systems see them, except
    /// those that detached themselves or still have a detached ancestor; no-op when the entity did not detach itself. Inside a query walk
    /// the move waits until the walk closes, and inside an observer until the next playback.</summary>
    /// <exception cref="InvalidOperationException">The entity does not exist, or the move collides in a unique index.</exception>
    [Effect(Effects.Structural | Effects.MovesEntities | Effects.Mutates)]
    [Writes]
    public void Reattach(
        Entity entity,
        LifecycleReason reason = default,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
    {
        At(file, line);
        SetPartition(entity, false, reason);
    }

    void SetPartition(Entity entity, bool detached, LifecycleReason reason)
    {
        CheckWritable();
        Structural();
        ref var slot = ref Slot(entity);
        if (RecordsStructure(slot))
        {
            Record(detached ? CommandKind.Detach : CommandKind.Reattach, entity, reason: reason);
            return;
        }
        if (slot.DetachedSelf == detached)
            return;
        slot.DetachedSelf = detached;
        RefreshPartitions(entity, reason);
        VerifyInvariants();
        ThrowIndexFailures();
    }

    internal bool partitionsUsed;

    internal void EmitLifecycle(Entity entity, LogKind kind, LifecycleReason reason)
    {
        changes.Append(kind, entity, -1, reason);
        observers.QueueLifecycle(entity, kind, reason);
    }

    readonly List<(Entity Entity, bool Inherited)> partitionWalk = [];

    internal bool InheritsDetach(Entity entity) =>
        hierarchy.ParentOf(entity) is { IsDefault: false } parent && ShouldDetach(parent);

    bool ShouldDetach(Entity entity)
    {
        ref var slot = ref allocator.Slots[entity.Index];
        return slot.Archetype is not null
            ? slot.Detached
            : slot.DetachedSelf || InheritsDetach(entity);
    }

    // Each entity's partition follows from its own flag and its ancestors', so a subtree whose root keeps its partition is already right.
    internal void RefreshPartitions(Entity root, LifecycleReason reason)
    {
        partitionWalk.Clear();
        partitionWalk.Add((root, InheritsDetach(root)));
        while (partitionWalk.Count > 0)
        {
            var (entity, inherited) = partitionWalk[^1];
            partitionWalk.RemoveAt(partitionWalk.Count - 1);
            ref var slot = ref allocator.Slots[entity.Index];
            var detached = inherited || slot.DetachedSelf;
            if (slot.Archetype is { } archetype)
            {
                if (archetype.Detached == detached)
                    continue;
                MoveTo(entity, ref slot, Partitioned(archetype, detached));
                RaiseAncestors(entity);
                EmitLifecycle(entity, detached ? LogKind.Detached : LogKind.Reattached, reason);
                RefreshAllIndexes(entity);
            }
            foreach (var child in hierarchy.ChildrenOf(entity))
                partitionWalk.Add((child, detached));
        }
    }

    int FinalizeDestroys()
    {
        if (pendingDestroys.Count == 0)
            return 0;
        var rootCount = pendingDestroys.Count;
        SpareViolatingRoots(pendingDestroys, rootCount);
        PlanRelease(rootCount);
        var errors = NotifyDestroying(CollectionsMarshal.AsSpan(finalising), null, freeze: true);
        foreach (var entity in finalising)
        {
            attributed?.BeginReplay(attributed.DestroyTag(entity.Index));
            using var scope = TrackingAs(!allocator.Slots[entity.Index].DestroyUntracked);
            Release(entity, ReleaseReason(entity), LogKind.Destroyed);
        }
        attributed?.EndReplay();
        var finalised = finalising.Count;
        VerifyReleased(finalising);
        for (var i = 0; i < rootCount; i++)
        {
            ref var slot = ref allocator.Current(pendingDestroys[i]);
            if (!Unsafe.IsNullRef(ref slot))
                slot.DestroyQueued = false;
        }
        pendingDestroys.RemoveRange(0, rootCount);
        foreach (var source in cascadeRoots)
        {
            ref var slot = ref allocator.Current(source);
            if (Unsafe.IsNullRef(ref slot) || OwnsDestroy(slot))
                continue;
            using var scope = TrackingAs(!slot.DestroyUntracked);
            MarkDestroyed(source, ref slot, LifecycleReason.Cascade, tag: false);
        }
        finalising.Clear();
        cascadeRoots.Clear();
        if (errors is not null)
            observerFailures.AddRange(errors);
        return finalised;
    }

    LifecycleReason ReleaseReason(Entity entity)
    {
        ref readonly var slot = ref allocator.Slots[entity.Index];
        return slot.State == LifecycleState.PendingDestroy
            ? slot.DestroyReason
            : LifecycleReason.Cascade;
    }

    internal List<Exception>? NotifyDestroying(
        ReadOnlySpan<Entity> leaving,
        LifecycleReason? reason,
        bool freeze
    )
    {
        if (!observers.AnyDestroy)
            return null;
        using var delivery = BeginDelivery();
        context.Freeze(freeze);
        var watermark = observers.Watermark;
        try
        {
            List<Exception>? errors = null;
            foreach (var entity in leaving)
            {
                observers.RunDestroy(
                    new ObserverContext(this, reason ?? ReleaseReason(entity)),
                    entity,
                    watermark,
                    ref errors
                );
            }
            return errors;
        }
        finally
        {
            context.Freeze(false);
        }
    }

    // A spare revives the sources an earlier root's check counted as dying, so the roots are checked again until none is spared.
    bool SpareViolatingRoots(List<Entity> roots, int count)
    {
        if (!guardsTargets || !AnyThrowEdge())
            return false;
        bool spared;
        var any = false;
        do
        {
            spared = false;
            for (var i = 0; i < count; i++)
            {
                var root = roots[i];
                ref var slot = ref allocator.Current(root);
                if (
                    Unsafe.IsNullRef(ref slot)
                    || !OwnsDestroy(slot)
                    || SurvivorOf(root) is not { } error
                )
                    continue;
                commandFailures.Add(error);
                Spare(root, ref slot);
                spared = any = true;
            }
        } while (spared);
        return any;
    }

    void Release(Entity entity, LifecycleReason reason, LogKind kind)
    {
        foreach (var store in relations)
            store?.ReleaseEntity(entity, reason);
        foreach (var store in rowStores)
            store?.ReleaseEntity(entity, reason);
        if (!hierarchy.IsEmpty)
            ReleaseHierarchy(entity, reason);
        ref var slot = ref allocator.Slots[entity.Index];
        var placed = slot.Archetype is not null;
        var held = slot.Pending ? null : slot.Archetype;
        if (slot.Archetype is { } archetype)
        {
            if (observers.AnyRemove || archetype.HasSingleton || archetype.OwnsBuffers)
                DepartRow(entity, archetype, slot.Row, reason);
            Vacate(archetype, slot.Row);
        }
        if (slot.SparseCount > 0)
            ReleaseSparse(entity, ref slot, reason);
        ReleaseIndexes(entity, held);
        if (placed)
            changes.Append(kind, entity, -1, reason);
        else
            changes.ForgetUnplaced(entity);
        ForgetReleased(entity.Index);
        allocator.Free(entity.Index);
    }

    void DepartRow(Entity entity, Archetype archetype, int row, LifecycleReason reason)
    {
        var types = archetype.Types;
        for (var i = 0; i < types.Length; i++)
        {
            var type = types[i];
            if (WatchesRemoval(type))
            {
                ref readonly var slot = ref archetype.SlotAt(i);
                Departing(
                    entity,
                    type,
                    ref slot.Column >= 0
                        ? ref archetype.RowRef(slot.Column, row)
                        : ref Unsafe.NullRef<byte>(),
                    reason,
                    present: slot.Enable < 0 || archetype.IsEnabled(slot.Enable, row)
                );
            }
            ReleaseSingleton(entity, type);
        }
    }

    void ReleaseSparse(Entity entity, ref EntitySlot slot, LifecycleReason reason)
    {
        foreach (var storage in sparse)
        {
            if (slot.SparseCount == 0)
                return;
            if (storage is null || storage.SlotOf(entity.Index) is not (var at and >= 0))
                continue;
            Departing(entity, storage.Type, ref storage.RowRef(at), reason);
            ReleaseSingleton(entity, storage.Type);
            storage.Remove(entity.Index);
            slot.SparseCount--;
        }
        foreach (var tags in sparseTags)
        {
            if (slot.SparseCount == 0)
                return;
            if (tags is not null && tags.Contains(entity.Index))
            {
                Departing(entity, tags.Type, ref Unsafe.NullRef<byte>(), reason);
                ReleaseSingleton(entity, tags.Type);
                tags.Set(entity.Index, false);
                slot.SparseCount--;
            }
        }
    }
}
