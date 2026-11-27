using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

public sealed partial class World
{
    internal int iterationDepth;

    // Serial walks only; iterationDepth also counts observer delivery and partitioned runs.
    internal int walkDepth;
    bool walkApplies;

    readonly HashSet<(uint Entity, int Type)> recordedSources = [];
    readonly HashSet<(uint Entity, int Type)> recordedTargets = [];
    readonly HashSet<(uint Entity, int Type)> waitingRows = [];

    // A cancel under a dying ancestor records a move to no parent, since it unparents when it applies.
    readonly Dictionary<uint, Entity> recordedParents = [];

    // A walk and a frozen plan hold every write that reshapes; observer delivery holds only component structure, creates and detaches.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool Holds(bool byDelivery) =>
        walkDepth > 0 || planFrozen || (byDelivery && iterationDepth > 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool Waits(in EntitySlot slot) => slot.Pending || slot.State == LifecycleState.Reserved;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool RecordsStructure(in EntitySlot slot) => Holds(byDelivery: true) || Waits(slot);

    // A value write lands at once unless only its enable flip is recorded; an add, remove or flip waits whenever the entity's structure does.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool Records(in EntitySlot slot, in ValueLocation location, bool structural) =>
        structural ? RecordsStructure(slot) : location.FlipRecorded;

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
        FindRows<TKey, TRow>() is { } store
        && store.BlockOf(owner) is { } block
        && store.Find(block, key) >= 0;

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
        var rules = layout.Edges[type];
        for (record = stage.count - 1; record >= 0; record--)
        {
            ref readonly var recorded = ref stage.records[record];
            if (recorded.Type != type)
                continue;
            var steps = rules.Normalize(
                recorded.Kind,
                recorded.Entity,
                recorded.Other,
                recorded.OldTarget
            );
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                if (
                    rules.Affects(steps[i], source, target)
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
        !source.IsDefault
        && (
            Reserved(source)
            || (recordedSources.Count > 0 && recordedSources.Contains((source.Index, type)))
        );

    bool TargetWaits(Entity target, int type) =>
        !target.IsDefault
        && (
            Reserved(target)
            || (recordedTargets.Count > 0 && recordedTargets.Contains((target.Index, type)))
        );

    bool EdgeWaits(in EdgeSteps steps, int type)
    {
        var rules = layout.Edges[type];
        Span<(Entity Entity, EdgeRole Role)> ends = stackalloc (Entity, EdgeRole)[4];
        for (var i = 0; i < steps.Count; i++)
        {
            var count = rules.Ends(steps[i], ends);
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
        Reserved(owner) || (waitingRows.Count > 0 && waitingRows.Contains((owner.Index, type)));

    // Every end a waiting write reaches waits with it, so a later write to either end keeps call order.
    void NoteRecordedEdge(in EdgeSteps steps, int type)
    {
        var rules = layout.Edges[type];
        Span<(Entity Entity, EdgeRole Role)> ends = stackalloc (Entity, EdgeRole)[4];
        for (var i = 0; i < steps.Count; i++)
        {
            var count = rules.Ends(steps[i], ends);
            for (var e = 0; e < count; e++)
            {
                var (entity, role) = ends[e];
                (role == EdgeRole.Source ? recordedSources : recordedTargets).Add(
                    (entity.Index, type)
                );
                MarkPending(ref allocator.Slots[entity.Index]);
            }
        }
    }

    void Stage(
        CommandKind kind,
        Entity entity,
        int type = -1,
        int payload = -1,
        LifecycleReason reason = default
    )
    {
        var index = entity.Index;
        ref var slot = ref allocator.Slots[index];
        switch (kind)
        {
            case CommandKind.Set:
                overlay.Set(index, type, true, payload);
                overlay.SetEnabled(index, type, true);
                break;
            case CommandKind.Remove:
                overlay.Set(index, type, false, -1);
                break;
            case CommandKind.Enable or CommandKind.Disable:
                overlay.Flip(index, type, kind == CommandKind.Enable);
                break;
            case CommandKind.Destroy or CommandKind.CancelDestroy:
                overlay.Mark(index, PendingOverlay.Destroying, kind == CommandKind.Destroy);
                break;
            case CommandKind.Detach or CommandKind.Reattach:
                overlay.Mark(index, PendingOverlay.Detaching, kind == CommandKind.Detach);
                break;
        }
        stage.Record(kind, entity, type, payload, reason);
        MarkPending(ref slot);
    }

    // Spares what reads see dying: its own destroy, or an ancestor's, which leaves the entity rescued; anything else is not recorded.
    bool StageCancel(Entity entity)
    {
        var cancel = CancelOf(entity, asRecorded: true);
        if (cancel == CancelKind.None)
            return false;
        Stage(CommandKind.CancelDestroy, entity);
        if (cancel == CancelKind.Unparent)
            recordedParents[entity.Index] = default;
        return true;
    }

    internal void NoteRecordedParent(Entity child, Entity parent) =>
        recordedParents[child.Index] = parent;

    internal Entity ParentAsRecorded(Entity entity) =>
        recordedParents.Count > 0 && recordedParents.TryGetValue(entity.Index, out var parent)
            ? parent
            : hierarchy.ParentOf(entity);

    internal void StageSet<T>(Entity entity, int type, in T value)
        where T : struct => Stage(CommandKind.Set, entity, type, stage.PayloadFor(type, value));

    [OwnedBy(typeof(StoredSlot<>), typeof(RecordedSlot<>))]
    internal void EditedRecorded(Entity entity, int type)
    {
        if (Tracking)
            stage.EditedTracked(entity, type);
    }

    internal int RecordRow<TRow>(Entity owner, int type, CommandKind kind, in TRow row)
        where TRow : struct
    {
        var payload = stage.RecordValue(kind, owner, row);
        waitingRows.Add((owner.Index, type));
        MarkPending(ref allocator.Slots[owner.Index]);
        return payload;
    }

    internal void ForgetWaiting()
    {
        recordedSources.Clear();
        recordedTargets.Clear();
        waitingRows.Clear();
        recordedParents.Clear();
    }

    // Not submitted: parallel commands apply after every serial write, a walk's included.
    bool WalkMayApply() => iterationDepth == 0 && !playing && openBatches == 0 && stage.IsEmpty;

    internal IterationScope BeginIteration()
    {
        if (walkDepth == 0)
            walkApplies = WalkMayApply();
        iterationDepth++;
        walkDepth++;
        return new IterationScope(this, walk: true);
    }

    internal IterationScope BeginDelivery()
    {
        iterationDepth++;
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
            if (closing.iterationDepth > 0)
                closing.iterationDepth--;
            if (
                walk
                && closing.walkDepth > 0
                && --closing.walkDepth == 0
                && closing.walkApplies
                && closing.iterationDepth == 0
            )
                closing.ApplyWalk(fault);
        }
    }
}
