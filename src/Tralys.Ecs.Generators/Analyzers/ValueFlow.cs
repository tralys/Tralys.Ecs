using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

static class ValueFlow
{
    public static bool Passes(IOperation outer, IOperation inner) =>
        Passed(outer).Any(passed => passed == inner);

    public static IEnumerable<IOperation> Passed(IOperation outer) =>
        outer switch
        {
            IConversionOperation conversion => [conversion.Operand],
            IConditionalOperation { WhenFalse: { } otherwise } conditional =>
            [
                conditional.WhenTrue,
                otherwise,
            ],
            ICoalesceOperation coalesce => [coalesce.Value, coalesce.WhenNull],
            ISwitchExpressionOperation switched => switched.Arms,
            ISwitchExpressionArmOperation arm => [arm.Value],
            IConditionalAccessOperation access => [access.WhenNotNull],
            _ => [],
        };

    // A null member is one the pattern does not name: a list element, or what a Deconstruct hands out.
    public static IEnumerable<(ILocalSymbol Local, ImmutableArray<ISymbol?> Members)> Declared(
        IPatternOperation pattern
    )
    {
        var pending = new Stack<(IPatternOperation Pattern, ImmutableArray<ISymbol?> Members)>();
        pending.Push((pattern, []));
        while (pending.Count > 0)
        {
            var (current, members) = pending.Pop();
            if (Symbol(current) is ILocalSymbol local)
                yield return (local, members);
            switch (current)
            {
                case INegatedPatternOperation negated:
                    pending.Push((negated.Pattern, members));
                    break;
                case IBinaryPatternOperation binary:
                    pending.Push((binary.LeftPattern, members));
                    pending.Push((binary.RightPattern, members));
                    break;
                case IRecursivePatternOperation recursive:
                    foreach (var part in recursive.PropertySubpatterns)
                        pending.Push(
                            (
                                part.Pattern,
                                members.Add((part.Member as IMemberReferenceOperation)?.Member)
                            )
                        );
                    for (var i = 0; i < recursive.DeconstructionSubpatterns.Length; i++)
                        pending.Push(
                            (
                                recursive.DeconstructionSubpatterns[i],
                                members.Add(Element(recursive.MatchedType, i))
                            )
                        );
                    break;
                case IListPatternOperation list:
                    foreach (var item in list.Patterns)
                        pending.Push((item, members.Add(null)));
                    break;
                case ISlicePatternOperation { Pattern: { } sliced }:
                    pending.Push((sliced, members));
                    break;
            }
        }
    }

    static ISymbol? Symbol(IPatternOperation pattern) =>
        pattern switch
        {
            IDeclarationPatternOperation declaration => declaration.DeclaredSymbol,
            IRecursivePatternOperation recursive => recursive.DeclaredSymbol,
            IListPatternOperation list => list.DeclaredSymbol,
            _ => null,
        };

    static ISymbol? Element(ITypeSymbol matched, int position) =>
        matched is INamedTypeSymbol { IsTupleType: true, TupleElements: var elements }
        && position < elements.Length
            ? elements[position]
            : null;

    // A struct met inside itself gives its type arguments, not its fields, so the walk ends even where illegal code nests one for ever.
    public static IEnumerable<(ITypeSymbol Type, RefKind RefKind)> Layout(
        INamedTypeSymbol type,
        Func<INamedTypeSymbol, bool> enters
    )
    {
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default) { type };
        var pending = new Stack<(INamedTypeSymbol Type, ImmutableStack<ISymbol> Within)>();
        pending.Push((type, []));
        while (pending.Count > 0)
        {
            var (current, within) = pending.Pop();
            var nested = within.Contains(
                current.OriginalDefinition,
                SymbolEqualityComparer.Default
            );
            var inside = nested ? within : within.Push(current.OriginalDefinition);
            foreach (
                var part in nested
                    ? current.TypeArguments.Select(argument => (argument, RefKind.None))
                    : Parts(current)
            )
            {
                yield return part;
                if (part is (INamedTypeSymbol next, RefKind.None) && enters(next) && seen.Add(next))
                    pending.Push((next, inside));
            }
        }
    }

    // A referenced struct's private backing fields are not imported, but its auto-properties are.
    static IEnumerable<(ITypeSymbol Type, RefKind RefKind)> Parts(INamedTypeSymbol type)
    {
        if (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            yield return (type.TypeArguments[0], RefKind.None);
        foreach (var member in type.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false } field)
                yield return (field.Type, field.RefKind);
            else if (
                type.DeclaringSyntaxReferences.IsEmpty
                && member is IPropertySymbol { IsStatic: false, GetMethod: { } get, Type: var held }
                && IsAuto(get)
            )
                yield return (held, RefKind.None);
        }
    }

    public static IEnumerable<ControlFlowBranch> Taken(BasicBlock block)
    {
        bool? jumps =
            block.ConditionKind != ControlFlowConditionKind.None
            && block.BranchValue?.ConstantValue is { HasValue: true, Value: bool constant }
                ? constant == (block.ConditionKind == ControlFlowConditionKind.WhenTrue)
                : null;
        if (jumps != true && block.FallThroughSuccessor is { } next)
            yield return next;
        if (jumps != false && block.ConditionalSuccessor is { } conditional)
            yield return conditional;
    }

    public static bool IsAuto(IMethodSymbol accessor) =>
        accessor.AssociatedSymbol
            is IPropertySymbol
            {
                IsAbstract: false,
                IsVirtual: false,
                IsOverride: false,
                IsExtern: false,
                IsPartialDefinition: false,
                PartialImplementationPart: null,
            }
        && accessor.ContainingType.TypeKind != TypeKind.Interface
        && (
            accessor.IsImplicitlyDeclared
            || (
                accessor.DeclaringSyntaxReferences.Length == 1
                && accessor.DeclaringSyntaxReferences[0].GetSyntax()
                    is AccessorDeclarationSyntax { Body: null, ExpressionBody: null }
            )
            || (
                accessor.DeclaringSyntaxReferences.IsEmpty
                && Symbols.Has(accessor, Symbols.CompilerGenerated)
            )
        );
}
