using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>A borrow points into world storage: a <c>ref</c> to a component or row, or a local or parameter of a <c>[Borrow]</c> type. A
/// later call that can move that storage may leave it reading another entity or row. The rule is local: a member whose <c>[Effect]</c>
/// declares a move of the borrow's storage, a call into code outside the runtime that can reach a world handle through its receiver, its
/// arguments, its captures or its type's fields, and a delegate all count. Any two world handles may name the same world. Uses are
/// checked along every control-flow path, loop back-edges, exception handlers and finally blocks included. Query and collect bodies,
/// chunk kernels and the body of a hand-written walk over a query are exempt, as is a borrow of a type only a walk hands out: nothing
/// moves while a walk is open.</summary>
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
            start.RegisterOperationBlockAction(block => Analyze(block, reach));
        });
    }

    readonly record struct Borrow(int MovedBy, string? StaleBy, string? Why);

    // A borrow is held by a local, a parameter, or a flow capture the graph makes for a conditional ref.
    sealed class Holders : IEqualityComparer<object>
    {
        public static readonly Holders Instance = new();

        bool IEqualityComparer<object>.Equals(object? x, object? y) =>
            x is ISymbol a && y is ISymbol b
                ? SymbolEqualityComparer.Default.Equals(a, b)
                : object.Equals(x, y);

        int IEqualityComparer<object>.GetHashCode(object obj) =>
            obj is ISymbol symbol
                ? SymbolEqualityComparer.Default.GetHashCode(symbol)
                : obj.GetHashCode();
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

        public Flow(WorldReach reach, ImmutableArray<BasicBlock> blocks)
        {
            var captures = Captures(blocks);
            moves = operation => reach.Of(operation, captures);
            walking = Walking(blocks);
        }

        public Func<IOperation, Move> In(BasicBlock block, int operation) =>
            walking[block.Ordinal] is { } open && open[operation] ? Still : moves;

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

    static void Analyze(OperationBlockAnalysisContext context, WorldReach reach)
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
            Walk(context.GetControlFlowGraph(block), parameters, findings, reach);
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
        WorldReach reach
    )
    {
        var blocks = graph.Blocks;
        var flow = new Flow(reach, blocks);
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
            Transfer(blocks[index], state, null, flow);
            foreach (var (next, handler, through) in Successors(blocks[index]))
            {
                var changed = Merge(
                    ref entries[next],
                    through.IsDefaultOrEmpty ? state : AfterFinally(blocks, through, state, flow)
                );
                if (handler)
                    changed |= Merge(ref entries[next], start);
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
                reach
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
                        reach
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
            if (parameter.RefKind != RefKind.Out && Effects.IsBorrow(parameter.Type))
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
        Flow flow
    )
    {
        var operations = block.Operations;
        for (var at = 0; at < operations.Length; at++)
            Visit(operations[at], state, findings, flow.In(block, at));
        if (block.BranchValue is { } value)
            Visit(value, state, findings, flow.In(block, operations.Length));
    }

    // Children run before their parent, so an argument read before a structural call is not a use after it.
    static void Visit(
        IOperation operation,
        Dictionary<object, Borrow> state,
        Findings? findings,
        Func<IOperation, Move> moves
    )
    {
        switch (operation)
        {
            case IFlowAnonymousFunctionOperation:
                return;
            case ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment
                when HoldsBorrow(target.Local)
                    && (assignment.IsRef || target.Local.RefKind == RefKind.None):
                Visit(assignment.Value, state, findings, moves);
                Bind(target.Local, assignment.Value, state);
                return;
            case ISimpleAssignmentOperation
            {
                Target: IParameterReferenceOperation target
            } assignment when Effects.IsBorrow(target.Parameter.Type):
                Visit(assignment.Value, state, findings, moves);
                Bind(target.Parameter, assignment.Value, state);
                return;
            case IFlowCaptureOperation capture:
                Visit(capture.Value, state, findings, moves);
                Bind(capture.Id, capture.Value, state);
                return;
            case IIsPatternOperation { Pattern: var pattern } match
                when Declared(pattern) is { } local && HoldsBorrow(local):
                Visit(match.Value, state, findings, moves);
                Visit(pattern, state, findings, moves);
                Bind(local, match.Value, state);
                return;
            case ILocalReferenceOperation or IParameterReferenceOperation:
                if (
                    Holder(operation) is { } holder
                    && state.TryGetValue(holder, out var held)
                    && held.StaleBy is { } by
                )
                    findings?.Report(holder, operation, by, held.Why);
                return;
        }
        foreach (var child in Children(operation))
            Visit(child, state, findings, moves);
        if (state.Count == 0)
            return;
        var move = moves(operation);
        if (move.Storage != 0)
            Invalidate(state, move);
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

    static void Bind(object holder, IOperation value, Dictionary<object, Borrow> state)
    {
        if (Source(value, state) is { } borrow)
            state[holder] = borrow;
        else
            state.Remove(holder);
    }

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

    static Borrow? Source(IOperation operation, Dictionary<object, Borrow> state)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    continue;
                case IFieldReferenceOperation { Instance: { } instance }:
                    operation = instance;
                    continue;
                case ILocalReferenceOperation or IParameterReferenceOperation:
                    return
                        Holder(operation) is { } holder && state.TryGetValue(holder, out var held)
                        ? held
                        : null;
                case IFlowCaptureReferenceOperation capture:
                    return state.TryGetValue(capture.Id, out var captured) ? captured : null;
                case IInvocationOperation invocation
                    when !Effects.WalkOnly(invocation.Instance?.Type)
                        && MovedBy(
                            invocation.TargetMethod.ReturnType,
                            invocation.TargetMethod.RefKind
                        )
                            is var kinds
                                and not 0:
                    return new Borrow(kinds, null, null);
                case IPropertyReferenceOperation property
                    when !Effects.WalkOnly(property.Instance?.Type)
                        && MovedBy(property.Property.Type, property.Property.RefKind)
                            is var kinds
                                and not 0:
                    if (
                        Holder(EffectGraph.Unwrap(property.Instance)) is { } owner
                        && state.TryGetValue(owner, out var inner)
                    )
                        return inner;
                    return new Borrow(kinds, null, null);
                default:
                    return null;
            }
        }
    }

    static int MovedBy(ITypeSymbol type, RefKind byRef)
    {
        if (byRef != RefKind.None)
            return Stored(type);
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

    static bool HoldsBorrow(ILocalSymbol local) =>
        local.RefKind != RefKind.None || Effects.IsBorrow(local.Type);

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

    static bool Handed(IParameterSymbol parameter) => Effects.IsBorrow(parameter.Type);
}
