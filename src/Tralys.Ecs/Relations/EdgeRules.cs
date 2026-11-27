using System.Runtime.CompilerServices;

namespace Tralys.Ecs;

internal enum EdgeStepKind : byte
{
    Link,
    Unlink,

    // Unlinks without freeing the payload's buffers, which move to the edge the next step links.
    Detach,

    // Every edge from Source except the one to Target.
    UnlinkFrom,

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

[InlineArray(4)]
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

    public EdgeSteps Normalize(CommandKind kind, Entity source, Entity target, Entity oldTarget)
    {
        var steps = new EdgeSteps();
        switch (kind)
        {
            case CommandKind.Relate:
                Link(ref steps, source, target);
                break;
            case CommandKind.Unrelate:
                steps.Add(EdgeStepKind.Unlink, source, target);
                break;
            case CommandKind.Retarget:
                steps.Add(EdgeStepKind.Detach, source, oldTarget);
                Link(ref steps, source, target);
                break;
            case CommandKind.ClearTargets:
                steps.Add(EdgeStepKind.UnlinkFrom, source, default);
                break;
            case CommandKind.ClearSources:
                steps.Add(EdgeStepKind.UnlinkTo, default, source);
                break;
        }
        return steps;
    }

    void Link(ref EdgeSteps steps, Entity source, Entity target)
    {
        if (Exclusive)
        {
            steps.Add(EdgeStepKind.UnlinkFrom, source, target);
            if (Symmetric && source != target)
                steps.Add(EdgeStepKind.UnlinkFrom, target, source);
        }
        steps.Add(EdgeStepKind.Link, source, target);
    }

    public EdgeChange Affects(in EdgeStep step, Entity source, Entity target)
    {
        var hit = step.Kind switch
        {
            EdgeStepKind.Link or EdgeStepKind.Unlink or EdgeStepKind.Detach => (
                step.Source == source && step.Target == target
            ) || (Symmetric && step.Source == target && step.Target == source),
            EdgeStepKind.UnlinkFrom => (step.Source == source && step.Target != target)
                || (Symmetric && step.Source == target && step.Target != source),
            _ => step.Target == target || (Symmetric && step.Target == source),
        };
        return !hit ? EdgeChange.Unchanged
            : step.Kind == EdgeStepKind.Link ? EdgeChange.Linked
            : EdgeChange.Unlinked;
    }

    public int Ends(in EdgeStep step, Span<(Entity Entity, EdgeRole Role)> ends)
    {
        var count = 0;
        if (step.Kind != EdgeStepKind.UnlinkTo)
        {
            ends[count++] = (step.Source, EdgeRole.Source);
            if (Symmetric)
                ends[count++] = (step.Source, EdgeRole.Target);
        }
        if (step.Kind is not EdgeStepKind.UnlinkFrom && !step.Target.IsDefault)
        {
            ends[count++] = (step.Target, EdgeRole.Target);
            if (Symmetric)
                ends[count++] = (step.Target, EdgeRole.Source);
        }
        return count;
    }
}
