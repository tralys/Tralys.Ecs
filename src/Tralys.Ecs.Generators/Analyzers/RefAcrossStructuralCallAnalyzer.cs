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
            var lending = new Lending(start.Compilation, reach);
            start.RegisterOperationBlockAction(block => Analyze(block, reach, lending));
        });
    }

    readonly record struct Borrow(int MovedBy, string? StaleBy, string? Why);

    readonly record struct Part(object Owner, ISymbol Member);

    readonly record struct Made(
        int Kinds,
        ImmutableArray<(IOperation Value, ISymbol? Through)> From,
        bool OwnOnlyIfUnheld = false
    )
    {
        public static readonly Made Nothing = new(0, []);
    }

    readonly record struct Pass(
        Findings? Findings,
        Func<IOperation, Move> Moves,
        Lending Lending,
        Dictionary<object, Borrow>? Seen,
        Flow Flow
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
                    && SymbolEqualityComparer.Default.Equals(a.Member, b.Member),
                _ => object.Equals(x, y),
            };

        static int Hash(object obj) =>
            obj switch
            {
                ISymbol symbol => SymbolEqualityComparer.Default.GetHashCode(symbol),
                Part part => Hash(part.Owner) * 31
                    + SymbolEqualityComparer.Default.GetHashCode(part.Member),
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
        readonly Dictionary<CaptureId, IOperation> captures;

        public Flow(WorldReach reach, Lending lending, ImmutableArray<BasicBlock> blocks)
        {
            captures = Captures(blocks);
            moves = operation => reach.Of(operation, captures);
            walking = Walking(blocks);
            this.lending = lending;
        }

        public ISymbol? Named(IOperation value)
        {
            while (
                value is IFlowCaptureReferenceOperation reference
                && captures.TryGetValue(reference.Id, out var captured)
            )
                value = captured;
            return Rooted(value);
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
                seen,
                this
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
                foreach (var branch in ValueFlow.Taken(blocks[work.Dequeue()]))
                {
                    var next = branch.Destination;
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
        var entries = Settle(blocks, null, Passed(parameters), flow, out _);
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

    static Dictionary<object, Borrow>?[] Settle(
        ImmutableArray<BasicBlock> blocks,
        ControlFlowRegion? within,
        Dictionary<object, Borrow> start,
        Flow flow,
        out Dictionary<object, Borrow>? left
    )
    {
        left = null;
        var first = within?.FirstBlockOrdinal ?? 0;
        var last = within?.LastBlockOrdinal ?? blocks.Length - 1;
        var entries = new Dictionary<object, Borrow>?[blocks.Length];
        entries[first] = start;
        var work = new Queue<int>();
        var queued = new bool[blocks.Length];
        work.Enqueue(first);
        queued[first] = true;
        while (work.Count > 0)
        {
            var index = work.Dequeue();
            queued[index] = false;
            if (entries[index] is not { } entry)
                continue;
            var state = new Dictionary<object, Borrow>(entry, Holders.Instance);
            var successors = Successors(blocks[index]).ToArray();
            var seen = successors.Any(s => s.Handler)
                ? new Dictionary<object, Borrow>(entry, Holders.Instance)
                : null;
            Transfer(blocks[index], state, null, flow, seen);
            if (Ends(blocks[index], within))
                Merge(ref left, state);
            foreach (var (next, handler, through) in successors)
            {
                if (next < first || next > last)
                    continue;
                var changed =
                    (through.IsDefaultOrEmpty ? state : AfterFinally(blocks, through, state, flow))
                        is { } arriving
                    && Merge(ref entries[next], arriving);
                if (handler && seen is not null)
                    changed |= Merge(ref entries[next], seen);
                if (changed && !queued[next])
                {
                    queued[next] = true;
                    work.Enqueue(next);
                }
            }
        }
        return entries;
    }

    static bool Ends(BasicBlock block, ControlFlowRegion? within)
    {
        if (
            within is null
            || !ValueFlow
                .Taken(block)
                .Any(b =>
                    b.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling
                    && b.Destination is null
                )
        )
            return false;
        var region = block.EnclosingRegion;
        while (region is not null && region.Kind != ControlFlowRegionKind.Finally)
            region = region.EnclosingRegion;
        return region == within;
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
        foreach (var branch in ValueFlow.Taken(block))
        {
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

    static Dictionary<object, Borrow>? AfterFinally(
        ImmutableArray<BasicBlock> blocks,
        ImmutableArray<ControlFlowRegion> regions,
        Dictionary<object, Borrow> state,
        Flow flow
    )
    {
        var after = state;
        foreach (var region in regions)
        {
            Settle(blocks, region, new(after, Holders.Instance), flow, out var left);
            if (left is null)
                return null;
            after = left;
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

    // Children run before their parent, so a value read before a move is no use after it; what is handed by reference is read by the callee.
    static void Visit(IOperation operation, Dictionary<object, Borrow> state, Pass pass)
    {
        switch (operation)
        {
            case IFlowAnonymousFunctionOperation:
                return;
            case ISimpleAssignmentOperation assignment
                when Rebinds(assignment.Target, assignment.IsRef):
                Visit(assignment.Value, state, pass);
                if (Member(assignment.Target) is null)
                    Bind(Holder(assignment.Target), assignment.Value, state, pass);
                else
                    Store(assignment.Target, Source(assignment.Value, state, pass), state, pass);
                return;
            case IFlowCaptureOperation capture:
                Visit(capture.Value, state, pass);
                Bind(capture.Id, capture.Value, state, pass);
                return;
            case ILocalReferenceOperation or IParameterReferenceOperation:
                if (
                    Holder(operation) is { } holder
                    && Held(holder, Through(operation), state) is { StaleBy: { } by } held
                )
                    pass.Findings?.Report(holder, operation, by, held.Why);
                return;
        }
        List<IOperation>? lent = null;
        foreach (var child in Children(operation))
        {
            if (
                child is IArgumentOperation { Parameter.RefKind: RefKind.Out } output
                && Rebinds(Declared(output.Value), false)
            )
                continue;
            Visit(child, state, pass);
            if (
                Lent(operation, child) is { } operand
                && pass.Flow.Named(operand) is not null
                && Source(operand, state, pass) is { } borrow
            )
            {
                state[operand] = borrow;
                (lent ??= []).Add(operand);
            }
        }
        foreach (var operand in lent ?? [])
        {
            if (
                state[operand] is { StaleBy: { } by } stale
                && pass.Flow.Named(operand) is { } named
            )
                pass.Findings?.Report(named, operand, by, stale.Why);
            state.Remove(operand);
        }
        // Dropped before the move its own dispose may make, which would leave it stale in a handler.
        if (
            operation
                is IInvocationOperation { TargetMethod.Name: "Dispose", Instance: { } disposed }
            && Effects.IsBorrow(disposed.Type)
        )
            Store(disposed, null, state, pass);
        if (state.Count > 0 && pass.Moves(operation) is { Storage: not 0 } move)
        {
            Invalidate(state, move);
            Note(state, pass);
        }
        Take(operation, state, pass);
    }

    static void Take(IOperation operation, Dictionary<object, Borrow> state, Pass pass)
    {
        switch (operation)
        {
            case IIsPatternOperation match:
                foreach (var (local, members) in ValueFlow.Declared(match.Pattern))
                {
                    if (!HoldsBorrow(local))
                        continue;
                    if (members.IsEmpty)
                        Bind(local, match.Value, state, pass);
                    else
                        Keep(
                            local,
                            Source(EffectGraph.Unwrap(match.Value), members[0], state, pass)
                                ?? Fresh(local.Type),
                            state,
                            pass
                        );
                }
                break;
            default:
                foreach (var argument in Arguments(operation))
                {
                    if (
                        argument.Parameter is { } parameter
                        && Declared(argument.Value) is var target
                        && Rebinds(target, false)
                        && (
                            parameter.RefKind == RefKind.Out
                            || parameter.RefKind == RefKind.Ref && pass.Lending.Rebinds(parameter)
                        )
                    )
                        Store(target, Fresh(parameter.Type), state, pass);
                }
                break;
        }
    }

    static Borrow? Fresh(ITypeSymbol type) =>
        MovedBy(type, RefKind.None) is var kinds and not 0 ? new Borrow(kinds, null, null) : null;

    // An assignment stores into its target after its value has run.
    static IEnumerable<IOperation> Children(IOperation operation) =>
        operation is IAssignmentOperation assignment
            ? [assignment.Value, assignment.Target]
            : operation.ChildOperations;

    static ImmutableArray<IArgumentOperation> Arguments(IOperation operation) =>
        operation switch
        {
            IInvocationOperation invocation => invocation.Arguments,
            IObjectCreationOperation creation => creation.Arguments,
            IPropertyReferenceOperation property => property.Arguments,
            _ => [],
        };

    static IOperation Declared(IOperation target) =>
        target is IDeclarationExpressionOperation declaration ? declaration.Expression : target;

    static IOperation? Lent(IOperation call, IOperation operand) =>
        operand switch
        {
            IArgumentOperation { Parameter: { } parameter, Value: var value } => parameter.RefKind
                is RefKind.In
                    or RefKind.Ref
                    or RefKind.RefReadOnlyParameter
            || Borrows(value.Type)
                ? value
                : null,
            { Type: { IsValueType: true } type } => call switch
            {
                IInvocationOperation { Instance: var instance, TargetMethod: var method } =>
                    instance == operand && ByReference(method, type) ? operand : null,
                IPropertyReferenceOperation { Instance: var instance, Property: var property } =>
                    instance == operand && Member(call) is null && ByReference(property, type)
                        ? operand
                        : null,
                _ => null,
            },
            _ => null,
        };

    static bool ByReference(ISymbol member, ITypeSymbol receiver) =>
        member.ContainingType is not { ExtensionParameter.RefKind: RefKind.None }
        || Borrows(receiver);

    static ISymbol? Holder(IOperation? operation) =>
        operation switch
        {
            ILocalReferenceOperation reference => reference.Local,
            IParameterReferenceOperation reference => reference.Parameter,
            _ => null,
        };

    static object? Holding(IOperation? operation) =>
        operation is IFlowCaptureReferenceOperation capture ? capture.Id : Holder(operation);

    static (IOperation Instance, ISymbol Member)? Member(IOperation? operation) =>
        operation switch
        {
            IFieldReferenceOperation { Instance: { } instance, Field: var field } => (
                instance,
                field
            ),
            IPropertyReferenceOperation { Instance: { } instance, Property: var property }
                when Borrows(property.Type) && Stores(property) => (instance, property),
            _ => null,
        };

    static bool Stores(IPropertySymbol property) =>
        (property.GetMethod ?? property.SetMethod) is { } accessor && ValueFlow.IsAuto(accessor);

    static ISymbol? Through(IOperation operation) =>
        Member(operation.Parent) is ({ } instance, var member) && instance == operation
            ? member
            : null;

    static ISymbol? Rooted(IOperation? value)
    {
        while (value is not null && Holder(value) is null)
            value = value switch
            {
                IConversionOperation conversion => conversion.Operand,
                IInlineArrayAccessOperation element => element.Instance,
                IMemberReferenceOperation member => member.Instance,
                _ => null,
            };
        return value switch
        {
            ILocalReferenceOperation { Local: var local } when HoldsBorrow(local) => local,
            IParameterReferenceOperation { Parameter: var parameter } when Handed(parameter) =>
                parameter,
            _ => null,
        };
    }

    static (object Owner, ISymbol Part)? Owner(IOperation target)
    {
        if (Member(target) is not var (instance, part))
            return null;
        instance = EffectGraph.Unwrap(instance);
        while (
            instance.Type is { IsValueType: true }
            && Member(instance) is var (inner, outer)
            && outer is not IFieldSymbol { RefKind: not RefKind.None }
        )
        {
            part = outer;
            instance = EffectGraph.Unwrap(inner);
        }
        return Holding(instance) is { } owner ? (owner, part) : null;
    }

    static bool Rebinds(IOperation target, bool byRef) =>
        target switch
        {
            ILocalReferenceOperation { Local: var local } => HoldsBorrow(local)
                && (byRef || local.RefKind == RefKind.None),
            IParameterReferenceOperation { Parameter.Type: var type } => Borrows(type),
            _ => Member(target) is (_, var member)
                && (
                    member is IFieldSymbol { RefKind: not RefKind.None }
                        ? byRef
                        : Borrows(target.Type)
                )
                && Owner(target) is not null,
        };

    static bool Sole(IOperation target) =>
        Member(target) is var (instance, member)
        && Holding(EffectGraph.Unwrap(instance)) is not null
        && member
            .ContainingType.GetMembers()
            .OfType<IFieldSymbol>()
            .Count(field =>
                !field.IsStatic && (field.RefKind != RefKind.None || Borrows(field.Type))
            ) == 1;

    static void Bind(object? holder, IOperation value, Dictionary<object, Borrow> state, Pass pass)
    {
        if (holder is null)
            return;
        var copied = Holding(EffectGraph.Unwrap(value));
        Borrow? kept = null;
        var parts = new List<(ISymbol, Borrow)>();
        if (copied is null)
            kept = Source(value, state, pass);
        else
        {
            if (state.TryGetValue(copied, out var whole))
                kept = whole;
            foreach (var pair in state)
            {
                if (pair.Key is Part part && Holders.Same(part.Owner, copied))
                    parts.Add((part.Member, pair.Value));
            }
        }
        Forget(holder, state);
        foreach (var (member, borrow) in parts)
            state[new Part(holder, member)] = borrow;
        Keep(holder, kept, state, pass);
    }

    static void Store(
        IOperation target,
        Borrow? stored,
        Dictionary<object, Borrow> state,
        Pass pass
    )
    {
        if (Owner(target) is not var (owner, part))
        {
            if (Holding(EffectGraph.Unwrap(target)) is not { } holder)
                return;
            Forget(holder, state);
            Keep(holder, stored, state, pass);
            return;
        }
        if (Sole(target))
        {
            Forget(owner, state);
            Keep(owner, stored, state, pass);
            return;
        }
        var key = new Part(owner, part);
        if (
            Member(target) is (_, var member)
            && !SymbolEqualityComparer.Default.Equals(part, member)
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

    static Borrow? Held(object holder, ISymbol? member, Dictionary<object, Borrow> state)
    {
        Borrow? held = state.TryGetValue(holder, out var whole) ? whole : null;
        if (member is not null)
            return state.TryGetValue(new Part(holder, member), out var stored)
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

    static void Invalidate(Dictionary<object, Borrow> state, Move move)
    {
        foreach (var holder in state.Keys.ToArray())
        {
            var borrow = state[holder];
            if (borrow.StaleBy is null && (borrow.MovedBy & move.Storage) != 0)
                state[holder] = borrow with { StaleBy = move.Label, Why = move.Why };
        }
    }

    static Borrow? Source(IOperation value, Dictionary<object, Borrow> state, Pass pass) =>
        Source(value, null, state, pass);

    static Borrow? Source(
        IOperation value,
        ISymbol? through,
        Dictionary<object, Borrow> state,
        Pass pass
    )
    {
        if (Holding(value) is { } holder)
            return Held(holder, through, state);
        var made = pass.Lending.Of(value, through);
        Borrow? source = null;
        foreach (var (from, member) in made.From)
            source = Join(source, Source(from, member, state, pass));
        return made.Kinds == 0 || made.OwnOnlyIfUnheld && source is not null
            ? source
            : Join(source, new Borrow(made.Kinds, null, null));
    }

    static bool Lends(IMethodSymbol method) =>
        method.RefKind != RefKind.None || Wraps(method.ReturnType);

    static bool Captured(IParameterSymbol parameter) =>
        parameter.RefKind != RefKind.None || Borrows(parameter.Type);

    sealed class Lending(Compilation compilation, WorldReach reach)
    {
        readonly ConcurrentDictionary<
            IMethodSymbol,
            (int Kinds, ImmutableArray<int> Passed)
        > known = new(SymbolEqualityComparer.Default);
        readonly ConcurrentDictionary<IParameterSymbol, bool> rebound = new(
            SymbolEqualityComparer.Default
        );

        public Made Of(IOperation value, ISymbol? through) =>
            Of(value, through, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));

        public bool Rebinds(IParameterSymbol parameter) =>
            rebound.GetOrAdd(
                parameter.OriginalDefinition,
                p =>
                    p.ContainingSymbol is IMethodSymbol method
                    && Bodies(method)
                        .SelectMany(body => body.Descendants())
                        .Any(operation =>
                            operation switch
                            {
                                ISimpleAssignmentOperation { Target: var target } => target,
                                IArgumentOperation
                                {
                                    Parameter.RefKind: RefKind.Out or RefKind.Ref,
                                    Value: var passed
                                } => passed,
                                _ => null,
                            }
                                is IParameterReferenceOperation written
                            && SymbolEqualityComparer.Default.Equals(written.Parameter, p)
                        )
            );

        Made Of(IOperation value, ISymbol? through, HashSet<IMethodSymbol> active)
        {
            if (Member(value) is ({ } holder, var member))
                return new(0, [(holder, member)]);
            switch (value)
            {
                case IConversionOperation { OperatorMethod: { } convert } conversion:
                    return Called(
                        convert,
                        null,
                        [(convert.Parameters[0], conversion.Operand)],
                        active
                    );
                case IConversionOperation conversion
                    when !SymbolEqualityComparer.Default.Equals(
                        conversion.Type,
                        conversion.Operand.Type
                    ):
                    return Made.Nothing;
                case IInlineArrayAccessOperation element:
                    return new(0, [(element.Instance, through)]);
                case IImplicitIndexerReferenceOperation indexed:
                    return indexed.IndexerSymbol switch
                    {
                        IPropertySymbol { GetMethod: { } get } => Called(
                            get,
                            indexed.Instance,
                            [],
                            active
                        ),
                        IMethodSymbol slice => Called(slice, indexed.Instance, [], active),
                        _ => Made.Nothing,
                    };
                case IInvocationOperation invocation:
                    return Called(
                        invocation.TargetMethod,
                        invocation.Instance,
                        Handed(invocation.Arguments),
                        active
                    );
                case IPropertyReferenceOperation { Property.GetMethod: { } get } property:
                    return Called(get, property.Instance, Handed(property.Arguments), active);
                case IObjectCreationOperation creation when Wraps(creation.Type):
                    return new(
                        0,
                        [
                            .. Handed(creation.Arguments)
                                .Where(a => Captured(a.Parameter))
                                .Select(a => (a.Value, (ISymbol?)null)),
                            .. (creation.Initializer?.Initializers ?? [])
                                .OfType<ISimpleAssignmentOperation>()
                                .Where(Binds)
                                .Select(a => (a.Value, (ISymbol?)null)),
                        ]
                    );
                default:
                    return new(0, [.. ValueFlow.Passed(value).Select(v => (v, through))]);
            }
        }

        static bool Binds(ISimpleAssignmentOperation assignment) =>
            Member(assignment.Target) is (_, var member)
            && (
                member is IFieldSymbol { RefKind: not RefKind.None }
                    ? assignment.IsRef
                    : Borrows(assignment.Target.Type)
            );

        static IEnumerable<(IParameterSymbol Parameter, IOperation Value)> Handed(
            ImmutableArray<IArgumentOperation> arguments
        )
        {
            foreach (var argument in arguments)
            {
                if (argument.Parameter is { } parameter)
                    yield return (parameter, argument.Value);
            }
        }

        Made Called(
            IMethodSymbol method,
            IOperation? instance,
            IEnumerable<(IParameterSymbol Parameter, IOperation Value)> arguments,
            HashSet<IMethodSymbol> active
        )
        {
            if (Effects.WalkOnly(instance?.Type))
                return Made.Nothing;
            var seen = reach.Sees(method.ContainingAssembly);
            if (seen && MovedBy(method.ReturnType, method.RefKind) is var own and not 0)
                return method.MethodKind == MethodKind.PropertyGet && instance is not null
                    ? new(own, [(instance, null)], OwnOnlyIfUnheld: true)
                    : new(own, []);
            if (!Lends(method) && (seen || !method.ReturnType.IsRefLikeType))
                return Made.Nothing;
            var (kinds, passed) = Of(method.OriginalDefinition, active);
            var from = ImmutableArray.CreateBuilder<(IOperation, ISymbol?)>();
            foreach (var ordinal in passed)
            {
                var value =
                    ordinal < 0
                        ? instance
                        : arguments.FirstOrDefault(a => a.Parameter.Ordinal == ordinal).Value;
                if (value is not null)
                    from.Add((value, null));
            }
            return new(kinds, from.ToImmutable());
        }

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
            var bodies = Bodies(method).ToArray();
            foreach (var body in bodies)
            {
                var locals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                foreach (var returned in Returned(body))
                    kinds |= Origin(returned, method, body, passed, active, locals);
            }
            if (bodies.Length == 0)
                passed = [.. Reachable(method)];
            active.Remove(method);
            (int Kinds, ImmutableArray<int> Passed) result = (kinds, [.. passed]);
            if (active.Count == 0)
                known[method] = result;
            return result;
        }

        // A scoped parameter counts too: Unsafe.AsRef takes one.
        static IEnumerable<int> Reachable(IMethodSymbol method)
        {
            if (!method.IsStatic && method.ContainingType.IsValueType)
                yield return -1;
            foreach (var parameter in method.Parameters)
            {
                if (
                    parameter.RefKind is RefKind.In or RefKind.Ref or RefKind.RefReadOnlyParameter
                    || parameter.Type.IsRefLikeType
                )
                    yield return parameter.Ordinal;
            }
        }

        IEnumerable<IOperation> Bodies(IMethodSymbol method)
        {
            foreach (var reference in method.DeclaringSyntaxReferences)
            {
                if (
                    compilation.ContainsSyntaxTree(reference.SyntaxTree)
                    && compilation
                        .GetSemanticModel(reference.SyntaxTree)
                        .GetOperation(reference.GetSyntax())
                        is { } body
                )
                    yield return body;
            }
        }

        int Origin(
            IOperation value,
            IMethodSymbol method,
            IOperation body,
            SortedSet<int> passed,
            HashSet<IMethodSymbol> active,
            HashSet<ISymbol> locals
        )
        {
            switch (value)
            {
                case IInstanceReferenceOperation:
                    passed.Add(-1);
                    return 0;
                case IParameterReferenceOperation reference:
                    passed.Add(Ordinal(reference.Parameter, method));
                    return 0;
                case ILocalReferenceOperation { Local: var local }:
                    if (!HoldsBorrow(local) || !locals.Add(local))
                        return 0;
                    var bound = 0;
                    foreach (var assigned in Bound(local, body))
                        bound |= Origin(assigned, method, body, passed, active, locals);
                    return bound;
            }
            var made = Of(value, null, active);
            var kinds = made.Kinds;
            if (!made.OwnOnlyIfUnheld)
            {
                foreach (var (from, _) in made.From)
                    kinds |= Origin(from, method, body, passed, active, locals);
            }
            return kinds;
        }

        // The static form of an extension member takes the receiver as its first argument.
        static int Ordinal(IParameterSymbol parameter, IMethodSymbol method)
        {
            var asStatic = !method.ContainingType.IsExtension;
            return parameter.ContainingSymbol is INamedTypeSymbol { IsExtension: true }
                ? asStatic
                    ? 0
                    : -1
                : asStatic
                && parameter.ContainingSymbol
                    is IMethodSymbol { IsStatic: false, ContainingType.IsExtension: true }
                    ? parameter.Ordinal + 1
                    : parameter.Ordinal;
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
                    case ISimpleAssignmentOperation assignment
                        when Target(assignment) is { } target
                            && SymbolEqualityComparer.Default.Equals(target, local):
                        yield return assignment.Value;
                        break;
                }
            }
        }

        static ISymbol? Target(ISimpleAssignmentOperation assignment)
        {
            if (!RefAcrossStructuralCallAnalyzer.Rebinds(assignment.Target, assignment.IsRef))
                return null;
            return Owner(assignment.Target) is var (owner, _)
                ? owner as ISymbol
                : Holder(assignment.Target);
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

    static bool Borrows(ITypeSymbol? type) => Effects.IsBorrow(type) || Wraps(type);

    static bool Wraps(ITypeSymbol? type) => Wrapped(type) is not null;

    static int? Wrapped(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named || !Enters(named))
            return null;
        int? kinds = null;
        foreach (var (part, byRef) in ValueFlow.Layout(named, Enters))
        {
            // A ref field may point at a copy, so it lends only what the value was built from.
            if (byRef != RefKind.None)
                kinds ??= 0;
            else if (Effects.IsBorrow(part))
                kinds = (kinds ?? 0) | MovedBy(part, RefKind.None);
        }
        return kinds;
    }

    static bool Enters(INamedTypeSymbol type) =>
        type.IsRefLikeType && !Symbols.InRuntime(type) && Program(type.ContainingAssembly);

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
