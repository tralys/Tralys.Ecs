using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

[Flags]
internal enum Settle : byte
{
    Iteration = 1 << 0,
    Playback = 1 << 1,
    Batch = 1 << 2,
    Commands = 1 << 3,
}

// Every gate asks here; nothing else reads or moves the write-context counters.
internal struct WriteContext
{
    int iterations;
    int walks;
    int partitions;
    HashSet<long>? openBatches;
    HashSet<long>? openWalks;
    long batchIds;
    long walkIds;
    long applyingAt;
    bool walkApplies;
    bool playing;
    bool planFrozen;

    public readonly bool Iterating => iterations > 0;

    public readonly bool Walking => walks > 0;

    public readonly bool Partitioned => partitions != 0;

    public readonly bool Playing => playing;

    public readonly bool PlanFrozen => planFrozen;

    public readonly bool BatchOpen => openBatches is { Count: > 0 };

    // The position of the recorded call being applied; 0 outside playback, a write now.
    public readonly long ApplyingAt => applyingAt;

    public long ApplyAt(long position)
    {
        var previous = applyingAt;
        applyingAt = position;
        return previous;
    }

    // A walk and a frozen plan hold every write that reshapes; observer delivery holds only component structure, creates and detaches.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool Holds(bool byDelivery) =>
        walks > 0 || planFrozen || (byDelivery && iterations > 0);

    public void EnterWalk(bool applies)
    {
        if (walks == 0)
            walkApplies = applies;
        iterations++;
        walks++;
    }

    public void EnterDelivery() => iterations++;

    // True when the outermost walk closed; applies when it may and nothing else iterates, so what it recorded applies now.
    public bool ExitIteration(bool walk, out bool applies)
    {
        if (iterations > 0)
            iterations--;
        var closed = walk && walks > 0 && --walks == 0;
        applies = closed && walkApplies && iterations == 0;
        return closed;
    }

    public void EnterPartition()
    {
        partitions++;
        iterations++;
    }

    public void ExitPartition()
    {
        partitions--;
        if (iterations > 0)
            iterations--;
    }

    public void EnterPlayback() => playing = true;

    public void ExitPlayback() => playing = false;

    public void Freeze(bool frozen) => planFrozen = frozen;

    public long OpenBatch()
    {
        var id = ++batchIds;
        (openBatches ??= []).Add(id);
        return id;
    }

    // A reset or clear abandons the open batches, and every copy of a batch shares its id, so only the first close of an open one counts.
    public readonly bool CloseBatch(long id) => openBatches?.Remove(id) == true;

    public readonly void AbandonBatches() => openBatches?.Clear();

    public long OpenWalk()
    {
        var id = ++walkIds;
        (openWalks ??= []).Add(id);
        return id;
    }

    // Every copy of an enumerator shares its id, so only the first close counts.
    public readonly bool CloseWalk(long id) => openWalks?.Remove(id) == true;

    public readonly string? Unsettled(string operation, Settle needs, bool commandsWait) =>
        (needs & Settle.Iteration) != 0 && iterations > 0
            ? $"{operation} cannot run while a query iterates or observers run; call it after the run."
        : (needs & Settle.Playback) != 0 && playing
            ? $"{operation} cannot run inside a playback, such as from an observer."
        : (needs & Settle.Batch) != 0 && BatchOpen
            ? $"{operation} cannot run while an EntityBatch is open; dispose the batch first."
        : (needs & Settle.Commands) != 0 && commandsWait
            ? $"{operation} needs a settled world, and commands wait for playback. Play back first."
        : null;
}

public sealed partial class World
{
    internal WriteContext context;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool Holds(bool byDelivery) => context.Holds(byDelivery);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool Waits(in EntitySlot slot) => slot.Pending || slot.State == LifecycleState.Reserved;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool RecordsStructure(in EntitySlot slot) => Holds(byDelivery: true) || Waits(slot);

    bool RecordsCreate => Holds(byDelivery: true);

    bool RecordsLifecycle(in EntitySlot slot) => Holds(byDelivery: false) || Waits(slot);

    bool RecordsEdge(in EdgeSteps steps, int type) =>
        EdgeWaits(in steps, type) || Holds(byDelivery: false);

    // Held, a write records only when it adds or removes the edge; a payload change of an existing one lands at once.
    bool RecordsEdge<R>(in EdgeSteps steps, Entity source, Entity target, int type, bool adds)
        where R : struct, IRelation =>
        EdgeWaits(in steps, type)
        || (Holds(byDelivery: false) && HasRelation<R>(source, target) != adds);

    internal bool RecordsRow(Entity owner, int type, bool reshapes) =>
        RowsWait(owner, type) || (Holds(byDelivery: false) && reshapes);

    internal bool RecordsRow<TKey, TRow>(Entity owner, int type, in TKey key, bool adds)
        where TKey : notnull
        where TRow : struct, IRow<TKey> =>
        RowsWait(owner, type)
        || (Holds(byDelivery: false) && HasRow<TKey, TRow>(owner, key) != adds);

    bool HasRow<TKey, TRow>(Entity owner, in TKey key)
        where TKey : notnull
        where TRow : struct, IRow<TKey> =>
        FindRows<TKey, TRow>() is { } store && store.TryLocate(owner, key, out _, out _);

    // The latest waiting write whose steps reach the edge decides; without one, storage does.
    bool RelatedAsRecorded<R>(Entity source, Entity target, int type)
        where R : struct, IRelation =>
        LatestEdgeWrite(source, target, type, out _) switch
        {
            EdgeChange.Linked => true,
            EdgeChange.Unlinked => false,
            _ => HasRelation<R>(source, target),
        };

    EdgeChange LatestEdgeWrite(Entity source, Entity target, int type, out int record)
    {
        for (record = stage.count - 1; record >= 0; record--)
        {
            ref readonly var recorded = ref stage.records[record];
            if (recorded.Type != type)
                continue;
            var steps = StepsOf(in recorded);
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                if (
                    EdgeRules.Affects(steps[i], source, target)
                    is not EdgeChange.Unchanged
                        and var change
                )
                    return change;
            }
        }
        return EdgeChange.Unchanged;
    }

    R PayloadAsRecorded<R>(Entity source, Entity target, int type)
        where R : struct, IRelation
    {
        if (
            LatestEdgeWrite(source, target, type, out var record) == EdgeChange.Linked
            && stage.records[record].Payload >= 0
        )
            return stage.PayloadOf<R>(record);
        return FindRelations<R>() is { } store && store.IndexOf(source, target) is var at and >= 0
            ? store.EdgesOf(source)[at].Payload
            : default;
    }

    bool Reserved(Entity entity) =>
        !entity.IsDefault
        && allocator.IsCurrent(entity)
        && allocator.Slots[entity.Index].State == LifecycleState.Reserved;

    bool SourceWaits(Entity source, int type) =>
        !source.IsDefault && (Reserved(source) || overlay.SourceWaits(source.Index, type));

    bool TargetWaits(Entity target, int type) =>
        !target.IsDefault && (Reserved(target) || overlay.TargetWaits(target.Index, type));

    bool EdgeWaits(in EdgeSteps steps, int type)
    {
        Span<(Entity Entity, EdgeRole Role)> ends = stackalloc (Entity, EdgeRole)[4];
        for (var i = 0; i < steps.Count; i++)
        {
            var count = EdgeRules.Ends(steps[i], ends);
            for (var e = 0; e < count; e++)
            {
                if (
                    ends[e].Role == EdgeRole.Source
                        ? SourceWaits(ends[e].Entity, type)
                        : TargetWaits(ends[e].Entity, type)
                )
                    return true;
            }
        }
        return false;
    }

    internal bool RowsWait(Entity owner, int type) =>
        Reserved(owner) || overlay.RowsWait(owner.Index, type);

    // Every serial write that waits records here, so the overlay and the pending bits never miss one.
    void Record(
        CommandKind kind,
        Entity entity,
        int type = -1,
        int payload = -1,
        LifecycleReason reason = default,
        Entity other = default,
        Entity oldTarget = default,
        bool unparents = false
    )
    {
        stage.Record(kind, entity, type, payload, reason, other, oldTarget);
        var index = entity.Index;
        switch (kind)
        {
            case CommandKind.Set or CommandKind.Remove or CommandKind.Enable or CommandKind.Disable:
                overlay.Apply(index, type, kind, payload);
                break;
            case CommandKind.Destroy or CommandKind.CancelDestroy:
                overlay.Mark(index, PendingOverlay.Destroying, kind == CommandKind.Destroy);
                if (unparents)
                    overlay.NoteParent(index, ParentAsRecorded(entity), default);
                break;
            case CommandKind.Detach or CommandKind.Reattach:
                overlay.Mark(index, PendingOverlay.Detaching, kind == CommandKind.Detach);
                break;
            case CommandKind.SetParent:
                overlay.NoteParent(index, ParentAsRecorded(entity), other);
                break;
            case CommandKind.UpsertRow or CommandKind.RemoveRow:
                overlay.AddRows(index, type);
                break;
            case CommandKind.Relate
            or CommandKind.Unrelate
            or CommandKind.Retarget
            or CommandKind.ClearTargets
            or CommandKind.ClearSources:
                NoteRecordedEdge(in stage.records[stage.count - 1]);
                return;
        }
        MarkPending(ref allocator.Slots[index]);
    }

    void NoteRecordedEdge(in CommandRecord record)
    {
        var steps = StepsOf(in record);
        Span<(Entity Entity, EdgeRole Role)> ends = stackalloc (Entity, EdgeRole)[4];
        for (var i = 0; i < steps.Count; i++)
        {
            var count = EdgeRules.Ends(steps[i], ends);
            for (var e = 0; e < count; e++)
            {
                var (end, role) = ends[e];
                if (role == EdgeRole.Source)
                    overlay.AddSource(end.Index, record.Type);
                else
                    overlay.AddTarget(end.Index, record.Type);
                MarkPending(ref allocator.Slots[end.Index]);
            }
        }
    }

    void SettleEnds(in CommandRecord record)
    {
        SettleEnd(record.Entity);
        if (!CommandKinds.IsEdge(record.Kind))
            return;
        SettleEnd(record.Other);
        SettleEnd(record.OldTarget);
    }

    void SettleEnd(Entity end)
    {
        if (!end.IsDefault && allocator.IsCurrent(end))
            ClearPending(ref allocator.Slots[end.Index]);
    }

    void RecordEdge(int type, CommandKind kind, Entity entity, Entity other) =>
        Record(kind, entity, type, other: other);

    void RecordEdge<R>(
        int type,
        CommandKind kind,
        Entity entity,
        Entity other,
        in R payload,
        Entity oldTarget = default
    )
        where R : struct =>
        Record(
            kind,
            entity,
            type,
            stage.Payloads<R>(type).Add(payload),
            other: other,
            oldTarget: oldTarget
        );

    // Spares what reads see dying: its own destroy, or an ancestor's, which leaves the entity rescued; anything else is not recorded.
    bool StageCancel(Entity entity)
    {
        var cancel = CancelOf(entity, asRecorded: true);
        if (cancel == CancelKind.None)
            return false;
        Record(CommandKind.CancelDestroy, entity, unparents: cancel == CancelKind.Unparent);
        return true;
    }

    bool ReparentWaits(Entity child, Entity parent) =>
        overlay.HasReparents
        && (
            overlay.Reparented(child.Index)
            || (!parent.IsDefault && overlay.Reparented(parent.Index))
            || (
                ParentAsRecorded(child) is { IsDefault: false } left
                && overlay.Reparented(left.Index)
            )
        );

    bool CancelWaits(Entity entity)
    {
        for (
            var node = overlay.HasLifecycle ? entity : default;
            !node.IsDefault;
            node = ParentAsRecorded(node)
        )
        {
            if (
                overlay.Reparented(node.Index)
                || overlay.HasMark(node.Index, PendingOverlay.Destroying)
            )
                return true;
        }
        return !IsLive(entity) && RevivalWaits(entity);
    }

    // The stored chain answers for the recorded one: they part only at an entity whose own move waits.
    bool MoveWaitsAbove(Entity entity)
    {
        if (!overlay.HasParents)
            return false;
        for (var node = entity; !node.IsDefault; node = hierarchy.ParentOf(node))
        {
            if (overlay.TryParent(node.Index, out _))
                return true;
        }
        return false;
    }

    bool LifeWaits(Entity entity)
    {
        if (!overlay.HasLifecycle)
            return false;
        for (var node = entity; !node.IsDefault; node = hierarchy.ParentOf(node))
        {
            if (
                overlay.HasMark(node.Index, PendingOverlay.Destroying)
                || overlay.TryParent(node.Index, out _)
            )
                return true;
        }
        return false;
    }

    // A walk records a link it adds and writes the payload of one it keeps at once, whatever waits.
    bool LinkWaits(int type, Entity source, Entity target) =>
        overlay.HasLifecycle
        && !Holds(byDelivery: false)
        && layout.Edges[type].Policy != TargetPolicy.RemoveEdge
        && (
            LifeWaits(source)
            || FateWaits(target)
            || (layout.Edges[type].Symmetric && FateWaits(source))
        );

    internal Entity ParentAsRecorded(Entity entity) =>
        overlay.TryParent(entity.Index, out var parent) ? parent : hierarchy.ParentOf(entity);

    internal void StageSet<T>(Entity entity, int type, in T value)
        where T : struct => Record(CommandKind.Set, entity, type, stage.PayloadFor(type, value));

    [OwnedBy(typeof(ComponentSlot<>))]
    internal void EditedRecorded(Entity entity, int type)
    {
        if (Tracking)
            stage.EditedTracked(entity, type);
    }

    internal int RecordRow<TRow>(Entity owner, int type, CommandKind kind, in TRow row)
        where TRow : struct
    {
        var payload = stage.Payloads<TRow>(type).Add(row);
        Record(kind, owner, type, payload);
        return payload;
    }

    // A waiting edge or row marks every end pending and its playback clears them; a waiting reparent marks only its child.
    void ForgetBatch(Entity batch)
    {
        stage.Drop(batch);
        overlay.Drop(batch.Index);
        ref var slot = ref allocator.Slots[batch.Index];
        if (overlay.HoldsPending(batch.Index))
            MarkPending(ref slot);
        else
            ClearPending(ref slot);
    }

    // A released index is reused at once, so nothing recorded about the entity may hold its successor back.
    void ForgetReleased(uint index) => overlay.Forget(index);

    // Not submitted: parallel commands apply after every serial write, a walk's included.
    bool WalkMayApply() =>
        !context.Iterating && !context.Playing && !context.BatchOpen && stage.IsEmpty;

    internal IterationScope BeginIteration()
    {
        context.EnterWalk(WalkMayApply());
        return new IterationScope(this, walk: true);
    }

    internal IterationScope BeginDelivery()
    {
        context.EnterDelivery();
        return new IterationScope(this, walk: false);
    }

    internal ref struct IterationScope(World world, bool walk)
    {
        World? world = world;
        Exception? fault;

        public void Fault(Exception error) => fault = error;

        public void Dispose()
        {
            if (world is not { } closing)
                return;
            world = null;
            if (closing.context.ExitIteration(walk, out var applies))
                closing.CloseWalk(applies, fault);
        }
    }

    internal PartitionScope BeginPartition(CommandBuffer[] buffers, int workers)
    {
        for (var i = 0; i < workers; i++)
            buffers[i] = RentBuffer(runSequence, 0);
        context.EnterPartition();
        return new PartitionScope(this, buffers, workers);
    }

    internal readonly ref struct PartitionScope(World world, CommandBuffer[] buffers, int workers)
    {
        // Index and tracked edits join even after a fault: the values already hold what the finished chunks wrote.
        public Exception? End(bool completed)
        {
            world.context.ExitPartition();
            var rented = buffers.AsSpan(0, workers);
            var conflict = world.ApplyIndexEdits(rented);
            foreach (var buffer in rented)
            {
                foreach (var (entity, type) in buffer.trackedEdits)
                    world.stage.EditedTracked(entity, type);
                buffer.trackedEdits.Clear();
                if (!completed)
                    world.DropRecordedValues(buffer);
                world.chunksVisited += buffer.chunksVisited;
                world.chunksSkipped += buffer.chunksSkipped;
                buffer.chunksVisited = buffer.chunksSkipped = 0;
                if (completed)
                    world.Submit(buffer);
                else
                    world.ReturnBuffer(buffer);
            }
            rented.Clear();
            // A later partitioned run in this system run plays back after this one's buffers.
            world.runSequence++;
            return conflict;
        }
    }

    [Effect(Effects.Settled)]
    internal void CheckSettled(string operation, Settle needs)
    {
        if (
            context.Unsettled(operation, needs, !stage.IsEmpty || submitted.Count > 0) is
            { } unsettled
        )
            throw new InvalidOperationException(unsettled);
    }

    internal static AggregateException Faulted(string run, Exception fault, Exception closing) =>
        new(
            closing is IndexConflictException
                ? $"{run} threw, and the rows it had written collide in a unique index."
                : $"{run} threw, and applying what it had recorded failed too.",
            fault,
            closing
        );
}
