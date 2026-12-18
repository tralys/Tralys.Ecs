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
                start.RegisterOperationAction(
                    Analyze,
                    OperationKind.Invocation,
                    OperationKind.PropertyReference,
                    OperationKind.Argument
                );
        });
    }

    static void Analyze(OperationAnalysisContext context)
    {
        var (type, by) = context.Operation switch
        {
            IInvocationOperation invocation => (invocation.Type, invocation.TargetMethod.Name),
            IPropertyReferenceOperation property when Read(property) => (
                property.Type,
                property.Property.Name
            ),
            IArgumentOperation
            {
                Parameter: { RefKind: RefKind.Out or RefKind.Ref } parameter
            } argument => (parameter.Type, Called(argument.Parent)),
            _ => default,
        };
        if (type is null || by is null || Consequence(type) is not { } lost)
            return;
        var followed = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        if (
            context.Operation is IArgumentOperation output
                ? Stored(Declared(output.Value), [], output, followed)
                : HandedOn(context.Operation, [], followed)
        )
            return;
        context.ReportDiagnostic(
            Diagnostic.Create(
                Diagnostics.UndisposedScope,
                context.Operation.Syntax.GetLocation(),
                type.Name,
                by,
                lost
            )
        );
    }

    static bool Read(IPropertyReferenceOperation property) =>
        property.Parent switch
        {
            IAssignmentOperation assignment => assignment.Target != property,
            INameOfOperation => false,
            _ => true,
        };

    static string? Called(IOperation? call) =>
        call switch
        {
            IInvocationOperation invocation => invocation.TargetMethod.Name,
            IObjectCreationOperation creation => creation.Type?.Name,
            IPropertyReferenceOperation property => property.Property.Name,
            _ => null,
        };

    static IOperation Declared(IOperation target) =>
        target is IDeclarationExpressionOperation declaration ? declaration.Expression : target;

    static string? Consequence(ITypeSymbol type) =>
        Symbols.Attribute(type.OriginalDefinition, Symbols.MustDisposeAttribute) is { } attribute
        && attribute.ConstructorArguments.Length == 1
            ? attribute.ConstructorArguments[0].Value as string
            : null;

    static bool HandedOn(
        IOperation operation,
        ImmutableArray<ISymbol> path,
        HashSet<ISymbol> followed
    )
    {
        while (operation.Parent is { } outer && Yields(outer, operation))
            operation = outer;
        switch (operation.Parent)
        {
            case IArgumentOperation { Parameter.RefKind: RefKind.Out }:
                return false;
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
                        && LaterHandedOn(new HeldValue(local, path), initializer, followed);
            case ISimpleAssignmentOperation { Target: var target } assignment
                when assignment.Value == operation:
                return Stored(target, path, assignment, followed);
            default:
                return false;
        }
    }

    static bool Yields(IOperation outer, IOperation inner) =>
        outer switch
        {
            IConversionOperation => true,
            IConditionalOperation conditional => inner == conditional.WhenTrue
                || inner == conditional.WhenFalse,
            ISwitchExpressionArmOperation arm => inner == arm.Value,
            ISwitchExpressionOperation => inner is ISwitchExpressionArmOperation,
            _ => false,
        };

    static bool Stored(
        IOperation target,
        ImmutableArray<ISymbol> path,
        IOperation at,
        HashSet<ISymbol> followed
    ) =>
        HeldValue.Of(target, path) is { Variable: not ILocalSymbol { IsUsing: true } } held
            ? LaterHandedOn(held, at, followed)
        : HeldValue.Creation(target, path) is ({ } creation, var inside)
            ? HandedOn(creation, inside, followed)
        : HeldValue.Referent(target)
            is IParameterReferenceOperation { Parameter.RefKind: RefKind.Out or RefKind.Ref }
                or IFieldReferenceOperation
                or IPropertyReferenceOperation;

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
            if (!held.Is(operation))
                continue;
            var (reached, rest) = held.Reach(operation);
            if (HandedOn(reached, rest, followed))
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
            || Settled(start.Graph, start.Block, start.Index, start.Spared, held, handOns);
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

    static (ControlFlowGraph Graph, BasicBlock Block, int Index, ControlFlowBranch? Spared)? Start(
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
                    return (graph, block, i + 1, null);
            }
            if (block.BranchValue is { } value && Writes(value, held, assigned))
                return (
                    graph,
                    block,
                    block.Operations.Length + 1,
                    Refused(block, value, held, assigned)
                );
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
        operation switch
        {
            ISimpleAssignmentOperation { Target: var target } => held.OverwrittenBy(target),
            IArgumentOperation
            {
                Parameter.RefKind: RefKind.Out or RefKind.Ref,
                Value: var value
            } => held.OverwrittenBy(Declared(value)),
            _ => false,
        };

    static ControlFlowBranch? Refused(
        BasicBlock block,
        IOperation value,
        HeldValue held,
        TextSpan assigned
    ) =>
        EffectGraph.Unwrap(value)
            is IInvocationOperation
            {
                TargetMethod.ReturnType.SpecialType: SpecialType.System_Boolean
            } call
        && call.Arguments.Any(a =>
            a.Parameter?.RefKind == RefKind.Out
            && Assigns(a, held)
            && a.Syntax.Span.Contains(assigned)
        )
            ? block.ConditionKind == ControlFlowConditionKind.WhenFalse
                ? block.ConditionalSuccessor
                : block.FallThroughSuccessor
            : null;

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
        ControlFlowBranch? spared,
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
                    || branch == spared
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
