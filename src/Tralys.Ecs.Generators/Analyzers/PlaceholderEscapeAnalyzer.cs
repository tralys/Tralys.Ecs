using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>An entity created through <c>Commands</c> taken from a parameter, a chunk view or a local holding either is a placeholder until
/// playback, so it must not outlive its buffer.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PlaceholderEscapeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [Diagnostics.PlaceholderEscapes];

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
        if (
            invocation.TargetMethod.Name != Symbols.Member.Create
            || !Symbols.Is(invocation.TargetMethod.ContainingType, Symbols.Commands)
        )
            return;
        if (!FromCommandsSource(EffectGraph.Unwrap(invocation.Instance), Body(invocation)))
            return;
        var inQuery =
            context.ContainingSymbol is IMethodSymbol method
            && (Symbols.Has(method, Symbols.Query) || Symbols.IsKernelExecute(method));

        var use = Destination(Consumer(invocation));
        if (Escape(use, inQuery) is { } how)
        {
            context.ReportDiagnostic(
                Diagnostic.Create(Diagnostics.PlaceholderEscapes, use.Syntax.GetLocation(), how)
            );
            return;
        }

        if (Held(use) is not { } first || Body(invocation) is not { } body)
            return;

        var followed = new List<HeldValue>();
        var pending = new Stack<HeldValue>();
        pending.Push(first);
        while (pending.Count > 0)
        {
            var held = pending.Pop();
            if (followed.Any(held.Same))
                continue;
            followed.Add(held);
            foreach (var operation in body.Descendants())
            {
                if (!held.Is(operation))
                    continue;
                var reached = held.Reach(operation);
                var consumer = Consumer(reached);
                if (
                    consumer is ISimpleAssignmentOperation assignment
                    && ReferenceEquals(EffectGraph.Unwrap(assignment.Target), reached)
                )
                    continue;
                consumer = Destination(consumer);
                if (Escape(consumer, inQuery) is { } escape)
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.PlaceholderEscapes,
                            consumer.Syntax.GetLocation(),
                            escape
                        )
                    );
                else if (Held(consumer) is { } copy)
                    pending.Push(copy);
            }
        }
    }

    static HeldValue? Held(IOperation consumer) =>
        consumer switch
        {
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } =>
                new HeldValue(declarator.Symbol, []),
            ISimpleAssignmentOperation { Target: var target } => HeldValue.Of(target),
            _ => null,
        };

    static IOperation Destination(IOperation consumer) =>
        consumer is ISimpleAssignmentOperation { Target: var target }
        && HeldValue.Of(target) is null
        && HeldValue.Creation(target) is { } creation
            ? Destination(Consumer(creation))
            : consumer;

    static string? Escape(IOperation consumer, bool inQuery) =>
        consumer switch
        {
            IReturnOperation => "returned from the method",
            ISimpleAssignmentOperation { Target: var target }
                when EffectGraph.Unwrap(target)
                    is IParameterReferenceOperation
                    {
                        Parameter: { RefKind: RefKind.Out or RefKind.Ref } parameter,
                    } =>
                $"returned through the {(parameter.RefKind == RefKind.Out ? "out" : "ref")} parameter '{parameter.Name}'",
            ISimpleAssignmentOperation
            {
                Target: var target,
                Parent: not IObjectOrCollectionInitializerOperation
            }
                when EffectGraph.Unwrap(target)
                    is IFieldReferenceOperation
                        or IPropertyReferenceOperation
                        or IArrayElementReferenceOperation
                    && HeldValue.InField(target) is null => "stored outside the method",
            IArgumentOperation { Parent: IInvocationOperation { TargetMethod: var method } }
                when inQuery
                    && !method.Locations.Any(l => l.IsInSource)
                    && method.ContainingNamespace?.ToDisplayString() != Symbols.RuntimeNamespace =>
                $"passed to '{method.ContainingType.Name}.{method.Name}'",
            _ => null,
        };

    static bool FromCommandsSource(
        IOperation? instance,
        IOperation? body,
        HashSet<ILocalSymbol>? followed = null
    ) =>
        instance switch
        {
            IParameterReferenceOperation => true,
            IPropertyReferenceOperation
            {
                Property.Name: Symbols.Member.Commands,
                Instance.Type: { } owner
            } => Symbols.Is(owner, Symbols.ChunkView),
            ILocalReferenceOperation reference when body is not null => (
                followed ??= new(SymbolEqualityComparer.Default)
            ).Add(reference.Local)
                && body.Descendants()
                    .OfType<IVariableDeclaratorOperation>()
                    .FirstOrDefault(d =>
                        SymbolEqualityComparer.Default.Equals(d.Symbol, reference.Local)
                    )
                    ?.Initializer?.Value
                    is { } value
                && FromCommandsSource(EffectGraph.Unwrap(value), body, followed),
            _ => false,
        };

    static IOperation Consumer(IOperation operation)
    {
        var current = operation;
        while (current.Parent is IConversionOperation)
            current = current.Parent;
        return current.Parent ?? current;
    }

    static IOperation? Body(IOperation operation)
    {
        var current = operation;
        while (current.Parent is not null)
            current = current.Parent;
        return current;
    }
}
