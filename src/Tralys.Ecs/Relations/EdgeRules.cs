using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

internal enum EdgeWrite : byte
{
    Relate,
    Unrelate,
    Retarget,
    ClearTargets,
    ClearSources,
}

// Each step touches directed edges only; a symmetric relation's mirror is a step of its own.
internal enum EdgeStepKind : byte
{
    Link,
    Unlink,

    // Unlinks without freeing the payload's buffers, which move to the edge the next step links.
    Detach,

    // Every edge from Source except the one to Target.
    UnlinkFrom,

    // Every edge to Target except the one from Source.
    UnlinkTo,
}

internal readonly record struct EdgeStep(EdgeStepKind Kind, Entity Source, Entity Target);

internal enum EdgeChange : byte
{
    Unchanged,
    Linked,
    Unlinked,
}

internal enum EdgeRole : byte
{
    Source,
    Target,
}

[InlineArray(8)]
internal struct EdgeStepBuffer
{
    EdgeStep element;
}

internal struct EdgeSteps
{
    EdgeStepBuffer items;

    public int Count { get; private set; }

    public readonly EdgeStep this[int index] => items[index];

    public void Add(EdgeStepKind kind, Entity source, Entity target) =>
        items[Count++] = new EdgeStep(kind, source, target);
}

internal readonly struct EdgeRules
{
    public readonly bool Symmetric;
    public readonly bool Exclusive;
    public readonly TargetPolicy Policy;

    EdgeRules(bool symmetric, bool exclusive, TargetPolicy policy)
    {
        Symmetric = symmetric;
        Exclusive = exclusive;
        Policy = policy;
    }

    public static EdgeRules Of(ComponentDescriptor descriptor) =>
        new(
            (descriptor.RelationTraits & RelationTraits.Symmetric) != 0,
            (descriptor.RelationTraits & RelationTraits.Exclusive) != 0,
            descriptor.OnTargetDestroyed
        );

    public EdgeSteps Normalize(EdgeWrite write, Entity source, Entity target, Entity oldTarget)
    {
        var steps = new EdgeSteps();
        switch (write)
        {
            case EdgeWrite.Relate:
                Link(ref steps, source, target);
                break;
            case EdgeWrite.Unrelate:
                Directed(ref steps, EdgeStepKind.Unlink, source, target);
                break;
            case EdgeWrite.Retarget:
                Directed(ref steps, EdgeStepKind.Detach, source, oldTarget);
                Link(ref steps, source, target);
                break;
            case EdgeWrite.ClearTargets:
                Clear(ref steps, source, default);
                break;
            case EdgeWrite.ClearSources:
                steps.Add(EdgeStepKind.UnlinkTo, default, source);
                if (Symmetric)
                    steps.Add(EdgeStepKind.UnlinkFrom, source, default);
                break;
        }
        return steps;
    }

    void Directed(ref EdgeSteps steps, EdgeStepKind kind, Entity source, Entity target)
    {
        steps.Add(kind, source, target);
        if (Symmetric && source != target)
            steps.Add(kind, target, source);
    }

    void Clear(ref EdgeSteps steps, Entity entity, Entity kept)
    {
        steps.Add(EdgeStepKind.UnlinkFrom, entity, kept);
        if (Symmetric)
            steps.Add(EdgeStepKind.UnlinkTo, kept, entity);
    }

    void Link(ref EdgeSteps steps, Entity source, Entity target)
    {
        if (Exclusive)
        {
            Clear(ref steps, source, target);
            if (Symmetric && source != target)
                Clear(ref steps, target, source);
        }
        Directed(ref steps, EdgeStepKind.Link, source, target);
    }

    // A write landing after its target's release keeps every step but its links to that target, freeing a payload detached for one.
    public static EdgeSteps WithoutLinksTo(in EdgeSteps steps, Entity released)
    {
        var kept = new EdgeSteps();
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (
                step.Kind == EdgeStepKind.Link
                && (step.Source == released || step.Target == released)
            )
                continue;
            kept.Add(
                step.Kind == EdgeStepKind.Detach ? EdgeStepKind.Unlink : step.Kind,
                step.Source,
                step.Target
            );
        }
        return kept;
    }

    // A Throw relation refuses an edge whose live end would point at a dying one; a symmetric edge points both ways.
    public EdgeRole? Forbidden(bool sourceLives, bool targetLives) =>
        Policy != TargetPolicy.Throw ? null
        : sourceLives && !targetLives ? EdgeRole.Target
        : Symmetric && targetLives && !sourceLives ? EdgeRole.Source
        : null;

    public static EdgeChange Affects(in EdgeStep step, Entity source, Entity target)
    {
        var hit = step.Kind switch
        {
            EdgeStepKind.Link or EdgeStepKind.Unlink or EdgeStepKind.Detach => step.Source == source
                && step.Target == target,
            EdgeStepKind.UnlinkFrom => step.Source == source && step.Target != target,
            _ => step.Target == target && step.Source != source,
        };
        return !hit ? EdgeChange.Unchanged
            : step.Kind == EdgeStepKind.Link ? EdgeChange.Linked
            : EdgeChange.Unlinked;
    }

    public static int Ends(in EdgeStep step, Span<(Entity Entity, EdgeRole Role)> ends)
    {
        var count = 0;
        if (step.Kind != EdgeStepKind.UnlinkTo)
            ends[count++] = (step.Source, EdgeRole.Source);
        if (step.Kind != EdgeStepKind.UnlinkFrom && !step.Target.IsDefault)
            ends[count++] = (step.Target, EdgeRole.Target);
        return count;
    }
}
