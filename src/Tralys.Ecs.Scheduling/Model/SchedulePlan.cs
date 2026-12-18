using System.Diagnostics.CodeAnalysis;

namespace Tralys.Ecs;

/// <summary>One step of a linearised schedule: a system, or a named playback point.</summary>
internal readonly record struct ScheduleStep(int Slot, bool FinalizesDestroys, string? Name)
{
    [MemberNotNullWhen(false, nameof(Name))]
    public bool IsSystem => Name is null;

    public static ScheduleStep System(int slot) => new(slot, false, null);
}

/// <summary>How a build orders what no declared edge does, and whether an edge may name what the schedule lacks.</summary>
internal readonly record struct OrderPolicy(bool ReverseTies, bool AllowAbsentTargets);

internal sealed class SetGraph(Registry registry, List<string> problems)
{
    readonly Dictionary<Type, SetOrder[]> chains = [];
    readonly HashSet<Type> reported = [];
    readonly HashSet<Type> undescribed = [];

    public bool Undescribed(Type set) => undescribed.Contains(set);

    public SetOrder[] Chain(Type set)
    {
        if (chains.TryGetValue(set, out var known))
            return known;
        var chain = new List<SetOrder>();
        for (Type? current = set; current is not null; current = chain[^1].Parent)
        {
            var at = chain.FindIndex(c => c.Set == current);
            if (at >= 0)
            {
                var cycle = chain.Skip(at).Select(c => c.Set).ToList();
                if (!cycle.Exists(reported.Contains))
                    problems.Add(
                        $"Set {current.Name} sits in itself: {string.Join(" in ", cycle.Select(c => c.Name))} in {current.Name}."
                    );
                reported.UnionWith(cycle);
                break;
            }
            if (registry.FindSet(current) is not { } order)
            {
                if (reported.Add(current))
                    problems.Add(
                        $"Set {current.Name} is in no module of the world's registry; pass its assembly's module to Registry.Build."
                    );
                undescribed.Add(set);
                break;
            }
            chain.Add(order);
        }
        return chains[set] = [.. chain];
    }
}

/// <summary>A schedule's systems in run order with its named playback points, and where each set's steps begin and end. Sets run in
/// declaration order, then the systems in no set; within each, systems run in the order their declared edges require, and those no edge
/// orders in the order they were added.</summary>
internal sealed class SchedulePlan(ScheduleStep[] steps, (int Start, int End)[] setRanges)
{
    public readonly ScheduleStep[] Steps = steps;

    /// <summary>Each declared set's steps, by its index in the declaration, from its first system to past its last; empty when the
    /// set has no systems.</summary>
    public readonly (int Start, int End)[] SetRanges = setRanges;

    /// <summary>The index of the declared set whose first system each step is, or -1.</summary>
    public readonly int[] SetStartingAt = StartsOf(steps.Length, setRanges);
    public readonly bool FinalizesAtPoint = steps.Any(s => s.FinalizesDestroys);

    public bool FinalizesWithin(int start, int end)
    {
        for (var step = start; step < end; step++)
        {
            if (Steps[step].FinalizesDestroys)
                return true;
        }
        return false;
    }

    public static SchedulePlan Build(
        ScheduleDeclaration declaration,
        List<SystemSlot> slots,
        OrderPolicy policy,
        Registry registry
    )
    {
        var problems = new List<string>();
        var graph = new SetGraph(registry, problems);
        var sets = declaration.Sets.Count;
        var setIndex = new Dictionary<Type, int>();
        for (var set = 0; set < sets; set++)
        {
            if (!setIndex.TryAdd(declaration.Sets[set], set))
                problems.Add($"{declaration.Name} lists set {declaration.Sets[set].Name} twice.");
        }
        for (var set = 0; set < sets; set++)
        {
            var inner = declaration.Sets[set];
            if (
                setIndex[inner] == set
                && graph.Chain(inner).Skip(1).FirstOrDefault(s => setIndex.ContainsKey(s.Set))
                    is { } holder
            )
                problems.Add(
                    $"{declaration.Name} lists set {inner.Name} and set {holder.Set.Name}, which holds it; list one of them, since the sets a schedule lists run apart."
                );
        }
        var setOf = new int[slots.Count];
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            var name = slot.Descriptor.Name;
            setOf[i] = sets;
            var own = slot.Descriptor.Order.Set;
            var listed = own is null
                ? null
                : graph.Chain(own).FirstOrDefault(s => setIndex.ContainsKey(s.Set))?.Set;
            if (slot.ConfiguredSet is { } configured)
            {
                if (!setIndex.TryGetValue(configured, out var index))
                    problems.Add(
                        $"{name} is in set {configured.Name}, which {declaration.Name} does not list."
                    );
                else if (listed is not null && listed != configured)
                    problems.Add(
                        $"{name} is declared in set {listed.Name} and configured into {configured.Name}."
                    );
                else
                    setOf[i] = index;
            }
            else if (listed is not null)
                setOf[i] = setIndex[listed];
            else if (own is not null && !graph.Undescribed(own))
                problems.Add(
                    $"{name} is in set {own.Name}, which {declaration.Name} does not list, nor any set it sits in."
                );
        }

        var bounds = new int[sets + 2];
        foreach (var set in setOf)
            bounds[set + 1]++;
        for (var set = 1; set < bounds.Length; set++)
            bounds[set] += bounds[set - 1];
        var order =
            problems.Count == 0
                ? SystemSort.Order(declaration, slots, setOf, setIndex, graph, policy, problems)
                : AddOrder(setOf, bounds);
        var position = new int[slots.Count];
        for (var at = 0; at < order.Length; at++)
            position[order[at]] = at;

        var points = new List<(int Gap, PlaybackPointDeclaration Point)>();
        var names = new HashSet<string>();
        var finalizing = 0;
        foreach (var point in declaration.Points)
        {
            if (!names.Add(point.Name))
                problems.Add($"{declaration.Name} declares playback point {point.Name} twice.");
            if (point.FinalizesDestroys && ++finalizing == 2)
                problems.Add(
                    $"{declaration.Name} declares more than one playback point that finalises destroys."
                );
            int? after = null;
            int? before = null;
            foreach (var target in point.After)
            {
                if (Gap(target, true) is { } gap)
                    after = Math.Max(after ?? 0, gap);
            }
            foreach (var target in point.Before)
            {
                if (Gap(target, false) is { } gap)
                    before = Math.Min(before ?? int.MaxValue, gap);
            }
            if (after > before)
                problems.Add(
                    $"Playback point {point.Name} cannot run both after {string.Join(", ", point.After.Select(t => t.Name))} and before {string.Join(", ", point.Before.Select(t => t.Name))} in {declaration.Name}."
                );
            points.Add((after ?? before ?? 0, point));

            int? Gap(Type target, bool following)
            {
                if (setIndex.TryGetValue(target, out var set))
                    return following ? bounds[set + 1] : bounds[set];
                var system = slots.FindIndex(s => s.Type == target);
                if (system >= 0)
                    return position[system] + (following ? 1 : 0);
                problems.Add(
                    $"Playback point {point.Name} runs {(following ? "after" : "before")} {target.Name}, which is neither a set nor a system of {declaration.Name}."
                );
                return null;
            }
        }
        if (problems.Count > 0)
            throw new ScheduleBuildException(declaration.Name, problems);

        for (var i = 0; i < slots.Count; i++)
        {
            slots[i].Index = i;
            slots[i].SetIndex = setOf[i];
        }
        var steps = new List<ScheduleStep>(slots.Count + points.Count);
        var stepOf = new int[slots.Count];
        for (var gap = 0; gap <= slots.Count; gap++)
        {
            foreach (var (at, point) in points)
            {
                if (at == gap)
                    steps.Add(new ScheduleStep(-1, point.FinalizesDestroys, point.Name));
            }
            if (gap == slots.Count)
                break;
            stepOf[gap] = steps.Count;
            steps.Add(ScheduleStep.System(order[gap]));
        }
        var ranges = new (int Start, int End)[sets];
        for (var set = 0; set < sets; set++)
        {
            if (bounds[set + 1] > bounds[set])
                ranges[set] = (stepOf[bounds[set]], stepOf[bounds[set + 1] - 1] + 1);
        }
        return new SchedulePlan([.. steps], ranges);
    }

    static int[] AddOrder(int[] setOf, int[] bounds)
    {
        var order = new int[setOf.Length];
        var next = bounds[..^1];
        for (var i = 0; i < setOf.Length; i++)
            order[next[setOf[i]]++] = i;
        return order;
    }

    static int[] StartsOf(int steps, (int Start, int End)[] ranges)
    {
        var starts = new int[steps];
        Array.Fill(starts, -1);
        for (var set = 0; set < ranges.Length; set++)
        {
            if (ranges[set].End > ranges[set].Start)
                starts[ranges[set].Start] = set;
        }
        return starts;
    }
}

/// <summary>Thrown by <see cref="ScheduleBuilder{TTick}.Build"/> and by schedule changes for an unknown, undescribed, repeated or nested
/// set, a playback point naming something outside the schedule or placed both after and before what runs in the other order, a declared
/// system left out, and a declared edge that names something outside the schedule, runs against the set order or closes a cycle.</summary>
public sealed class ScheduleBuildException(string schedule, IReadOnlyList<string> problems)
    : InvalidOperationException($"{schedule} cannot be built:\n  " + string.Join("\n  ", problems))
{
    /// <summary>One message per problem the build found.</summary>
    public IReadOnlyList<string> Problems { get; } = problems;
}
