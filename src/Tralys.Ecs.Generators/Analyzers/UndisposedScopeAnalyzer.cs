using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>A <c>[MustDispose]</c> handle does its closing work only on dispose, so one that is neither disposed nor handed on loses that
/// work silently.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UndisposedScopeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Diagnostics.UndisposedScope];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!Symbols.IsRuntime(start.Compilation.Assembly))
                start.RegisterOperationAction(Analyze, OperationKind.Invocation);
        });
    }

    static void Analyze(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (invocation.Type is not { } type || Consequence(type) is not { } lost)
            return;
        if (HandedOn(invocation, new HashSet<ISymbol>(SymbolEqualityComparer.Default)))
            return;
        context.ReportDiagnostic(
            Diagnostic.Create(
                Diagnostics.UndisposedScope,
                invocation.Syntax.GetLocation(),
                type.Name,
                invocation.TargetMethod.Name,
                lost
            )
        );
    }

    static string? Consequence(ITypeSymbol type) =>
        Symbols.Attribute(type.OriginalDefinition, Symbols.MustDisposeAttribute) is { } attribute
        && attribute.ConstructorArguments.Length == 1
            ? attribute.ConstructorArguments[0].Value as string
            : null;

    static bool HandedOn(IOperation operation, HashSet<ISymbol> followed)
    {
        var parent = operation.Parent;
        while (
            parent
                is IConversionOperation
                    or IConditionalOperation
                    or ISwitchExpressionArmOperation
                    or ISwitchExpressionOperation
        )
        {
            operation = parent;
            parent = parent.Parent;
        }
        switch (parent)
        {
            case IUsingOperation or IReturnOperation or IArgumentOperation:
                return true;
            case IInvocationOperation { TargetMethod.Name: "Dispose" } call:
                return call.Instance == operation;
            case IVariableInitializerOperation initializer:
                IOperation? declaration = initializer.Parent;
                while (declaration is IVariableDeclaratorOperation or IVariableDeclarationOperation)
                    declaration = declaration.Parent;
                return declaration
                        is IVariableDeclarationGroupOperation
                        {
                            Parent: IUsingOperation or IUsingDeclarationOperation
                        }
                    || initializer.Parent is IVariableDeclaratorOperation { Symbol: var local }
                        && LaterHandedOn(new HeldValue(local, []), initializer, followed);
            case ISimpleAssignmentOperation { Target: var target } assignment
                when assignment.Value == operation:
                return HeldValue.Of(target) is { Variable: not ILocalSymbol { IsUsing: true } } held
                        ? LaterHandedOn(held, assignment, followed)
                    : HeldValue.Creation(target) is { } creation ? HandedOn(creation, followed)
                    : EffectGraph.Unwrap(target)
                        is IParameterReferenceOperation
                            {
                                Parameter.RefKind: RefKind.Out or RefKind.Ref
                            }
                            or IFieldReferenceOperation
                            or IPropertyReferenceOperation;
            default:
                return false;
        }
    }

    static bool LaterHandedOn(HeldValue held, IOperation from, HashSet<ISymbol> followed)
    {
        if (!followed.Add(held.Variable))
            return false;
        var root = from;
        while (root.Parent is not null)
            root = root.Parent;
        var handOns = new HashSet<SyntaxNode>();
        var elsewhere = false;
        foreach (var operation in root.Descendants())
        {
            if (held.Is(operation) && HandedOn(held.Reach(operation), followed))
            {
                handOns.Add(operation.Syntax);
                elsewhere |= Function(operation) != Function(from);
            }
        }
        if (handOns.Count == 0)
            return false;
        return elsewhere
            || Graph(root) is not { } graph
            || Start(graph, held, from.Syntax.Span) is not { } start
            || Settled(start.Graph, start.Block, start.Index, held, handOns);
    }

    static IOperation? Function(IOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
                return current;
        }
        return null;
    }

    static ControlFlowGraph? Graph(IOperation root) =>
        root switch
        {
            IMethodBodyOperation body => ControlFlowGraph.Create(body),
            IConstructorBodyOperation body => ControlFlowGraph.Create(body),
            IBlockOperation block => ControlFlowGraph.Create(block),
            _ => null,
        };

    static (ControlFlowGraph Graph, BasicBlock Block, int Index)? Start(
        ControlFlowGraph graph,
        HeldValue held,
        TextSpan assigned
    )
    {
        foreach (var block in graph.Blocks)
        {
            for (var i = 0; i < block.Operations.Length; i++)
            {
                if (Writes(block.Operations[i], held, assigned))
                    return (graph, block, i + 1);
            }
            if (block.BranchValue is { } value && Writes(value, held, assigned))
                return (graph, block, block.Operations.Length + 1);
        }
        foreach (var function in graph.LocalFunctions)
        {
            if (
                Start(graph.GetLocalFunctionControlFlowGraph(function), held, assigned) is { } found
            )
                return found;
        }
        foreach (var block in graph.Blocks)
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
                {
                    if (
                        Start(graph.GetAnonymousFunctionControlFlowGraph(lambda), held, assigned) is
                        { } found
                    )
                        return found;
                }
            }
        }
        return null;
    }

    static bool Writes(IOperation operation, HeldValue held, TextSpan assigned) =>
        operation
            .DescendantsAndSelf()
            .Any(inner => Assigns(inner, held) && inner.Syntax.Span.Contains(assigned));

    static bool Assigns(IOperation operation, HeldValue held) =>
        operation is ISimpleAssignmentOperation { Target: var target }
        && held.OverwrittenBy(target);

    enum Step
    {
        None,
        HandedOn,
        Overwritten,
    }

    static Step Of(IOperation operation, HeldValue held, HashSet<SyntaxNode> handOns)
    {
        var overwritten = false;
        foreach (var inner in operation.DescendantsAndSelf())
        {
            if (held.Is(inner) && handOns.Contains(inner.Syntax))
                return Step.HandedOn;
            overwritten |= Assigns(inner, held);
        }
        return overwritten ? Step.Overwritten : Step.None;
    }

    // A path that throws owes nothing.
    static bool Settled(
        ControlFlowGraph graph,
        BasicBlock start,
        int index,
        HeldValue held,
        HashSet<SyntaxNode> handOns
    )
    {
        var blocks = graph.Blocks;
        var scanned = new bool[blocks.Length];
        var work = new Stack<(BasicBlock Block, int From)>();
        work.Push((start, index));
        while (work.Count > 0)
        {
            var (block, from) = work.Pop();
            var step = Step.None;
            for (var i = from; i < block.Operations.Length && step == Step.None; i++)
                step = Of(block.Operations[i], held, handOns);
            if (
                step == Step.None
                && from <= block.Operations.Length
                && block.BranchValue is { } value
            )
                step = Of(value, held, handOns);
            if (step == Step.Overwritten)
                return false;
            if (step == Step.HandedOn)
                continue;
            foreach (var branch in new[] { block.FallThroughSuccessor, block.ConditionalSuccessor })
            {
                if (
                    branch
                    is null
                        or {
                            Semantics: ControlFlowBranchSemantics.Throw
                                or ControlFlowBranchSemantics.Rethrow
                                or ControlFlowBranchSemantics.StructuredExceptionHandling
                                or ControlFlowBranchSemantics.Error
                        }
                )
                    continue;
                var through = Step.None;
                foreach (var region in branch.FinallyRegions)
                {
                    for (
                        var ordinal = region.FirstBlockOrdinal;
                        ordinal <= region.LastBlockOrdinal && through == Step.None;
                        ordinal++
                    )
                    {
                        foreach (var operation in blocks[ordinal].Operations)
                        {
                            through = Of(operation, held, handOns);
                            if (through != Step.None)
                                break;
                        }
                    }
                    if (through != Step.None)
                        break;
                }
                if (through == Step.Overwritten)
                    return false;
                if (through == Step.HandedOn || branch.Destination is not { } next)
                    continue;
                if (next.Kind == BasicBlockKind.Exit)
                    return false;
                if (!scanned[next.Ordinal])
                {
                    scanned[next.Ordinal] = true;
                    work.Push((next, 0));
                }
            }
        }
        return true;
    }
}
