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
        var body = Body(invocation);
        if (!FromCommandsSource(EffectGraph.Unwrap(invocation.Instance), body))
            return;
        var inQuery =
            context.ContainingSymbol is IMethodSymbol method
            && (Symbols.Has(method, Symbols.Query) || Symbols.IsKernelExecute(method));
        new Trace(context, body, inQuery).Run(invocation);
    }

    sealed class Trace(OperationAnalysisContext context, IOperation body, bool inQuery)
    {
        readonly Stack<(IOperation Value, ImmutableArray<ISymbol> Path)> flows = new();
        readonly Stack<HeldValue> held = new();
        readonly List<HeldValue> followed = [];
        readonly HashSet<IOperation> reported = [];

        public void Run(IOperation created)
        {
            flows.Push((created, []));
            while (flows.Count > 0 || held.Count > 0)
            {
                if (flows.Count > 0)
                {
                    var (value, path) = flows.Pop();
                    Flow(value, path);
                    continue;
                }
                var variable = held.Pop();
                if (followed.Any(variable.Same))
                    continue;
                followed.Add(variable);
                foreach (var operation in body.Descendants())
                {
                    if (variable.Is(operation))
                        flows.Push(variable.Reach(operation));
                }
            }
        }

        void Flow(IOperation value, ImmutableArray<ISymbol> path)
        {
            while (value.Parent is { } parent && Carries(parent, value, ref path))
                value = parent;
            switch (value.Parent)
            {
                case ISimpleAssignmentOperation assignment when assignment.Target == value:
                    return;
                case ICoalesceAssignmentOperation assignment when assignment.Target == value:
                    flows.Push((assignment, path));
                    return;
                case (ISimpleAssignmentOperation or ICoalesceAssignmentOperation)
                and IAssignmentOperation assignment:
                    Store(assignment.Target, path, assignment);
                    flows.Push((assignment, path));
                    return;
                case IDeconstructionAssignmentOperation deconstruction
                    when deconstruction.Value == value:
                    Receive(deconstruction.Target, path, deconstruction);
                    flows.Push((deconstruction, path));
                    return;
                case IForEachLoopOperation loop when loop.Collection == value:
                    Receive(loop.LoopControlVariable, path, loop);
                    return;
                case IVariableInitializerOperation
                {
                    Parent: IVariableDeclaratorOperation declarator
                }:
                    held.Push(new HeldValue(declarator.Symbol, path));
                    return;
                case IReturnOperation returned:
                    Report(returned, "returned from the method");
                    return;
                case IArgumentOperation
                {
                    Parent: IInvocationOperation { TargetMethod: var method }
                } argument when Passed(method):
                    Report(argument, $"passed to '{method.ContainingType.Name}.{method.Name}'");
                    return;
                case IArgumentOperation
                {
                    Parent: IPropertyReferenceOperation { Property: var indexer }
                } argument when Passed(indexer):
                    Report(argument, $"passed to '{indexer.ContainingType.Name}.this[]'");
                    return;
                case IArgumentOperation
                {
                    Parent: IObjectCreationOperation { Constructor: { } constructor }
                } argument when Passed(constructor):
                    Report(
                        argument,
                        $"passed to the '{constructor.ContainingType.Name}' constructor"
                    );
                    return;
            }
        }

        bool Passed(ISymbol? callee) =>
            inQuery
            && callee is not null
            && !callee.Locations.Any(l => l.IsInSource)
            && callee.ContainingNamespace?.ToDisplayString() != Symbols.RuntimeNamespace;

        void Receive(IOperation target, ImmutableArray<ISymbol> path, IOperation at)
        {
            switch (target)
            {
                case IVariableDeclaratorOperation declarator:
                    held.Push(new HeldValue(declarator.Symbol, path));
                    return;
                case IDeclarationExpressionOperation declaration:
                    Receive(declaration.Expression, path, at);
                    return;
                case ITupleOperation tuple
                    when !path.IsEmpty
                        && Position(path[0]) is var position and >= 0
                        && position < tuple.Elements.Length:
                    Receive(tuple.Elements[position], path.RemoveAt(0), at);
                    return;
                case ITupleOperation tuple:
                    foreach (var element in tuple.Elements)
                    {
                        if (MayHold(element.Type))
                            Receive(element, [], at);
                    }
                    return;
                default:
                    Store(target, path, at);
                    return;
            }
        }

        void Store(IOperation target, ImmutableArray<ISymbol> path, IOperation at)
        {
            if (HeldValue.Of(target, path) is { } local)
                held.Push(local);
            else if (HeldValue.Creation(target, path) is ({ } creation, var inside))
                flows.Push((creation, inside));
            else if (Stored(target) is { } how)
                Report(at, how);
        }

        void Report(IOperation at, string how)
        {
            if (reported.Add(at))
                context.ReportDiagnostic(
                    Diagnostic.Create(Diagnostics.PlaceholderEscapes, at.Syntax.GetLocation(), how)
                );
        }

        bool Carries(IOperation parent, IOperation value, ref ImmutableArray<ISymbol> path)
        {
            switch (parent)
            {
                case IConversionOperation conversion:
                    if (conversion.OperatorMethod is not null)
                        path = [];
                    return true;
                case ITupleOperation tuple:
                    var position = tuple.Elements.IndexOf(value);
                    path =
                        tuple.Type is INamedTypeSymbol { IsTupleType: true } type
                        && position >= 0
                        && position < type.TupleElements.Length
                            ? path.Insert(0, type.TupleElements[position])
                            : [];
                    return true;
                case IArgumentOperation
                {
                    Parent: IObjectCreationOperation { Constructor: var constructor }
                }:
                    return !Passed(constructor);
                case IObjectCreationOperation when value is IArgumentOperation:
                    path = [];
                    return true;
                case IFieldReferenceOperation field when field.Instance == value:
                    return Into(field.Field, field.Type, ref path);
                case IPropertyReferenceOperation { Property.IsIndexer: false } property
                    when property.Instance == value:
                    return Into(property.Property, property.Type, ref path);
                case IPropertyReferenceOperation { Property.IsIndexer: true } indexer:
                    return indexer.Instance == value && MayHold(indexer.Type);
                case IArrayElementReferenceOperation element:
                    return element.ArrayReference == value && MayHold(element.Type);
                case ICoalesceOperation
                or IArrayInitializerOperation
                or ICollectionExpressionOperation
                or ISpreadOperation:
                    return true;
                case IConditionalOperation conditional:
                    return conditional.Condition != value;
                case ISwitchExpressionArmOperation arm:
                    return arm.Value == value;
                case ISwitchExpressionOperation switched:
                    return switched.Value != value;
                case IArrayCreationOperation array:
                    return array.Initializer == value;
                default:
                    return false;
            }
        }
    }

    static bool Into(ISymbol member, ITypeSymbol? type, ref ImmutableArray<ISymbol> path)
    {
        if (path.IsEmpty)
            return MayHold(type);
        if (!HeldValue.SameMember(member, path[0]))
            return false;
        path = path.RemoveAt(0);
        return true;
    }

    static bool MayHold(ITypeSymbol? type, HashSet<ITypeSymbol>? seen = null) =>
        type switch
        {
            null => true,
            { SpecialType: SpecialType.System_String } => false,
            INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable => MayHold(nullable.TypeArguments[0], seen),
            INamedTypeSymbol { IsValueType: true } value when !Symbols.Is(value, Symbols.Entity) =>
                (seen ??= new(SymbolEqualityComparer.Default)).Add(value)
                    && value
                        .GetMembers()
                        .OfType<IFieldSymbol>()
                        .Any(field => !field.IsStatic && MayHold(field.Type, seen)),
            _ => true,
        };

    static int Position(ISymbol member)
    {
        if (member is IFieldSymbol { CorrespondingTupleField: { } element } field)
        {
            var elements = field.ContainingType.TupleElements;
            for (var i = 0; i < elements.Length; i++)
            {
                if (elements[i].CorrespondingTupleField?.Name == element.Name)
                    return i;
            }
        }
        return -1;
    }

    static string? Stored(IOperation target) =>
        HeldValue.Referent(target) switch
        {
            IParameterReferenceOperation
            {
                Parameter: { RefKind: RefKind.Out or RefKind.Ref } parameter,
            } =>
                $"returned through the {(parameter.RefKind == RefKind.Out ? "out" : "ref")} parameter '{parameter.Name}'",
            IFieldReferenceOperation
            or IPropertyReferenceOperation
            or IArrayElementReferenceOperation => "stored outside the method",
            _ => null,
        };

    static bool FromCommandsSource(
        IOperation? instance,
        IOperation body,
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
            ILocalReferenceOperation reference => (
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

    static IOperation Body(IOperation operation)
    {
        var current = operation;
        while (current.Parent is not null)
            current = current.Parent;
        return current;
    }
}
