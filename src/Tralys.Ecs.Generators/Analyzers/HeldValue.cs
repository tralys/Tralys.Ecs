using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

// A value in a field of a struct local or by-value parameter stays in the method until the variable, or a field on the path to the value, leaves it.
readonly struct HeldValue(ISymbol variable, ImmutableArray<IFieldSymbol> path)
{
    public ISymbol Variable { get; } = variable;

    public ImmutableArray<IFieldSymbol> Path { get; } = path;

    public static HeldValue? Of(IOperation target)
    {
        var current = EffectGraph.Unwrap(target);
        var path = ImmutableArray<IFieldSymbol>.Empty;
        while (
            current
                is IFieldReferenceOperation { Instance: { Type.IsValueType: true } instance } field
        )
        {
            path = path.Insert(0, field.Field);
            current = EffectGraph.Unwrap(instance);
        }
        return current switch
        {
            ILocalReferenceOperation reference when path.IsEmpty => new HeldValue(
                reference.Local,
                path
            ),
            ILocalReferenceOperation { Local: { RefKind: RefKind.None } local } => new HeldValue(
                local,
                path
            ),
            IParameterReferenceOperation { Parameter: { RefKind: RefKind.None } parameter } =>
                new HeldValue(parameter, path),
            _ => null,
        };
    }

    public static HeldValue? InField(IOperation target) =>
        Of(target) is { Path.IsEmpty: false } held ? held : null;

    public bool Is(IOperation operation) =>
        operation switch
        {
            ILocalReferenceOperation reference => SymbolEqualityComparer.Default.Equals(
                reference.Local,
                Variable
            ),
            IParameterReferenceOperation reference => SymbolEqualityComparer.Default.Equals(
                reference.Parameter,
                Variable
            ),
            _ => false,
        };

    public IOperation Reach(IOperation reference)
    {
        var current = reference;
        foreach (var field in Path)
        {
            if (
                current.Parent is not IFieldReferenceOperation parent
                || !SymbolEqualityComparer.Default.Equals(parent.Field, field)
            )
                break;
            current = parent;
        }
        return current;
    }

    public bool Same(HeldValue other) =>
        other.Path.Length == Path.Length && OverwrittenBy(other.Variable, other.Path);

    public bool OverwrittenBy(IOperation target) =>
        Of(target) is { } written && OverwrittenBy(written.Variable, written.Path);

    bool OverwrittenBy(ISymbol variable, ImmutableArray<IFieldSymbol> path)
    {
        if (!SymbolEqualityComparer.Default.Equals(variable, Variable) || path.Length > Path.Length)
            return false;
        for (var i = 0; i < path.Length; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(path[i], Path[i]))
                return false;
        }
        return true;
    }
}
