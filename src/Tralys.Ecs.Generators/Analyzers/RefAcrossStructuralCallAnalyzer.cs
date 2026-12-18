using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>A borrow points into world storage: a <c>ref</c> to a component or row, a local or parameter of a <c>[Borrow]</c> type, or a
/// ref struct of the program or a ref a helper returns, built from one. A later call that can move that storage may leave it reading
/// another entity or row. The rule is local: a member whose <c>[Effect]</c> declares a move of the borrow's storage, a call into code
/// outside the runtime that can reach a world handle through its receiver, its arguments, its captures or its type's fields, and a
/// delegate all count. Any two world handles may name the same world. Uses are checked along every control-flow path, loop back-edges,
/// exception handlers and finally blocks included. Query and collect bodies, chunk kernels and the body of a hand-written walk over a
/// query are exempt, as is a borrow of a type only a walk hands out: nothing moves while a walk is open.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RefAcrossStructuralCallAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Diagnostics.RefAcrossStructuralCall];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (Symbols.IsRuntime(start.Compilation.Assembly))
                return;
            var reach = new WorldReach(start.Compilation);
            var lending = new Lending(start.Compilation);
            start.RegisterOperationBlockAction(block => Analyze(block, reach, lending));
        });
    }

    readonly record struct Borrow(int MovedBy, string? StaleBy, string? Why);

    readonly record struct Part(object Owner, IFieldSymbol Field);

    readonly record struct Pass(
        Findings? Findings,
        Func<IOperation, Move> Moves,
        Lending Lending,
        Dictionary<object, Borrow>? Seen
    );

    sealed class Holders : IEqualityComparer<object>
    {
        public static readonly Holders Instance = new();

        bool IEqualityComparer<object>.Equals(object? x, object? y) => Same(x, y);

        int IEqualityComparer<object>.GetHashCode(object obj) => Hash(obj);

        public static bool Same(object? x, object? y) =>
            (x, y) switch
            {
                (ISymbol a, ISymbol b) => SymbolEqualityComparer.Default.Equals(a, b),
                (Part a, Part b) => Same(a.Owner, b.Owner)
                    && SymbolEqualityComparer.Default.Equals(a.Field, b.Field),
                _ => object.Equals(x, y),
            };

        static int Hash(object obj) =>
            obj switch
            {
                ISymbol symbol => SymbolEqualityComparer.Default.GetHashCode(symbol),
                Part part => Hash(part.Owner) * 31
                    + SymbolEqualityComparer.Default.GetHashCode(part.Field),
                _ => obj.GetHashCode(),
            };
    }

    sealed class Findings
    {
        public readonly Dictionary<ISymbol, (IOperation Use, string By, string? Why)> First = new(
            SymbolEqualityComparer.Default
        );

        public void Report(ISymbol holder, IOperation use, string by, string? why)
        {
            if (
                !First.TryGetValue(holder, out var known)
                || use.Syntax.SpanStart < known.Use.Syntax.SpanStart
            )
                First[holder] = (use, by, why);
        }
    }

    sealed class Flow
    {
        static readonly Func<IOperation, Move> Still = _ => default;

        readonly Func<IOperation, Move> moves;
        readonly bool[]?[] walking;
        readonly Lending lending;

        public Flow(WorldReach reach, Lending lending, ImmutableArray<BasicBlock> blocks)
        {
            var captures = Captures(blocks);
            moves = operation => reach.Of(operation, captures);
            walking = Walking(blocks);
            this.lending = lending;
        }

        public Pass In(
            BasicBlock block,
            int operation,
            Findings? findings,
            Dictionary<object, Borrow>? seen
        ) =>
            new(
                findings,
                walking[block.Ordinal] is { } open && open[operation] ? Still : moves,
                lending,
                seen
            );

        static Dictionary<CaptureId, IOperation> Captures(ImmutableArray<BasicBlock> blocks)
        {
            var captures = new Dictionary<CaptureId, IOperation>();
            var repeated = new HashSet<CaptureId>();
            foreach (var block in blocks)
            {
                foreach (var capture in block.Operations.OfType<IFlowCaptureOperation>())
                {
                    if (captures.ContainsKey(capture.Id))
                        repeated.Add(capture.Id);
                    else
                        captures[capture.Id] = capture.Value;
                }
            }
            foreach (var id in repeated)
                captures.Remove(id);
            return captures;
        }

        static bool[]?[] Walking(ImmutableArray<BasicBlock> blocks)
        {
            var walking = new bool[]?[blocks.Length];
            foreach (var block in blocks)
            {
                if (
                    !block.Operations.Any(Closes)
                    || Finally(block.EnclosingRegion)
                        ?.EnclosingRegion?.NestedRegions.FirstOrDefault(r =>
                            r.Kind == ControlFlowRegionKind.Try
                        )
                        is not { } guarded
                )
                    continue;
                var opened = After(blocks, guarded, Opens, inclusive: false, whenAbsent: true);
                var closed = After(blocks, guarded, Closes, inclusive: true, whenAbsent: false);
                for (
                    var ordinal = guarded.FirstBlockOrdinal;
                    ordinal <= guarded.LastBlockOrdinal;
                    ordinal++
                )
                {
                    var open = walking[ordinal] ??= new bool[blocks[ordinal].Operations.Length + 1];
                    for (var operation = 0; operation < open.Length; operation++)
                        open[operation] |=
                            opened[ordinal - guarded.FirstBlockOrdinal][operation]
                            && !closed[ordinal - guarded.FirstBlockOrdinal][operation];
                }
            }
            return walking;
        }

        static bool[][] After(
            ImmutableArray<BasicBlock> blocks,
            ControlFlowRegion region,
            Func<IOperation, bool> matches,
            bool inclusive,
            bool whenAbsent
        )
        {
            var first = region.FirstBlockOrdinal;
            var after = new bool[region.LastBlockOrdinal - first + 1][];
            var work = new Queue<int>();
            var any = false;
            for (var ordinal = first; ordinal <= region.LastBlockOrdinal; ordinal++)
            {
                var operations = blocks[ordinal].Operations;
                var marks = after[ordinal - first] = new bool[operations.Length + 1];
                var at = 0;
                while (at < operations.Length && !matches(operations[at]))
                    at++;
                if (at == operations.Length)
                    continue;
                any = true;
                for (var operation = inclusive ? at : at + 1; operation < marks.Length; operation++)
                    marks[operation] = true;
                work.Enqueue(ordinal);
            }
            if (!any)
            {
                foreach (var marks in after)
                    Fill(marks, whenAbsent);
                return after;
            }
            while (work.Count > 0)
            {
                var block = blocks[work.Dequeue()];
                foreach (
                    var next in new[]
                    {
                        block.FallThroughSuccessor?.Destination,
                        block.ConditionalSuccessor?.Destination,
                    }
                )
                {
                    if (
                        next is null
                        || next.Ordinal < first
                        || next.Ordinal > region.LastBlockOrdinal
                        || after[next.Ordinal - first].All(mark => mark)
                    )
                        continue;
                    Fill(after[next.Ordinal - first], true);
                    work.Enqueue(next.Ordinal);
                }
            }
            return after;
        }

        static void Fill(bool[] marks, bool value)
        {
            for (var i = 0; i < marks.Length; i++)
                marks[i] = value;
        }

        static bool Opens(IOperation operation) =>
            operation
                .DescendantsAndSelf()
                .Any(child =>
                    child
                        is IInvocationOperation
                        {
                            TargetMethod.ReturnType: INamedTypeSymbol
                            {
                                Name: Symbols.Member.ChunkEnumerator,
                                ContainingType: var query,
                            }
                        }
                    && Symbols.Is(query, Symbols.CachedQuery)
                );

        static ControlFlowRegion? Finally(ControlFlowRegion? region)
        {
            while (region is not null && region.Kind != ControlFlowRegionKind.Finally)
                region = region.EnclosingRegion;
            return region;
        }

        static bool Closes(IOperation operation) =>
            (operation is IExpressionStatementOperation statement ? statement.Operation : operation)
                is IInvocationOperation
                {
                    TargetMethod:
                    {
                        Name: "Dispose",
                        ContainingType:
                        { Name: Symbols.Member.ChunkEnumerator, ContainingType: var query }
                    }
                }
            && Symbols.Is(query, Symbols.CachedQuery);
    }

    static void Analyze(OperationBlockAnalysisContext context, WorldReach reach, Lending lending)
    {
        if (
            context.OwningSymbol is IMethodSymbol owner
            && (
                Symbols.Has(owner, Symbols.Query)
                || Symbols.Has(owner, Symbols.Collect)
                || Symbols.RunsInWalk(owner)
            )
        )
            return;
        var parameters = context.OwningSymbol is IMethodSymbol method ? method.Parameters : [];
        var roots = new HashSet<IOperation>();
        var blocks = new List<IOperation>();
        foreach (var block in context.OperationBlocks)
        {
            var root = block;
            while (root.Parent is not null)
                root = root.Parent;
            if (
                root.Kind
                    is OperationKind.MethodBody
                        or OperationKind.ConstructorBody
                        or OperationKind.Block
                        or OperationKind.FieldInitializer
                        or OperationKind.PropertyInitializer
                && roots.Add(root)
            )
                blocks.Add(block);
        }
        if (!parameters.Any(Handed) && !roots.Any(MayHold))
            return;
        var findings = new Findings();
        foreach (var block in blocks)
            Walk(context.GetControlFlowGraph(block), parameters, findings, reach, lending);
        foreach (var finding in findings.First)
            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.RefAcrossStructuralCall,
                    finding.Value.Use.Syntax.GetLocation(),
                    finding.Key.Name,
                    finding.Value.By,
                    finding.Value.Why is { } why ? " (" + why + ")" : "",
                    finding.Key is IParameterSymbol
                        ? "it was handed in, so pass the entity instead and take it after that call, or keep that call from reaching a world"
                        : "take it again after that call, or copy the value out with TryGet"
                )
            );
    }

    static void Walk(
        ControlFlowGraph graph,
        ImmutableArray<IParameterSymbol> parameters,
        Findings findings,
        WorldReach reach,
        Lending lending
    )
    {
        var blocks = graph.Blocks;
        var flow = new Flow(reach, lending, blocks);
        var entries = new Dictionary<object, Borrow>?[blocks.Length];
        entries[0] = Passed(parameters);
        var work = new Queue<int>();
        var queued = new bool[blocks.Length];
        work.Enqueue(0);
        queued[0] = true;
        while (work.Count > 0)
        {
            var index = work.Dequeue();
            queued[index] = false;
            if (entries[index] is not { } start)
                continue;
            var state = new Dictionary<object, Borrow>(start, Holders.Instance);
            var successors = Successors(blocks[index]).ToArray();
            var seen = successors.Any(s => s.Handler)
                ? new Dictionary<object, Borrow>(start, Holders.Instance)
                : null;
            Transfer(blocks[index], state, null, flow, seen);
            foreach (var (next, handler, through) in successors)
            {
                var changed = Merge(
                    ref entries[next],
                    through.IsDefaultOrEmpty ? state : AfterFinally(blocks, through, state, flow)
                );
                if (handler && seen is not null)
                    changed |= Merge(ref entries[next], seen);
                if (changed && !queued[next])
                {
                    queued[next] = true;
                    work.Enqueue(next);
                }
            }
        }
        foreach (var block in blocks)
        {
            if (entries[block.Ordinal] is { } start)
                Transfer(
                    block,
                    new Dictionary<object, Borrow>(start, Holders.Instance),
                    findings,
                    flow
                );
        }
        foreach (var function in graph.LocalFunctions)
            Walk(
                graph.GetLocalFunctionControlFlowGraph(function),
                function.Parameters,
                findings,
                reach,
                lending
            );
        foreach (var block in blocks)
        {
            var operations = block.BranchValue is { } value
                ? block.Operations.Add(value)
                : block.Operations;
            foreach (var operation in operations)
            {
                foreach (
                    var lambda in operation
                        .DescendantsAndSelf()
                        .OfType<IFlowAnonymousFunctionOperation>()
                )
                    Walk(
                        graph.GetAnonymousFunctionControlFlowGraph(lambda),
                        lambda.Symbol.Parameters,
                        findings,
                        reach,
                        lending
                    );
            }
        }
    }

    // A borrow handed in points into the caller's world; an 'in' or 'ref' of a component may point at a copy.
    static Dictionary<object, Borrow> Passed(ImmutableArray<IParameterSymbol> parameters)
    {
        var state = new Dictionary<object, Borrow>(Holders.Instance);
        foreach (var parameter in parameters)
        {
            if (parameter.RefKind != RefKind.Out && Borrows(parameter.Type))
                state[parameter] = new Borrow(MovedBy(parameter.Type, RefKind.None), null, null);
        }
        return state;
    }

    // A branch out of a try runs its finally blocks first; the end of a finally names no destination, so the branch carries their effect.
    static IEnumerable<(
        int Ordinal,
        bool Handler,
        ImmutableArray<ControlFlowRegion> Through
    )> Successors(BasicBlock block)
    {
        foreach (var branch in new[] { block.FallThroughSuccessor, block.ConditionalSuccessor })
        {
            if (branch is null)
                continue;
            if (branch.Destination is { } destination)
                yield return (destination.Ordinal, false, branch.FinallyRegions);
            foreach (var region in branch.FinallyRegions)
                yield return (region.FirstBlockOrdinal, false, default);
        }
        // A nested graph's root links to the region of the outer graph it sits in, whose block ordinals are not this graph's.
        for (
            var region = block.EnclosingRegion;
            region is { Kind: not ControlFlowRegionKind.Root };
            region = region.EnclosingRegion
        )
        {
            if (
                region.Kind != ControlFlowRegionKind.Try
                || region.EnclosingRegion is not { } guarded
            )
                continue;
            foreach (var handler in guarded.NestedRegions)
            {
                if (handler != region)
                    yield return (handler.FirstBlockOrdinal, true, default);
            }
        }
    }

    static Dictionary<object, Borrow> AfterFinally(
        ImmutableArray<BasicBlock> blocks,
        ImmutableArray<ControlFlowRegion> regions,
        Dictionary<object, Borrow> state,
        Flow flow
    )
    {
        var after = new Dictionary<object, Borrow>(state, Holders.Instance);
        foreach (var region in regions)
        {
            for (
                var ordinal = region.FirstBlockOrdinal;
                ordinal <= region.LastBlockOrdinal;
                ordinal++
            )
                Transfer(blocks[ordinal], after, null, flow);
        }
        return after;
    }

    static bool Merge(ref Dictionary<object, Borrow>? into, Dictionary<object, Borrow> from)
    {
        if (into is null)
        {
            into = new(from, Holders.Instance);
            return true;
        }
        var changed = false;
        foreach (var pair in from)
        {
            if (!into.TryGetValue(pair.Key, out var known))
            {
                into[pair.Key] = pair.Value;
                changed = true;
                continue;
            }
            var movedBy = known.MovedBy | pair.Value.MovedBy;
            var stale = known.StaleBy is null ? pair.Value : known;
            if (movedBy != known.MovedBy || stale.StaleBy != known.StaleBy)
            {
                into[pair.Key] = new Borrow(movedBy, stale.StaleBy, stale.Why);
                changed = true;
            }
        }
        return changed;
    }

    static void Transfer(
        BasicBlock block,
        Dictionary<object, Borrow> state,
        Findings? findings,
        Flow flow,
        Dictionary<object, Borrow>? seen = null
    )
    {
        var operations = block.Operations;
        for (var at = 0; at < operations.Length; at++)
            Visit(operations[at], state, flow.In(block, at, findings, seen));
        if (block.BranchValue is { } value)
            Visit(value, state, flow.In(block, operations.Length, findings, seen));
    }

    // Children run before their parent, so an argument read before a structural call is not a use after it.
    static void Visit(IOperation operation, Dictionary<object, Borrow> state, Pass pass)
    {
        switch (operation)
        {
            case IFlowAnonymousFunctionOperation:
                return;
            case ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment
                when HoldsBorrow(target.Local)
                    && (assignment.IsRef || target.Local.RefKind == RefKind.None):
                Visit(assignment.Value, state, pass);
                Bind(target.Local, assignment.Value, state, pass);
                return;
            case ISimpleAssignmentOperation
            {
                Target: IParameterReferenceOperation target
            } assignment when Borrows(target.Parameter.Type):
                Visit(assignment.Value, state, pass);
                Bind(target.Parameter, assignment.Value, state, pass);
                return;
            case ISimpleAssignmentOperation { Target: IFieldReferenceOperation target } assignment
                when Rebinds(target, assignment) && Owner(target) is ({ } owner, var part):
                Visit(assignment.Value, state, pass);
                Store(owner, part, target, assignment.Value, state, pass);
                return;
            case IFlowCaptureOperation capture:
                Visit(capture.Value, state, pass);
                Bind(capture.Id, capture.Value, state, pass);
                return;
            case IIsPatternOperation { Pattern: var pattern } match
                when Declared(pattern) is { } local && HoldsBorrow(local):
                Visit(match.Value, state, pass);
                Visit(pattern, state, pass);
                Bind(local, match.Value, state, pass);
                return;
            case ILocalReferenceOperation or IParameterReferenceOperation:
                if (
                    Holder(operation) is { } holder
                    && Held(
                        holder,
                        operation.Parent is IFieldReferenceOperation read
                        && read.Instance == operation
                            ? read.Field
                            : null,
                        state
                    )
                        is { StaleBy: { } by } held
                )
                    pass.Findings?.Report(holder, operation, by, held.Why);
                return;
        }
        foreach (var child in Children(operation))
            Visit(child, state, pass);
        if (state.Count == 0)
            return;
        var move = pass.Moves(operation);
        if (move.Storage != 0)
        {
            Invalidate(state, move);
            Note(state, pass);
        }
    }

    // An assignment stores into its target after its value has run.
    static IEnumerable<IOperation> Children(IOperation operation) =>
        operation is IAssignmentOperation assignment
            ? [assignment.Value, assignment.Target]
            : operation.ChildOperations;

    static ISymbol? Holder(IOperation? operation) =>
        operation switch
        {
            ILocalReferenceOperation reference => reference.Local,
            IParameterReferenceOperation reference => reference.Parameter,
            _ => null,
        };

    static (object Owner, IFieldSymbol Part)? Owner(IFieldReferenceOperation target)
    {
        var part = target;
        var instance = EffectGraph.Unwrap(target.Instance);
        while (
            instance
                is IFieldReferenceOperation
                {
                    Field.RefKind: RefKind.None,
                    Instance: { Type.IsValueType: true } inner
                } outer
        )
        {
            part = outer;
            instance = EffectGraph.Unwrap(inner);
        }
        return Holding(instance) is { } owner ? (owner, part.Field) : null;
    }

    static object? Holding(IOperation? operation) =>
        operation is IFlowCaptureReferenceOperation capture ? capture.Id : Holder(operation);

    static bool Rebinds(IFieldReferenceOperation target, ISimpleAssignmentOperation assignment) =>
        target.Field.RefKind != RefKind.None ? assignment.IsRef : Borrows(target.Field.Type);

    static bool Sole(IFieldReferenceOperation target) =>
        EffectGraph.Unwrap(target.Instance)
            is ILocalReferenceOperation
                or IParameterReferenceOperation
                or IFlowCaptureReferenceOperation
        && target
            .Field.ContainingType.GetMembers()
            .OfType<IFieldSymbol>()
            .Count(field =>
                !field.IsStatic && (field.RefKind != RefKind.None || Borrows(field.Type))
            ) == 1;

    static void Bind(object holder, IOperation value, Dictionary<object, Borrow> state, Pass pass)
    {
        var copied = Holding(EffectGraph.Unwrap(value));
        Borrow? kept = null;
        var parts = new List<(IFieldSymbol, Borrow)>();
        if (copied is null)
            kept = Source(value, state, pass.Lending);
        else
        {
            if (state.TryGetValue(copied, out var whole))
                kept = whole;
            foreach (var pair in state)
            {
                if (pair.Key is Part part && Holders.Same(part.Owner, copied))
                    parts.Add((part.Field, pair.Value));
            }
        }
        Forget(holder, state);
        foreach (var (field, borrow) in parts)
            state[new Part(holder, field)] = borrow;
        Keep(holder, kept, state, pass);
    }

    static void Store(
        object owner,
        IFieldSymbol part,
        IFieldReferenceOperation target,
        IOperation value,
        Dictionary<object, Borrow> state,
        Pass pass
    )
    {
        var stored = Source(value, state, pass.Lending);
        if (Sole(target))
        {
            Forget(owner, state);
            Keep(owner, stored, state, pass);
            return;
        }
        var key = new Part(owner, part);
        if (
            !SymbolEqualityComparer.Default.Equals(part, target.Field)
            && state.TryGetValue(key, out var held)
        )
            stored = Join(held, stored);
        Keep(key, stored, state, pass);
    }

    static void Forget(object owner, Dictionary<object, Borrow> state)
    {
        foreach (var key in state.Keys.ToArray())
        {
            if (key is Part part && Holders.Same(part.Owner, owner))
                state.Remove(key);
        }
    }

    static Borrow? Held(object holder, IFieldSymbol? field, Dictionary<object, Borrow> state)
    {
        Borrow? held = state.TryGetValue(holder, out var whole) ? whole : null;
        if (field is not null)
            return state.TryGetValue(new Part(holder, field), out var stored)
                ? Join(held, stored)
                : held;
        foreach (var pair in state)
        {
            if (pair.Key is Part part && Holders.Same(part.Owner, holder))
                held = Join(held, pair.Value);
        }
        return held;
    }

    static void Keep(object holder, Borrow? borrow, Dictionary<object, Borrow> state, Pass pass)
    {
        if (borrow is { } held)
            state[holder] = held;
        else
            state.Remove(holder);
        Note(state, pass);
    }

    static void Note(Dictionary<object, Borrow> state, Pass pass)
    {
        var seen = pass.Seen;
        if (seen is not null)
            Merge(ref seen, state);
    }

    static Borrow? Join(Borrow? first, Borrow? second) =>
        first is not { } a ? second
        : second is not { } b ? a
        : new Borrow(
            a.MovedBy | b.MovedBy,
            a.StaleBy ?? b.StaleBy,
            a.StaleBy is null ? b.Why : a.Why
        );

    // Only the pattern's own declaration binds the tested value; a nested one binds a member of it.
    static ILocalSymbol? Declared(IPatternOperation pattern) =>
        pattern switch
        {
            IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol local } => local,
            IRecursivePatternOperation { DeclaredSymbol: ILocalSymbol local } => local,
            _ => null,
        };

    static void Invalidate(Dictionary<object, Borrow> state, Move move)
    {
        foreach (var holder in state.Keys.ToArray())
        {
            var borrow = state[holder];
            if (borrow.StaleBy is null && (borrow.MovedBy & move.Storage) != 0)
                state[holder] = borrow with { StaleBy = move.Label, Why = move.Why };
        }
    }

    static Borrow? Source(IOperation operation, Dictionary<object, Borrow> state, Lending lending)
    {
        IFieldSymbol? through = null;
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    continue;
                case IFieldReferenceOperation { Instance: { } instance } field:
                    through = field.Field;
                    operation = instance;
                    continue;
                case ILocalReferenceOperation or IParameterReferenceOperation:
                    return Holder(operation) is { } holder ? Held(holder, through, state) : null;
                case IFlowCaptureReferenceOperation capture:
                    return Held(capture.Id, through, state);
                case IInvocationOperation invocation
                    when !Effects.WalkOnly(invocation.Instance?.Type):
                    return
                        MovedBy(invocation.TargetMethod.ReturnType, invocation.TargetMethod.RefKind)
                            is var kinds
                                and not 0
                        ? new Borrow(kinds, null, null)
                        : Lent(
                            invocation.TargetMethod,
                            invocation.Instance,
                            invocation.Arguments,
                            state,
                            lending
                        );
                case IPropertyReferenceOperation property
                    when !Effects.WalkOnly(property.Instance?.Type):
                    if (
                        MovedBy(property.Property.Type, property.Property.RefKind)
                        is var moved
                            and not 0
                    )
                        return
                            Holder(EffectGraph.Unwrap(property.Instance)) is { } owner
                            && Held(owner, null, state) is { } inner
                            ? inner
                            : new Borrow(moved, null, null);
                    return property.Property.GetMethod is { } get
                        ? Lent(get, property.Instance, property.Arguments, state, lending)
                        : null;
                case IObjectCreationOperation creation when Wraps(creation.Type):
                    Borrow? made = null;
                    foreach (var argument in creation.Arguments)
                    {
                        if (Captured(argument))
                            made = Join(made, Source(argument.Value, state, lending));
                    }
                    return made;
                default:
                    return null;
            }
        }
    }

    static Borrow? Lent(
        IMethodSymbol method,
        IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments,
        Dictionary<object, Borrow> state,
        Lending lending
    )
    {
        if (!Lends(method))
            return null;
        var (kinds, passed) = lending.Of(method);
        var lent = kinds == 0 ? (Borrow?)null : new Borrow(kinds, null, null);
        foreach (var ordinal in passed)
        {
            if (Lending.Argument(ordinal, instance, arguments) is { } from)
                lent = Join(lent, Source(from, state, lending));
        }
        return lent;
    }

    static bool Lends(IMethodSymbol method) =>
        method.RefKind != RefKind.None || Wraps(method.ReturnType);

    static bool Captured(IArgumentOperation argument) =>
        argument.Parameter is { } parameter
        && (parameter.RefKind != RefKind.None || Borrows(parameter.Type));

    sealed class Lending(Compilation compilation)
    {
        readonly ConcurrentDictionary<
            IMethodSymbol,
            (int Kinds, ImmutableArray<int> Passed)
        > known = new(SymbolEqualityComparer.Default);

        public (int Kinds, ImmutableArray<int> Passed) Of(IMethodSymbol method) =>
            Of(
                method.OriginalDefinition,
                new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default)
            );

        public static IOperation? Argument(
            int ordinal,
            IOperation? instance,
            ImmutableArray<IArgumentOperation> arguments
        ) =>
            ordinal < 0
                ? instance
                : arguments.FirstOrDefault(a => a.Parameter?.Ordinal == ordinal)?.Value;

        // A search cut off by recursion may be incomplete, so only an outermost one is cached.
        (int Kinds, ImmutableArray<int> Passed) Of(
            IMethodSymbol method,
            HashSet<IMethodSymbol> active
        )
        {
            if (known.TryGetValue(method, out var found))
                return found;
            if (Symbols.InRuntime(method) || !active.Add(method))
                return (0, []);
            var kinds = 0;
            var passed = new SortedSet<int>();
            var locals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var reference in method.DeclaringSyntaxReferences)
            {
                if (
                    !compilation.ContainsSyntaxTree(reference.SyntaxTree)
                    || compilation
                        .GetSemanticModel(reference.SyntaxTree)
                        .GetOperation(reference.GetSyntax())
                        is not { } body
                )
                    continue;
                foreach (var returned in Returned(body))
                    kinds |= Origin(returned, body, passed, active, locals);
            }
            active.Remove(method);
            (int Kinds, ImmutableArray<int> Passed) result = (kinds, [.. passed]);
            if (active.Count == 0)
                known[method] = result;
            return result;
        }

        int Origin(
            IOperation value,
            IOperation body,
            SortedSet<int> passed,
            HashSet<IMethodSymbol> active,
            HashSet<ISymbol> locals
        )
        {
            switch (value)
            {
                case IConversionOperation conversion:
                    return Origin(conversion.Operand, body, passed, active, locals);
                case IFieldReferenceOperation { Instance: { } instance }:
                    return Origin(instance, body, passed, active, locals);
                case IInstanceReferenceOperation:
                    passed.Add(-1);
                    return 0;
                case IParameterReferenceOperation reference:
                    passed.Add(reference.Parameter.Ordinal);
                    return 0;
                case ILocalReferenceOperation { Local: var local }
                    when HoldsBorrow(local) && locals.Add(local):
                    var bound = 0;
                    foreach (var assigned in Bound(local, body))
                        bound |= Origin(assigned, body, passed, active, locals);
                    return bound;
                case IConditionalOperation { IsRef: true, WhenFalse: { } otherwise } conditional:
                    return Origin(conditional.WhenTrue, body, passed, active, locals)
                        | Origin(otherwise, body, passed, active, locals);
                case IInvocationOperation invocation
                    when !Effects.WalkOnly(invocation.Instance?.Type):
                    return Called(
                        invocation.TargetMethod,
                        invocation.Instance,
                        invocation.Arguments,
                        body,
                        passed,
                        active,
                        locals
                    );
                case IPropertyReferenceOperation { Property.GetMethod: { } get } property
                    when !Effects.WalkOnly(property.Instance?.Type):
                    return Called(
                        get,
                        property.Instance,
                        property.Arguments,
                        body,
                        passed,
                        active,
                        locals
                    );
                case IObjectCreationOperation creation when Wraps(creation.Type):
                    var made = 0;
                    foreach (var argument in creation.Arguments)
                    {
                        if (Captured(argument))
                            made |= Origin(argument.Value, body, passed, active, locals);
                    }
                    foreach (var member in creation.Initializer?.Initializers ?? [])
                    {
                        if (
                            member
                                is ISimpleAssignmentOperation
                                {
                                    Target: IFieldReferenceOperation target
                                } assignment
                            && Rebinds(target, assignment)
                        )
                            made |= Origin(assignment.Value, body, passed, active, locals);
                    }
                    return made;
                default:
                    return 0;
            }
        }

        int Called(
            IMethodSymbol method,
            IOperation? instance,
            ImmutableArray<IArgumentOperation> arguments,
            IOperation body,
            SortedSet<int> passed,
            HashSet<IMethodSymbol> active,
            HashSet<ISymbol> locals
        )
        {
            if (MovedBy(method.ReturnType, method.RefKind) is var kinds and not 0)
                return kinds;
            if (!Lends(method))
                return 0;
            var (lent, through) = Of(method.OriginalDefinition, active);
            foreach (var ordinal in through)
            {
                if (Argument(ordinal, instance, arguments) is { } from)
                    lent |= Origin(from, body, passed, active, locals);
            }
            return lent;
        }

        static IEnumerable<IOperation> Returned(IOperation body)
        {
            var pending = new Stack<IOperation>();
            pending.Push(body);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (
                    current is IReturnOperation
                    {
                        Kind: OperationKind.Return,
                        ReturnedValue: { } value
                    }
                )
                    yield return value;
                foreach (var child in current.ChildOperations)
                {
                    if (child is not (IAnonymousFunctionOperation or ILocalFunctionOperation))
                        pending.Push(child);
                }
            }
        }

        static IEnumerable<IOperation> Bound(ILocalSymbol local, IOperation body)
        {
            foreach (var operation in body.Descendants())
            {
                switch (operation)
                {
                    case IVariableDeclaratorOperation { Initializer.Value: var value } declarator
                        when SymbolEqualityComparer.Default.Equals(declarator.Symbol, local):
                        yield return value;
                        break;
                    case ISimpleAssignmentOperation
                    {
                        Target: ILocalReferenceOperation target
                    } assignment
                        when (assignment.IsRef || local.RefKind == RefKind.None)
                            && SymbolEqualityComparer.Default.Equals(target.Local, local):
                        yield return assignment.Value;
                        break;
                }
            }
        }
    }

    static int MovedBy(ITypeSymbol type, RefKind byRef)
    {
        if (byRef != RefKind.None)
            return Stored(type);
        if (Wrapped(type) is { } wrapped)
            return wrapped;
        if (!Effects.IsBorrow(type) || Effects.WalkOnly(type))
            return 0;
        var kinds = 0;
        foreach (var argument in ((INamedTypeSymbol)type).TypeArguments)
            kinds |= Stored(argument);
        return kinds == 0 ? Effects.Moves : kinds;
    }

    static int Stored(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol parameter)
        {
            var kinds = 0;
            foreach (var constraint in parameter.ConstraintTypes)
                kinds |= Stored(constraint);
            return kinds;
        }
        if (Symbols.Is(type, Symbols.IRow) || Symbols.Implements(type, Symbols.IRow))
            return Effects.MovesRowBlocks;
        if (Symbols.Is(type, Symbols.IDeclared) || Symbols.Implements(type, Symbols.IDeclared))
            return Effects.MovesEntities;
        return 0;
    }

    static bool Borrows(ITypeSymbol type) => Effects.IsBorrow(type) || Wraps(type);

    static bool Wraps(ITypeSymbol? type) => Wrapped(type) is not null;

    static int? Wrapped(ITypeSymbol? type) =>
        Wrapped(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    static int? Wrapped(ITypeSymbol? type, HashSet<ITypeSymbol> seen)
    {
        if (
            type is not INamedTypeSymbol { IsRefLikeType: true } named
            || Symbols.InRuntime(named)
            || !seen.Add(named)
        )
            return null;
        int? kinds = null;
        foreach (var field in named.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsStatic)
                continue;
            // A ref field may point at a copy, so it lends only what the value was built from.
            if (field.RefKind != RefKind.None)
                kinds ??= 0;
            else if (Effects.IsBorrow(field.Type))
                kinds = (kinds ?? 0) | MovedBy(field.Type, RefKind.None);
            else if (Wrapped(field.Type, seen) is { } inner)
                kinds = (kinds ?? 0) | inner;
        }
        return kinds is null || !Program(named.ContainingAssembly) ? null : kinds;
    }

    static bool Program(IAssemblySymbol? assembly) =>
        assembly is not null
        && assembly.Modules.Any(m => m.ReferencedAssemblySymbols.Any(Symbols.IsRuntime));

    static bool HoldsBorrow(ILocalSymbol local) =>
        local.RefKind != RefKind.None || Borrows(local.Type);

    // Only a local or parameter that can hold a borrow is ever reported, so a body declaring or naming none needs no graph.
    static bool MayHold(IOperation root) =>
        root.DescendantsAndSelf()
            .Any(operation =>
                operation switch
                {
                    ILocalReferenceOperation reference => HoldsBorrow(reference.Local),
                    IVariableDeclaratorOperation declarator => HoldsBorrow(declarator.Symbol),
                    IDeclarationPatternOperation pattern => Holds(pattern.DeclaredSymbol),
                    IRecursivePatternOperation pattern => Holds(pattern.DeclaredSymbol),
                    IListPatternOperation pattern => Holds(pattern.DeclaredSymbol),
                    IParameterReferenceOperation reference => Handed(reference.Parameter),
                    IAnonymousFunctionOperation lambda => lambda.Symbol.Parameters.Any(Handed),
                    ILocalFunctionOperation local => local.Symbol.Parameters.Any(Handed),
                    _ => false,
                }
            );

    static bool Holds(ISymbol? declared) => declared is ILocalSymbol local && HoldsBorrow(local);

    static bool Handed(IParameterSymbol parameter) => Borrows(parameter.Type);
}
