using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

/// <summary>Thrown when an operation would leave a <see cref="TargetPolicy.Throw"/> relation's live source pointing at a destroyed
/// target: destroying the target, parenting it under a dying entity, relating to a dying entity, or cancelling the destroy of a source
/// whose target is dying. Nothing changed; from a playback, the command was dropped or the destroy spared.</summary>
public sealed class TargetPolicyException(string message) : InvalidOperationException(message);

public sealed partial class World
{
    internal readonly RelationStore?[] relations;
    readonly bool guardsTargets;

    RelationStore<R>? FindRelations<R>()
        where R : struct, IRelation =>
        Unsafe.As<RelationStore<R>?>(relations[layout.RelationSlot[registry.IndexOf<R>()]]);

    internal unsafe RelationStore RelationsOf(int type)
    {
        var slot = layout.RelationSlot[type];
        if (slot < 0)
            throw new InvalidOperationException($"{registry[type].Name} is not a relation.");
        return relations[slot] ??= registry[type].Ops.CreateRelation(this, type, registry[type]);
    }

    RelationStore<R> RelationsOf<R>()
        where R : struct, IRelation =>
        Unsafe.As<RelationStore<R>>(RelationsOf(registry.IndexOf<R>()));

    /// <summary>Adds the edge <paramref name="source"/> → <paramref name="target"/>, or, when the edge exists with a payload whose bytes
    /// differ, replaces the payload and logs <see cref="LogKind.RelationChanged"/>. An exclusive relation first drops the source's other
    /// target; a symmetric one adds the mirror edge too. Inside a query walk a new edge waits until the walk closes; a payload change
    /// applies at once. Outside one, an edge of a relation that throws or destroys its sources with a target waits for the next playback
    /// while a waiting destroy, cancel or reparent decides whether either end lives, itself or through a cascade.</summary>
    [Effect(Effects.Mutates)]
    [Writes]
    public void Relate<R>(
        Entity source,
        Entity target,
        in R payload = default,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where R : struct, IRelation
    {
        At(file, line);
        RelateEdge(source, target, payload);
    }

    void RelateEdge<R>(Entity source, Entity target, in R payload)
        where R : struct, IRelation
    {
        CheckWritable();
        var type = registry.IndexOf<R>();
        var steps = layout.Edges[type].Normalize(EdgeWrite.Relate, source, target, default);
        var store = RelatableStore<R>(source, target);
        if (
            RecordsEdge<R>(in steps, source, target, type, adds: true)
            || LinkWaits(type, source, target)
        )
        {
            CheckRelatable(type, source, target, Liveness.Recorded);
            RecordEdge(type, CommandKind.Relate, source, target, payload);
            return;
        }
        CheckRelatable(type, source, target);
        store.Apply(in steps, payload, default);
        VerifyInvariants();
    }

    RelationStore<R> RelatableStore<R>(Entity source, Entity target)
        where R : struct, IRelation
    {
        Slot(source);
        Slot(target);
        return RelationsOf<R>();
    }

    internal void CheckRelatable(
        int type,
        Entity source,
        Entity target,
        Liveness view = Liveness.Applying
    )
    {
        var sourceLives = Lives(source, view);
        var targetLives = Lives(target, view);
        // Beside an end already dying, one whose recorded destroy may yet be spared is dying too: sparing it has the other judged again.
        if (view == Liveness.Applying && sourceLives != targetLives)
        {
            sourceLives = IsLive(source);
            targetLives = IsLive(target);
        }
        if (Unrelatable(type, source, sourceLives, target, targetLives) is { } error)
            throw error;
    }

    internal TargetPolicyException? Unrelatable(
        int type,
        Entity source,
        bool sourceLives,
        Entity target,
        bool targetLives
    ) =>
        layout.Edges[type].Forbidden(sourceLives, targetLives) switch
        {
            EdgeRole.Target => DyingTarget(registry[type], target),
            EdgeRole.Source => DyingTarget(registry[type], source),
            _ => null,
        };

    static TargetPolicyException DyingTarget(ComponentDescriptor relation, Entity target) =>
        new(
            $"{target} is being destroyed and {relation.Name} forbids destroying a target with surviving sources."
        );

    internal enum Liveness : byte
    {
        Applying,
        Recorded,
    }

    bool Lives(Entity entity, Liveness view) =>
        view == Liveness.Recorded
            ? allocator.IsCurrent(entity) && !AwayAsRecorded(entity, dying: true, detached: false)
            : IsLive(entity) || DyingProvisionally(entity);

    bool DyingProvisionally(Entity entity)
    {
        if (provisional.Count == 0 || !allocator.IsCurrent(entity))
            return false;
        var dying = false;
        for (var node = entity; !node.IsDefault; node = hierarchy.ParentOf(node))
        {
            if (allocator.Slots[node.Index].State != LifecycleState.PendingDestroy)
                continue;
            if (!provisional.Contains(node))
                return false;
            dying = true;
        }
        return dying;
    }

    /// <summary>Removes the edge <paramref name="source"/> → <paramref name="target"/>, and its mirror for a symmetric relation; false
    /// when there is none, counting the edge writes that wait. Applies at once unless a query walk is open, either end was created by an
    /// observer, or either end has an edge waiting; then it waits too, until the walk closes or the next playback.</summary>
    [Effect(Effects.Mutates)]
    [Writes]
    public bool Unrelate<R>(
        Entity source,
        Entity target,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where R : struct, IRelation
    {
        At(file, line);
        CheckWritable();
        if (!allocator.IsCurrent(source) || !allocator.IsCurrent(target))
            return false;
        var type = registry.IndexOf<R>();
        var steps = layout.Edges[type].Normalize(EdgeWrite.Unrelate, source, target, default);
        if (RecordsEdge<R>(in steps, source, target, type, adds: false))
        {
            var related = RelatedAsRecorded<R>(source, target, type);
            RecordEdge(type, CommandKind.Unrelate, source, target);
            return related;
        }
        return FindRelations<R>()?.Apply(in steps, default(R), default) == true;
    }

    /// <summary>Moves the edge to <paramref name="newTarget"/>, keeping its payload; inside a query walk the move waits until the walk
    /// closes, and outside one where <see cref="Relate{R}"/> would wait for it.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="source"/> has no edge to <paramref name="oldTarget"/>, counting the
    /// edge writes that wait.</exception>
    [Effect(Effects.Mutates)]
    [Writes]
    public void Retarget<R>(
        Entity source,
        Entity oldTarget,
        Entity newTarget,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where R : struct, IRelation
    {
        At(file, line);
        CheckWritable();
        if (!allocator.IsCurrent(source) || !allocator.IsCurrent(oldTarget))
            throw NoEdge<R>(source, oldTarget);
        var type = registry.IndexOf<R>();
        if (!RelatedAsRecorded<R>(source, oldTarget, type))
            throw NoEdge<R>(source, oldTarget);
        var steps = layout.Edges[type].Normalize(EdgeWrite.Retarget, source, newTarget, oldTarget);
        var store = RelatableStore<R>(source, newTarget);
        if (RecordsEdge(in steps, type) || LinkWaits(type, source, newTarget))
        {
            CheckRelatable(type, source, newTarget, Liveness.Recorded);
            RecordEdge(
                type,
                CommandKind.Retarget,
                source,
                newTarget,
                PayloadAsRecorded<R>(source, oldTarget, type),
                oldTarget
            );
            return;
        }
        CheckRelatable(type, source, newTarget);
        store.Retarget(in steps, source, oldTarget);
        VerifyInvariants();
    }

    static InvalidOperationException NoEdge<R>(Entity source, Entity target) =>
        new($"{source} has no {typeof(R).Name} edge to {target}.");

    /// <summary>The <typeparamref name="R"/> edge <paramref name="source"/> → <paramref name="target"/> exists.</summary>
    [Effect(Effects.None)]
    public bool HasRelation<R>(Entity source, Entity target)
        where R : struct, IRelation
    {
        return (FindRelations<R>()?.IndexOf(source, target) ?? -1) >= 0;
    }

    /// <summary>The payload of the <typeparamref name="R"/> edge from <paramref name="source"/> to <paramref name="target"/>.</summary>
    /// <returns>False when there is no such edge.</returns>
    [Effect(Effects.None)]
    public bool TryGetRelation<R>(Entity source, Entity target, out R payload)
        where R : struct, IRelation
    {
        if (FindRelations<R>() is { } store && store.IndexOf(source, target) is var at and >= 0)
        {
            payload = store.EdgesOf(source)[at].Payload;
            return true;
        }
        payload = default;
        return false;
    }

    /// <summary>The targets of <paramref name="source"/>'s <typeparamref name="R"/> edges, in the order they were related; empty when it
    /// has none. The list throws once an edge of <typeparamref name="R"/> from <paramref name="source"/> is made or broken, though one
    /// read while it had none may stay empty.</summary>
    [Effect(Effects.None)]
    public RelationTargets<R> Targets<R>(Entity source)
        where R : struct, IRelation
    {
        return FindRelations<R>() is { } store && store.EdgeListOf(source) is var list and >= 0
            ? new(store.EdgeLists, list)
            : default;
    }

    /// <summary>The entities with an edge to <paramref name="target"/>, in the order they were related. The list throws once an edge of
    /// <typeparamref name="R"/> to <paramref name="target"/> is made or broken, though one read while it had none may stay empty; take <see cref="SnapshotSources{R}"/> to edit it while
    /// walking.</summary>
    [Effect(Effects.None)]
    public EntityList Sources<R>(Entity target)
        where R : struct, IRelation
    {
        return FindRelations<R>() is { } store ? store.ListSources(target) : default;
    }

    /// <summary>Removes every <typeparamref name="R"/> edge from <paramref name="source"/>; inside a query walk, once the walk closes.</summary>
    [Effect(Effects.Mutates)]
    [Writes]
    public void ClearTargets<R>(
        Entity source,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where R : struct, IRelation
    {
        At(file, line);
        CheckWritable();
        if (!allocator.IsCurrent(source))
            return;
        var type = registry.IndexOf<R>();
        var steps = layout.Edges[type].Normalize(EdgeWrite.ClearTargets, source, default, default);
        if (RecordsEdge(in steps, type))
        {
            RecordEdge(type, CommandKind.ClearTargets, source, default);
            return;
        }
        FindRelations<R>()?.Apply(in steps, default(R), default);
    }

    /// <summary>Removes every <typeparamref name="R"/> edge to <paramref name="target"/>; inside a query walk, once the walk closes.</summary>
    [Effect(Effects.Mutates)]
    [Writes]
    public void ClearSources<R>(
        Entity target,
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0
    )
        where R : struct, IRelation
    {
        At(file, line);
        CheckWritable();
        if (!allocator.IsCurrent(target))
            return;
        var type = registry.IndexOf<R>();
        var steps = layout.Edges[type].Normalize(EdgeWrite.ClearSources, target, default, default);
        if (RecordsEdge(in steps, type))
        {
            RecordEdge(type, CommandKind.ClearSources, target, default);
            return;
        }
        FindRelations<R>()?.Apply(in steps, default(R), default);
    }

    internal ulong RelatedVersionOf<R>(Entity source)
        where R : struct, IRelation => FindRelations<R>()?.RelatedVersionOf(source) ?? 0;

    bool HasThrowRelation()
    {
        for (var type = 0; type < registry.IndexBound; type++)
        {
            if (layout.RelationSlot[type] >= 0 && layout.Edges[type].Policy == TargetPolicy.Throw)
                return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void CheckTargetPolicy(Entity root)
    {
        if (guardsTargets && Lives(root, Liveness.Applying) && AnyThrowEdge())
            CheckSurvivingSources(root);
    }

    bool AnyThrowEdge()
    {
        foreach (var store in relations)
        {
            if (store is { Policy: TargetPolicy.Throw, HasTargets: true })
                return true;
        }
        return false;
    }

    void CheckSurvivingSources(Entity root)
    {
        if (SurvivorOf(root) is { } error)
            throw error;
    }

    internal void Propagate(Entity entity, int type, ulong at)
    {
        if (holdsRaises)
        {
            heldRaises.Add((entity, type));
            return;
        }
        if (layout.PropagatesToAncestors[type] && !hierarchy.IsEmpty)
            hierarchy.RaiseAncestors(entity, at);
        if (!layout.PropagatesToSources[type])
            return;
        foreach (var store in relations)
            store?.RaiseSources(entity, at);
    }
}
