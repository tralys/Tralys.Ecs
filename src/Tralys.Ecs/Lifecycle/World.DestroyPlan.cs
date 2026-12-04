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

    // A cascade releases a wave later and may yet be spared, so only a source of the same or an earlier wave goes first.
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
                    var wave = doomedWaves[source.Index];
                    if (
                        (wave != 0 && wave <= doomedWaves[target.Index])
                        || !Lives(source, Liveness.Applying)
                    )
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
                    attributed?.InheritDestroy(member.Index, root.Index);
            }
        }
        foreach (var member in finalising)
        {
            var first = cascadeRoots.Count;
            CascadeSources(member, 2, cascadeRoots);
            for (var c = first; c < cascadeRoots.Count; c++)
                attributed?.InheritDestroy(cascadeRoots[c].Index, member.Index);
        }
        EndDoomed();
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
