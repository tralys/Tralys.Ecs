namespace Tralys.Ecs;

/// <summary>Orders a schedule's systems by their declared edges and their sets' edges. Each declared set, then the systems in no set, keeps
/// its place; within one, a stable topological sort runs each system as early as its edges allow, a tie going to the system added first,
/// or last when ties reverse, so systems no edge orders keep their add order. A set the schedule does not list is a label: its members need
/// not run together. An edge relates the members of what declares it to the members of its target that are not also its own, and an edge
/// across declared sets must agree with their order and orders nothing.</summary>
internal static class SystemSort
{
    readonly record struct Link(int System, int Edge);

    readonly record struct Edge(int System, Type? Set, Type Target, bool After);

    /// <summary>The slots in run order, grouped by <paramref name="setOf"/>; each problem found is added to <paramref name="problems"/>, and
    /// a group caught in a cycle keeps its add order.</summary>
    public static int[] Order(
        ScheduleDeclaration declaration,
        List<SystemSlot> slots,
        int[] setOf,
        Dictionary<Type, int> setIndex,
        OrderPolicy policy,
        List<string> problems
    )
    {
        var count = slots.Count;
        var sets = declaration.Sets.Count;
        var slotOf = new Dictionary<Type, int>(count);
        var groups = new List<int>[sets + 1];
        for (var group = 0; group <= sets; group++)
            groups[group] = [];
        var memberOf = new HashSet<Type>[count];
        var members = new Dictionary<Type, List<int>>();
        var setEdges = new Dictionary<Type, List<(Type Target, bool After)>>();
        var setsSeen = new List<Type>();
        for (var i = 0; i < count; i++)
        {
            slotOf[slots[i].Type] = i;
            groups[setOf[i]].Add(i);
            memberOf[i] = [];
            if (setOf[i] < sets)
                Join(i, declaration.Sets[setOf[i]]);
            foreach (var set in slots[i].Descriptor.Order.Sets)
            {
                Join(i, set.Set);
                if (!setEdges.TryGetValue(set.Set, out var declared))
                {
                    setEdges[set.Set] = declared = [];
                    setsSeen.Add(set.Set);
                }
                foreach (var target in set.After)
                {
                    if (!declared.Contains((target, true)))
                        declared.Add((target, true));
                }
                foreach (var target in set.Before)
                {
                    if (!declared.Contains((target, false)))
                        declared.Add((target, false));
                }
            }
        }

        var edges = new List<Edge>();
        var successors = new List<Link>?[count];
        var predecessors = new List<Link>?[count];
        var waiting = new int[count];
        for (var i = 0; i < count; i++)
        {
            var declared = slots[i].Descriptor.Order;
            foreach (var target in declared.After)
                Declare(new Edge(i, null, target, true));
            foreach (var target in declared.Before)
                Declare(new Edge(i, null, target, false));
        }
        foreach (var set in setsSeen)
        {
            foreach (var (target, after) in setEdges[set])
                Declare(new Edge(-1, set, target, after));
        }

        var order = new int[count];
        var at = 0;
        var ready = new PriorityQueue<int, int>();
        for (var group = 0; group <= sets; group++)
        {
            var start = at;
            foreach (var member in groups[group])
            {
                if (waiting[member] == 0)
                    ready.Enqueue(member, Tie(member));
            }
            while (ready.TryDequeue(out var system, out _))
            {
                order[at++] = system;
                foreach (var next in successors[system] ?? [])
                {
                    if (--waiting[next.System] == 0)
                        ready.Enqueue(next.System, Tie(next.System));
                }
            }
            if (at - start == groups[group].Count)
                continue;
            problems.Add(Cycle(groups[group]));
            foreach (var member in groups[group])
            {
                if (waiting[member] > 0)
                    order[at++] = member;
            }
        }
        return order;

        int Tie(int system) => policy.ReverseTies ? -system : system;

        void Join(int system, Type set)
        {
            if (!memberOf[system].Add(set))
                return;
            if (!members.TryGetValue(set, out var list))
                members[set] = list = [];
            list.Add(system);
        }

        void Declare(Edge edge)
        {
            var index = edges.Count;
            edges.Add(edge);
            var listed = setIndex.TryGetValue(edge.Target, out var listedGroup);
            List<int> targets;
            if (slotOf.TryGetValue(edge.Target, out var other))
                targets = [other];
            else if (members.TryGetValue(edge.Target, out var held))
                targets = held;
            else if (listed)
                targets = [];
            else
            {
                if (!policy.AllowAbsentTargets)
                    problems.Add(
                        $"{Who(edge)} runs {(edge.After ? "after" : "before")} {edge.Target.Name}, which is neither a system nor a set of {declaration.Name}; add it, or allow absent targets if the schedule runs a subset on purpose."
                    );
                return;
            }
            var against = false;
            foreach (var system in edge.Set is { } set ? members[set] : [edge.System])
            {
                if (listed && setOf[system] != listedGroup)
                {
                    Against(system, listedGroup, edge.Target.Name);
                    continue;
                }
                foreach (var target in targets)
                {
                    if (target == system || edge.Set is { } own && memberOf[target].Contains(own))
                        continue;
                    if (setOf[target] == setOf[system])
                        Link(edge.After ? target : system, edge.After ? system : target, index);
                    else
                        Against(system, setOf[target], Name(target));
                }
            }

            void Against(int system, int group, string target)
            {
                if (against || (edge.After ? group < setOf[system] : group > setOf[system]))
                    return;
                against = true;
                problems.Add(
                    $"{Name(system)} runs {(edge.After ? "after" : "before")} {target} ({Describe(edge)}), but {declaration.Name} runs {Place(setOf[system])} {(edge.After ? "before" : "after")} {Place(group)}."
                );
            }
        }

        void Link(int first, int then, int edge)
        {
            (successors[first] ??= []).Add(new Link(then, edge));
            (predecessors[then] ??= []).Add(new Link(first, edge));
            waiting[then]++;
        }

        // Every system left over waits on another left over, so walking back always closes a cycle.
        string Cycle(List<int> group)
        {
            var path = new List<int>();
            var via = new List<int>();
            var seen = new Dictionary<int, int>();
            var system = group.Find(member => waiting[member] > 0);
            while (seen.TryAdd(system, path.Count))
            {
                path.Add(system);
                var back = new Link(int.MaxValue, -1);
                foreach (var link in predecessors[system] ?? [])
                {
                    if (waiting[link.System] > 0 && link.System < back.System)
                        back = link;
                }
                via.Add(back.Edge);
                system = back.System;
            }
            var from = seen[system];
            var cycle = new List<(int System, int Edge)>();
            for (var step = path.Count - 1; step >= from; step--)
                cycle.Add((path[step], via[step == from ? path.Count - 1 : step - 1]));
            var earliest = cycle.Min(c => c.System);
            var first = cycle.FindIndex(c => c.System == earliest);
            var links = new List<string>();
            for (var step = 0; step < cycle.Count; step++)
            {
                var (runs, edge) = cycle[(first + step) % cycle.Count];
                var then = cycle[(first + step + 1) % cycle.Count].System;
                links.Add($"{Name(runs)} runs before {Name(then)} ({Describe(edges[edge])})");
            }
            return $"The declared edges of {Place(setOf[path[from]])} in {declaration.Name} form a cycle: {string.Join(", ", links)}; drop or reverse one of them.";
        }

        string Name(int system) => slots[system].Type.Name;

        string Who(Edge edge) => edge.Set is { } set ? $"Set {set.Name}" : Name(edge.System);

        string Describe(Edge edge) =>
            $"{(edge.Set is { } set ? $"set {set.Name}" : Name(edge.System))} declares {(edge.After ? "After" : "Before")}<{edge.Target.Name}>";

        string Place(int group) =>
            group < sets ? $"set {declaration.Sets[group].Name}" : "the systems in no set";
    }
}
