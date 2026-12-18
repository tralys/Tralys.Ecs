using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

readonly struct HeldValue(ISymbol variable, ImmutableArray<ISymbol> path)
{
    const string SpanType = "System.Span`1";

    public ISymbol Variable { get; } = variable;

    public ImmutableArray<ISymbol> Path { get; } = path;

    public static HeldValue? Of(IOperation target) => Of(target, []);

    public static HeldValue? Of(IOperation target, ImmutableArray<ISymbol> path)
    {
        var current = Root(target, ref path);
        if (current is IInstanceReferenceOperation receiver)
            return Created(receiver, ref path) is { } creation
                ? creation.Parent switch
                {
                    IVariableInitializerOperation
                    {
                        Parent: IVariableDeclaratorOperation declarator
                    } => new HeldValue(declarator.Symbol, path),
                    ISimpleAssignmentOperation { Target: var outer } assignment
                        when assignment.Value == creation => Of(outer, path),
                    _ => null,
                }
                : null;
        if (
            Elements(current) is ILocalReferenceOperation { Local.RefKind: RefKind.None } buffer
            && Made(buffer)
        )
            return new HeldValue(buffer.Local, path);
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

    public static (IOperation Creation, ImmutableArray<ISymbol> Path)? Creation(
        IOperation target,
        ImmutableArray<ISymbol> path
    ) =>
        Root(target, ref path) is IInstanceReferenceOperation receiver
        && Created(receiver, ref path) is { } creation
            ? (creation, path)
            : null;

    static IOperation Root(IOperation target, ref ImmutableArray<ISymbol> path)
    {
        var current = EffectGraph.Unwrap(target);
        while (true)
        {
            if (
                Member(current) is ({ } instance, var member)
                && (
                    instance.Type is { IsValueType: true }
                    || instance
                        is IInstanceReferenceOperation
                        {
                            ReferenceKind: InstanceReferenceKind.ImplicitReceiver
                        }
                )
            )
            {
                path = path.Insert(0, member);
                current = EffectGraph.Unwrap(instance);
            }
            else if (Bound(current) is { } referent)
                current = EffectGraph.Unwrap(referent);
            else
                return current;
        }
    }

    public static IOperation Referent(IOperation target)
    {
        var current = EffectGraph.Unwrap(target);
        while (Bound(current) is { } referent)
            current = EffectGraph.Unwrap(referent);
        return current;
    }

    static IOperation? Bound(IOperation operation)
    {
        if (
            operation is not ILocalReferenceOperation { Local: { RefKind: not RefKind.None } alias }
        )
            return null;
        var root = operation;
        while (root.Parent is not null)
            root = root.Parent;
        IOperation? bound = null;
        foreach (var inner in root.Descendants())
        {
            switch (inner)
            {
                case IVariableDeclaratorOperation declarator
                    when SymbolEqualityComparer.Default.Equals(declarator.Symbol, alias):
                    bound = declarator.Initializer?.Value;
                    break;
                case ISimpleAssignmentOperation
                {
                    IsRef: true,
                    Target: ILocalReferenceOperation rebound
                } when SymbolEqualityComparer.Default.Equals(rebound.Local, alias):
                    return null;
            }
        }
        return EffectGraph.Unwrap(bound) switch
        {
            ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation =>
                bound,
            { } element when Elements(element) is not null => bound,
            _ => null,
        };
    }

    static (IOperation? Instance, ISymbol Member)? Member(IOperation? operation) =>
        operation switch
        {
            IFieldReferenceOperation field => (field.Instance, field.Field),
            IPropertyReferenceOperation
            {
                Property: { IsIndexer: false, RefKind: RefKind.None } property
            } reference => (reference.Instance, property),
            _ => null,
        };

    // A nested initializer of a class member fills an object that already exists.
    static IOperation? Created(
        IInstanceReferenceOperation receiver,
        ref ImmutableArray<ISymbol> path
    )
    {
        while (receiver is { ReferenceKind: InstanceReferenceKind.ImplicitReceiver })
        {
            var initializer = receiver.Parent;
            while (
                initializer
                    is not (
                        null
                        or IObjectOrCollectionInitializerOperation
                        or IAnonymousObjectCreationOperation
                    )
            )
                initializer = initializer.Parent;
            if (initializer is IAnonymousObjectCreationOperation anonymous)
                return anonymous;
            switch (initializer?.Parent)
            {
                case IObjectCreationOperation
                or ITypeParameterObjectCreationOperation
                or IWithOperation:
                    return initializer.Parent;
                case IMemberInitializerOperation { InitializedMember: var member }
                    when receiver.Type is { IsValueType: true }
                        && Root(member, ref path) is IInstanceReferenceOperation outer:
                    receiver = outer;
                    continue;
            }
            break;
        }
        return null;
    }

    static IOperation? Elements(IOperation element) =>
        element switch
        {
            IArrayElementReferenceOperation { ArrayReference: var array } => EffectGraph.Unwrap(
                array
            ),
            IPropertyReferenceOperation { Property.IsIndexer: true, Instance: { } span }
                when Symbols.Is(span.Type, SpanType) => EffectGraph.Unwrap(span),
            _ => null,
        };

    // A local that ever holds another buffer may alias one outside the method.
    static bool Made(ILocalReferenceOperation buffer)
    {
        IOperation root = buffer;
        while (root.Parent is not null)
            root = root.Parent;
        var made = false;
        foreach (var operation in root.Descendants())
        {
            if (
                operation is IVariableDeclaratorOperation declarator
                && SymbolEqualityComparer.Default.Equals(declarator.Symbol, buffer.Local)
            )
                made = declarator.Initializer?.Value is { } value && Fresh(value);
            else if (
                operation is ILocalReferenceOperation reference
                && SymbolEqualityComparer.Default.Equals(reference.Local, buffer.Local)
                && Rebinds(reference)
            )
                return false;
        }
        return made;
    }

    static bool Rebinds(ILocalReferenceOperation reference)
    {
        IOperation written = reference;
        while (written.Parent is ITupleOperation tuple)
            written = tuple;
        return written.Parent switch
        {
            ISimpleAssignmentOperation assignment when assignment.Target == written =>
                assignment.IsRef || !Fresh(assignment.Value),
            ISimpleAssignmentOperation { IsRef: true } => true,
            IAssignmentOperation assignment => assignment.Target == written,
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            IVariableInitializerOperation
            {
                Parent: IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None },
            } => true,
            _ => false,
        };
    }

    static bool Fresh(IOperation value) =>
        EffectGraph.Unwrap(value)
            is IArrayCreationOperation
                or ICollectionExpressionOperation
                or {
                    Syntax: StackAllocArrayCreationExpressionSyntax
                        or ImplicitStackAllocArrayCreationExpressionSyntax
                };

    public static bool SameMember(ISymbol member, ISymbol other) =>
        member is IFieldSymbol { CorrespondingTupleField: { } element }
        && other is IFieldSymbol { CorrespondingTupleField: { } otherElement }
            ? element.Name == otherElement.Name
            : SymbolEqualityComparer.Default.Equals(member, other);

    public bool Is(IOperation operation) =>
        operation switch
        {
            ILocalReferenceOperation reference => SymbolEqualityComparer.Default.Equals(
                reference.Local,
                Variable
            ) || Past(reference) is not null,
            IParameterReferenceOperation reference => SymbolEqualityComparer.Default.Equals(
                reference.Parameter,
                Variable
            ),
            _ => false,
        };

    int? Past(ILocalReferenceOperation alias)
    {
        if (
            Bound(alias) is null
            || Of(alias) is not { } at
            || !SymbolEqualityComparer.Default.Equals(at.Variable, Variable)
        )
            return null;
        var shared = Math.Min(at.Path.Length, Path.Length);
        for (var i = 0; i < shared; i++)
        {
            if (!SameMember(at.Path[i], Path[i]))
                return null;
        }
        return shared;
    }

    public (IOperation Reached, ImmutableArray<ISymbol> Beyond) Reach(IOperation reference)
    {
        var current = reference;
        if (current.Parent is { } element && Elements(element) == current)
            current = element;
        var reached =
            reference is ILocalReferenceOperation alias
            && !SymbolEqualityComparer.Default.Equals(alias.Local, Variable)
            && Past(alias) is { } past
                ? past
                : 0;
        while (
            reached < Path.Length
            && current.Parent is { } parent
            && Member(parent) is (_, var member)
            && SameMember(member, Path[reached])
        )
        {
            current = parent;
            reached++;
        }
        return (current, Path.RemoveRange(0, reached));
    }

    public bool Same(HeldValue other) =>
        other.Path.Length == Path.Length && OverwrittenBy(other.Variable, other.Path);

    public bool OverwrittenBy(IOperation target) =>
        Of(target) is { } written && OverwrittenBy(written.Variable, written.Path);

    bool OverwrittenBy(ISymbol variable, ImmutableArray<ISymbol> path)
    {
        if (!SymbolEqualityComparer.Default.Equals(variable, Variable) || path.Length > Path.Length)
            return false;
        for (var i = 0; i < path.Length; i++)
        {
            if (!SameMember(path[i], Path[i]))
                return false;
        }
        return true;
    }
}
