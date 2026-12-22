using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

public sealed partial class World
{
    readonly List<Entity> doomed = [];
    int[] doomedWaves = [];

    TargetPolicyException? SurvivorOf(Entity root)
    {
        BeginDoomed();
        DoomSubtree(root, 1);
        DoomCascades();
        return FindSurvivor();
    }

    void Doom(Entity entity, int wave)
    {
        doomedWaves[entity.Index] = wave;
        doomed.Add(entity);
    }

    void BeginDoomed()
    {
        if (doomedWaves.Length < allocator.Capacity)
            Array.Resize(ref doomedWaves, Math.Max(allocator.Capacity, doomedWaves.Length * 2));
    }

    // With keepDying, a descendant pending destroy itself keeps its own fate, and so does its subtree.
    void DoomSubtree(Entity root, int wave, bool keepDying = false)
    {
        var count = 0;
        Push(ref count, root);
        while (count > 0)
        {
            var entity = walk[--count];
            if (
                doomedWaves[entity.Index] != 0
                || (keepDying && entity != root && OwnsDestroy(allocator.Slots[entity.Index]))
            )
                continue;
            Doom(entity, wave);
            foreach (var child in hierarchy.ChildrenOf(entity))
                Push(ref count, child);
        }
    }

    void DoomCascades()
    {
        for (var i = 0; i < doomed.Count; i++)
            CascadeSources(doomed[i], doomedWaves[doomed[i].Index] + 1, null);
    }

    // A DestroySource relation destroys target's sources a wave later: a plan dooms their subtrees, a release lists them in roots.
    void CascadeSources(Entity target, int wave, List<Entity>? roots)
    {
        foreach (var store in relations)
        {
            if (store is not { Policy: TargetPolicy.DestroySource })
                continue;
            foreach (var source in store.SourcesOf(target))
            {
                if (doomedWaves[source.Index] != 0)
                    continue;
                if (roots is null)
                    DoomSubtree(source, wave);
                else
                {
                    Doom(source, wave);
                    roots.Add(source);
                }
            }
        }
    }

    // Undecided: whether root dies at all waits, so any policy that would speak counts.
    bool DoomWaits(Entity root, bool undecided = false)
    {
        if (!undecided && !overlay.HasLifecycle && !overlay.HasEdges)
            return false;
        BeginDoomed();
        DoomSubtree(root, 1);
        var waits =
            LeavesDoomed(root) || (guardsTargets && AnyThrowLink() && PolicyWaits(root, undecided));
        EndDoomed();
        return waits;
    }

    bool LeavesDoomed(Entity root)
    {
        if (!overlay.HasParents)
            return false;
        foreach (var member in doomed)
        {
            if (
                overlay.JoinedThenLeft(member.Index)
                || (member != root && overlay.TryParent(member.Index, out _))
            )
                return true;
        }
        return false;
    }

    bool PolicyWaits(Entity root, bool undecided)
    {
        DoomCascades();
        if (LeavesDoomed(root) || SurvivorWaits(0, undecided))
            return true;
        var stored = doomed.Count;
        DoomJoining();
        return doomed.Count > stored && SurvivorWaits(stored, undecided: true);
    }

    // What only waits to join lands one move at a time, so from there on no source goes with its target.
    bool SurvivorWaits(int from, bool undecided)
    {
        foreach (var store in relations)
        {
            if (store is null || store.Policy == TargetPolicy.RemoveEdge)
                continue;
            for (var i = from; i < doomed.Count; i++)
            {
                var target = doomed[i];
                if (overlay.TargetWaits(target.Index, store.Type))
                    return true;
                foreach (var source in store.SourcesOf(target))
                {
                    if (
                        overlay.SourceWaits(source.Index, store.Type)
                        || (
                            store.Policy == TargetPolicy.Throw
                            && (from > 0 || !GoesFirst(source, target))
                            && (LifeWaits(source) || (undecided && IsLive(source)))
                        )
                    )
                        return true;
                }
            }
        }
        return false;
    }

    void DoomJoining()
    {
        bool grew;
        do
        {
            grew = false;
            var moves = overlay.Moves;
            while (moves.MoveNext())
            {
                var (child, parent) = moves.Current;
                if (
                    parent.IsDefault
                    || doomedWaves[parent.Index] is not (var wave and > 0)
                    || doomedWaves[child] != 0
                )
                    continue;
                DoomSubtree(new Entity(child, allocator.Slots[child].Generation), wave);
                grew = true;
            }
            if (grew)
                DoomCascades();
        } while (grew);
    }

    // A waiting destroy, cancel or move is judged by the edges there as it lands, so it decides those onto whatever it may take along.
    bool FateWaits(Entity entity)
    {
        BeginDoomed();
        for (var i = 0; i < stage.count; i++)
        {
            ref readonly var record = ref stage.records[i];
            if (
                record.Kind
                    is CommandKind.Destroy
                        or CommandKind.CancelDestroy
                        or CommandKind.SetParent
                && allocator.IsCurrent(record.Entity)
            )
                DoomSubtree(record.Entity, 1);
        }
        DoomCascades();
        var waits = doomedWaves[entity.Index] != 0;
        EndDoomed();
        return waits;
    }

    bool RevivalWaits(Entity root, bool undecided = false)
    {
        if (!undecided && !overlay.HasLifecycle && !overlay.HasEdges)
            return false;
        BeginDoomed();
        DoomSubtree(root, 1, keepDying: true);
        var waits =
            RevivedMoves(root)
            || (guardsTargets && AnyThrowLink() && RevivedTargetWaits(root, undecided));
        EndDoomed();
        return waits;
    }

    bool RevivedMoves(Entity root)
    {
        foreach (var member in doomed)
        {
            if (member != root && overlay.Reparented(member.Index))
                return true;
        }
        return false;
    }

    bool RevivedTargetWaits(Entity root, bool undecided)
    {
        foreach (var member in doomed)
        {
            if (member != root && overlay.HasMark(member.Index, PendingOverlay.Destroying))
                return true;
        }
        foreach (var store in relations)
        {
            if (store is not { Policy: TargetPolicy.Throw })
                continue;
            foreach (var member in doomed)
            {
                if (overlay.SourceWaits(member.Index, store.Type))
                    return true;
                for (var edge = store.EdgeCount(member) - 1; edge >= 0; edge--)
                {
                    var target = store.EdgeTarget(member, edge);
                    if (
                        overlay.TargetWaits(target.Index, store.Type)
                        || (
                            doomedWaves[target.Index] == 0
                            && (LifeWaits(target) || (undecided && !IsLive(target)))
                        )
                    )
                        return true;
                }
            }
        }
        return false;
    }

    bool AnyThrowLink()
    {
        foreach (var store in relations)
        {
            if (
                store is { Policy: TargetPolicy.Throw }
                && (store.HasTargets || overlay.LinksWait(store.Type))
            )
                return true;
        }
        return false;
    }

    // A cascade releases a wave later and may yet be spared, so only a source of the same or an earlier wave goes first.
    bool GoesFirst(Entity source, Entity target) =>
        doomedWaves[source.Index] is var wave and not 0 && wave <= doomedWaves[target.Index];

    // A source whose recorded destroy may yet be spared counts as going: sparing it has every pending root judged again.
    TargetPolicyException? FindSurvivor()
    {
        foreach (var store in relations)
        {
            if (store is not { Policy: TargetPolicy.Throw })
                continue;
            foreach (var target in doomed)
            {
                foreach (var source in store.SourcesOf(target))
                {
                    if (GoesFirst(source, target) || !IsLive(source))
                        continue;
                    EndDoomed();
                    var name = registry[store.Type].Name;
                    return new TargetPolicyException(
                        $"{target} is the target of {name} from {source}, which outlives it; {name} forbids destroying a target with surviving sources."
                    );
                }
            }
        }
        EndDoomed();
        return null;
    }

    void EndDoomed()
    {
        foreach (var entity in doomed)
            doomedWaves[entity.Index] = 0;
        doomed.Clear();
    }

    TargetPolicyException? RevivalFault(Entity root)
    {
        if (!guardsTargets || !AnyThrowEdge())
            return null;
        BeginDoomed();
        DoomSubtree(root, 1, keepDying: true);
        foreach (var store in relations)
        {
            if (store is not { Policy: TargetPolicy.Throw })
                continue;
            foreach (var member in doomed)
            {
                for (var edge = store.EdgeCount(member) - 1; edge >= 0; edge--)
                {
                    var target = store.EdgeTarget(member, edge);
                    if (doomedWaves[target.Index] != 0 || Lives(target, Liveness.Applying))
                        continue;
                    EndDoomed();
                    var name = registry[store.Type].Name;
                    return new TargetPolicyException(
                        $"{member} cannot leave pending destroy while its {name} edge points at dying {target}; {name} forbids destroying a target with surviving sources."
                    );
                }
            }
        }
        EndDoomed();
        return null;
    }

    // The sources a cascade destroys next are read now, before a release clears the edges that name them.
    void PlanRelease(int rootCount)
    {
        finalising.Clear();
        cascadeRoots.Clear();
        BeginDoomed();
        for (var i = 0; i < rootCount; i++)
        {
            var root = pendingDestroys[i];
            ref var slot = ref allocator.Current(root);
            if (Unsafe.IsNullRef(ref slot) || !OwnsDestroy(slot) || doomedWaves[root.Index] != 0)
                continue;
            var first = finalising.Count;
            AppendChildrenFirst(root, finalising);
            for (var f = first; f < finalising.Count; f++)
            {
                var member = finalising[f];
                if (!OwnsDestroy(allocator.Slots[member.Index]))
                    InheritDestroy(member, root);
            }
        }
        foreach (var member in finalising)
        {
            var first = cascadeRoots.Count;
            CascadeSources(member, 2, cascadeRoots);
            for (var c = first; c < cascadeRoots.Count; c++)
                InheritDestroy(cascadeRoots[c], member);
        }
        EndDoomed();
    }

    void InheritDestroy(Entity entity, Entity from)
    {
        allocator.Slots[entity.Index].DestroyUntracked = allocator
            .Slots[from.Index]
            .DestroyUntracked;
        attributed?.InheritDestroy(entity.Index, from.Index);
    }

    // Children first, so a subtree is released bottom-up and each parent is still whole while its children go.
    void AppendChildrenFirst(Entity root, List<Entity> into)
    {
        var start = doomed.Count;
        DoomSubtree(root, 1);
        for (var d = doomed.Count - 1; d >= start; d--)
            into.Add(doomed[d]);
    }

    // Every child of a member must be a member, as a subset is once the children it leaves behind are unparented.
    Entity[] ReleaseOrder(ReadOnlySpan<Entity> members)
    {
        var order = new List<Entity>(members.Length);
        BeginDoomed();
        foreach (var member in members)
            AppendChildrenFirst(member, order);
        EndDoomed();
        return [.. order];
    }
}
