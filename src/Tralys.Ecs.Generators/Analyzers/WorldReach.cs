using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

readonly record struct Move(int Storage, string Label, string? Why = null);

sealed class WorldReach(Compilation compilation)
{
    const string Anything = "a delegate may call anything";

    readonly ConcurrentDictionary<ITypeSymbol, string?> holds = new(SymbolEqualityComparer.Default);
    readonly ConcurrentDictionary<ITypeSymbol, string?> statics = new(
        SymbolEqualityComparer.Default
    );
    readonly ConcurrentDictionary<IAssemblySymbol, bool> sees = new(SymbolEqualityComparer.Default);
    readonly ConcurrentDictionary<IMethodSymbol, string?> captures = new(
        SymbolEqualityComparer.Default
    );
    readonly Lazy<Compilation> everything = new(() =>
        compilation.WithOptions(
            compilation.Options.WithMetadataImportOptions(MetadataImportOptions.All)
        )
    );

    public Move Of(IOperation operation, IReadOnlyDictionary<CaptureId, IOperation> captures)
    {
        if (
            operation is IInvocationOperation
            {
                TargetMethod: { MethodKind: MethodKind.DelegateInvoke } invoke
            }
        )
            return new Move(Effects.Moves, EffectGraph.Name(invoke), Anything);
        if (operation is IFunctionPointerInvocationOperation pointer)
            return new Move(Effects.Moves, pointer.Target.Syntax.ToString(), Anything);
        var move = default(Move);
        foreach (var callee in EffectGraph.Callees(operation, compilation))
        {
            var call = Call(callee.Method, callee.Instance, callee.Arguments, captures);
            if (call.Storage != 0)
                move = call with { Storage = call.Storage | move.Storage };
        }
        return move;
    }

    // Every [Effect] is checked against its body in the compilation that declares it, so a declared one is trusted.
    Move Call(
        IMethodSymbol method,
        IOperation? instance,
        IOperation[] arguments,
        IReadOnlyDictionary<CaptureId, IOperation> captures
    )
    {
        if (Implementation(method, instance, captures) is { } known)
            return known.Method is null
                ? default
                : Call(known.Method, known.Receiver, arguments, captures);
        var label = EffectGraph.Name(method);
        IOperation[] handed = [.. arguments.Where(a => !Empty(a))];
        arguments = [.. handed.Select(Unconverted)];
        if (arguments.Any(a => a.Type is { TypeKind: TypeKind.Delegate }))
            return new Move(
                Effects.Moves,
                label,
                "it is handed a delegate, which may call anything"
            );
        if (Effects.Declared(method) is { } declared)
            return new Move(declared & Effects.Moves, label);
        var receiver = instance is null ? null : Unconverted(instance);
        var why = Symbols.InRuntime(method)
            ? method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor
            && (Foreign(receiver?.Type) || arguments.Any(a => Foreign(a.Type)))
                ? Reaches(method, receiver, arguments)
                : null
            : Trivial(method, arguments)
                ? null
                : (Harmless(instance, captures) ? null : Dispatched(method, instance))
                    ?? (
                        Sees(method.ContainingAssembly)
                            ? Reaches(method, receiver, arguments)
                            : CallsBack(receiver, handed, captures)
                    );
        return why is null ? default : new Move(Effects.Moves, label, why);
    }

    static (IMethodSymbol? Method, IOperation Receiver)? Implementation(
        IMethodSymbol method,
        IOperation? instance,
        IReadOnlyDictionary<CaptureId, IOperation> captures
    )
    {
        if (method.IsStatic || method.ContainingType.TypeKind != TypeKind.Interface)
            return null;
        for (var current = instance; current is not null; )
        {
            switch (current.Type)
            {
                case IArrayTypeSymbol:
                    return (null, current);
                case INamedTypeSymbol { IsValueType: true } or INamedTypeSymbol { IsSealed: true }:
                    return
                        current.Type.FindImplementationForInterfaceMember(method)
                            is IMethodSymbol
                            {
                                ContainingType.TypeKind: not TypeKind.Interface
                            } found
                        ? (found, current)
                        : null;
            }
            if (
                current is IInvocationOperation invocation
                && Implementation(invocation.TargetMethod, invocation.Instance, captures)
                    is (null, _)
            )
                return (null, current);
            current = current switch
            {
                IConversionOperation { OperatorMethod: null } conversion => conversion.Operand,
                IFlowCaptureReferenceOperation reference => captures.TryGetValue(
                    reference.Id,
                    out var value
                )
                    ? value
                    : null,
                _ => null,
            };
        }
        return null;
    }

    static bool Empty(IOperation argument)
    {
        while (argument is IConversionOperation conversion)
            argument = conversion.Operand;
        return argument is ILiteralOperation or IDefaultValueOperation;
    }

    static IOperation Unconverted(IOperation operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null } conversion)
            operation = conversion.Operand;
        return operation;
    }

    string? Dispatched(IMethodSymbol method, IOperation? instance)
    {
        if (!(method.IsAbstract || method.IsVirtual || method.IsOverride) || method.IsSealed)
            return null;
        var implemented = method.ContainingType.TypeKind == TypeKind.Interface;
        // An interface is implemented anywhere; a class virtual rooted outside code built on the runtime is taken to stay outside it.
        if (!implemented && !Sees(Root(method).ContainingAssembly))
            return null;
        var dispatched =
            method.IsStatic
            || instance?.Type
                is not (
                    INamedTypeSymbol { IsValueType: true }
                    or INamedTypeSymbol { IsSealed: true }
                )
                && instance is not IInstanceReferenceOperation { Syntax: BaseExpressionSyntax };
        return !dispatched ? null
            : implemented ? "any implementation of it may reach a world"
            : "an override of it may reach a world";
    }

    static ISymbol Root(ISymbol member)
    {
        var root = member.OriginalDefinition;
        while (Overridden(root) is { } overridden)
            root = overridden.OriginalDefinition;
        return root;
    }

    static ISymbol? Overridden(ISymbol member) =>
        member switch
        {
            IMethodSymbol method => method.OverriddenMethod,
            IPropertySymbol property => property.OverriddenProperty,
            IEventSymbol @event => @event.OverriddenEvent,
            _ => null,
        };

    string? Reaches(IMethodSymbol method, IOperation? instance, IOperation[] arguments)
    {
        if (!method.IsStatic && method.MethodKind != MethodKind.Constructor)
        {
            if (Route(instance?.Type) is { } held)
                return Through(Operand(instance), held);
            if (Route(method.ContainingType) is { } own)
                return Through("this", own);
            if (method.MethodKind == MethodKind.LocalFunction && Captures(method) is { } captured)
                return Through(null, captured);
        }
        if (StaticRoute(method.ContainingType) is { } shared)
            return Through(null, shared);
        foreach (var argument in arguments)
        {
            if (Route(argument.Type) is { } passed)
                return Through(Operand(argument), passed);
        }
        return null;
    }

    static string Through(string? operand, string route) =>
        "it reaches a world through " + (operand is null ? route : operand + " → " + route);

    static string? Operand(IOperation? operation)
    {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;
        return operation switch
        {
            ILocalReferenceOperation local => local.Local.Name,
            IParameterReferenceOperation parameter => parameter.Parameter.Name,
            IFieldReferenceOperation field => field.Field.Name,
            IPropertyReferenceOperation property => property.Property.Name,
            IInstanceReferenceOperation => "this",
            _ => null,
        };
    }

    static string Display(ITypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    // Consumer code the runtime is handed may call back into anything it holds.
    bool Foreign(ITypeSymbol? type) =>
        type is INamedTypeSymbol named
        && !Symbols.InRuntime(named)
        && Sees(named.ContainingAssembly);

    // Code built without the runtime reaches a world only by calling back into a delegate, an interface or an override.
    string? CallsBack(
        IOperation? receiver,
        IOperation[] handed,
        IReadOnlyDictionary<CaptureId, IOperation> captures
    )
    {
        if (receiver is not null && Overrides(receiver.Type) && Route(receiver.Type) is { } held)
            return Through(Operand(receiver), held);
        foreach (var argument in handed)
        {
            if (argument.Parent is not IArgumentOperation { Parameter: { } parameter })
                continue;
            var passed = Unconverted(argument);
            var called = Implementable(parameter.OriginalDefinition.Type);
            if (
                (called ? Foreign(passed.Type) : Overrides(passed.Type))
                && Route(passed.Type) is { } route
            )
                return Through(Operand(passed), route);
            if (called && Unknown(passed, captures))
                return "any implementation of what it is handed may reach a world";
        }
        return null;
    }

    static bool Implementable(ITypeSymbol type) =>
        type.TypeKind == TypeKind.Interface
        || type is ITypeParameterSymbol parameter && parameter.ConstraintTypes.Any(Implementable);

    // What library code makes from inputs that cannot call back cannot either.
    bool Harmless(IOperation? value, IReadOnlyDictionary<CaptureId, IOperation> captures) =>
        value is not null
        && Resolved(Unconverted(value), captures)
            is IInvocationOperation { Type.TypeKind: TypeKind.Interface } made
        && !Unknown(made, captures);

    static IOperation Resolved(
        IOperation value,
        IReadOnlyDictionary<CaptureId, IOperation> captures
    )
    {
        while (
            value is IFlowCaptureReferenceOperation reference
            && captures.TryGetValue(reference.Id, out var captured)
        )
            value = Unconverted(captured);
        return value;
    }

    bool Unknown(IOperation value, IReadOnlyDictionary<CaptureId, IOperation> captures)
    {
        value = Resolved(value, captures);
        if (value.Type is not { TypeKind: TypeKind.Interface })
            return false;
        return value switch
        {
            IInvocationOperation { TargetMethod: var method } call => Sees(
                method.ContainingAssembly
            )
                || method.MethodKind == MethodKind.DelegateInvoke
                || call.Instance is { } instance && Unknown(Unconverted(instance), captures)
                || call.Arguments.Any(a =>
                    Unconverted(a.Value) is var input
                    && (
                        input.Type is { TypeKind: TypeKind.Delegate }
                        || Foreign(input.Type) && Route(input.Type) is not null
                        || Unknown(input, captures)
                    )
                ),
            IPropertyReferenceOperation { Instance: var owner, Property: var property } => Sees(
                property.ContainingAssembly
            )
                || owner is not null && Unknown(Unconverted(owner), captures),
            _ => true,
        };
    }

    bool Overrides(ITypeSymbol? type)
    {
        for (
            var current = type;
            current is not null && Foreign(current);
            current = current.BaseType
        )
        {
            foreach (var member in current.GetMembers())
            {
                if (
                    member.IsOverride
                    && Root(member)
                        is { ContainingType.SpecialType: not SpecialType.System_Object } root
                    && !Sees(root.ContainingAssembly)
                )
                    return true;
            }
        }
        return false;
    }

    public bool Sees(IAssemblySymbol? assembly) =>
        assembly is not null
        && sees.GetOrAdd(
            assembly,
            static a =>
                Symbols.IsRuntime(a)
                || a.Modules.Any(m => m.ReferencedAssemblySymbols.Any(Symbols.IsRuntime))
        );

    // A property read is a read: a getter that changed structure would break every caller, not only a borrow.
    bool Trivial(IMethodSymbol method, IOperation[] arguments) =>
        (
            method.MethodKind == MethodKind.PropertyGet
            && !(
                method.AssociatedSymbol is IPropertySymbol { IsIndexer: true }
                && arguments.Any(a => Route(a.Type) is not null)
            )
        )
        || ValueFlow.IsAuto(method)
        || Synthesized(method);

    static bool Synthesized(IMethodSymbol method) =>
        method is { MethodKind: MethodKind.Ordinary, ContainingType.IsRecord: true }
        && (method.IsImplicitlyDeclared || Symbols.Has(method, Symbols.CompilerGenerated));

    string? Captures(IMethodSymbol local) => captures.GetOrAdd(local, Closure);

    string? Closure(IMethodSymbol local)
    {
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { local };
        var pending = new Queue<(IMethodSymbol Function, string Via)>([(local, "")]);
        while (pending.Count > 0)
        {
            var (function, via) = pending.Dequeue();
            foreach (var reference in function.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax() is not LocalFunctionStatementSyntax syntax)
                    continue;
                var model = compilation.GetSemanticModel(syntax.SyntaxTree);
                if (model.AnalyzeDataFlow(syntax) is { Succeeded: true } flow)
                {
                    foreach (var captured in flow.CapturedInside)
                    {
                        if (
                            Route(
                                captured switch
                                {
                                    ILocalSymbol variable => variable.Type,
                                    IParameterSymbol parameter => parameter.Type,
                                    _ => null,
                                }
                            ) is
                            { } route
                        )
                            return via + captured.Name + " → " + route;
                    }
                }
                foreach (var operation in model.GetOperation(syntax)?.Descendants() ?? [])
                {
                    if (
                        operation switch
                        {
                            IInvocationOperation invocation => invocation.TargetMethod,
                            IMethodReferenceOperation named => named.Method,
                            _ => null,
                        }
                            is { MethodKind: MethodKind.LocalFunction } next
                        && seen.Add(next.OriginalDefinition)
                    )
                        pending.Enqueue((next.OriginalDefinition, via + next.Name + " → "));
                }
            }
        }
        return null;
    }

    /// <summary>How a value of <paramref name="type"/> may reach a world, as a chain of the members it is held through; null when it
    /// cannot.</summary>
    public string? Route(ITypeSymbol? type)
    {
        if (type is null)
            return null;
        return holds.TryGetValue(type, out var found)
            ? found
            : holds.GetOrAdd(type, Search(type, new(SymbolEqualityComparer.Default)));
    }

    string? StaticRoute(INamedTypeSymbol? type)
    {
        if (type is null || !Sees(type.ContainingAssembly))
            return null;
        if (statics.TryGetValue(type, out var found))
            return found;
        return statics.GetOrAdd(
            type,
            Members(type, false)
                .Select(held =>
                    Search(held.Type, new(SymbolEqualityComparer.Default)) is { } route
                        ? Hop(type, held.Name, route)
                        : null
                )
                .FirstOrDefault(route => route is not null)
        );
    }

    // Members come from the definition, its type parameters standing for arguments already searched, so no search expands for ever.
    string? Search(ITypeSymbol type, HashSet<ITypeSymbol> seen, bool inside = false)
    {
        if ((!inside || !Generic(type)) && holds.TryGetValue(type, out var known))
            return known;
        switch (type)
        {
            case IArrayTypeSymbol array:
                return Search(array.ElementType, seen, inside);
            case ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } when inside:
                return null;
            case ITypeParameterSymbol parameter:
                return seen.Add(parameter)
                    ? parameter
                        .ConstraintTypes.Select(c => Search(c, seen, inside))
                        .FirstOrDefault(route => route is not null)
                    : null;
            case INamedTypeSymbol { TypeKind: TypeKind.Delegate } handler:
                return Display(handler) + ", a delegate that may call anything";
            case INamedTypeSymbol named:
                if (Symbols.Implements(named, Symbols.EntityView))
                    return Display(named);
                for (var outer = named; outer is not null; outer = outer.ContainingType)
                {
                    foreach (var argument in outer.TypeArguments)
                    {
                        if (Search(argument, seen, inside) is { } inner)
                            return inner;
                    }
                }
                if (!seen.Add(named.OriginalDefinition))
                    return null;
                if (Symbols.InRuntime(named))
                    return Exposes(named.OriginalDefinition, seen) ? Display(named) : null;
                if (!Sees(named.ContainingAssembly))
                    return null;
                if (Open(named) is { } open)
                    return open;
                foreach (var held in Members(named.OriginalDefinition, true))
                {
                    if (Search(held.Type, seen, inside: true) is { } route)
                        return Hop(named, held.Name, route);
                }
                return null;
            default:
                return null;
        }
    }

    static bool Generic(ITypeSymbol type)
    {
        for (var outer = type; outer is not null; outer = outer.ContainingType)
        {
            if (outer is not INamedTypeSymbol { TypeArguments.IsEmpty: true })
                return true;
        }
        return false;
    }

    static string Hop(INamedTypeSymbol type, string member, string route) =>
        Display(type) + "." + member + " → " + route;

    // A subclass runs in place of the type's own code only where it overrides, and a virtual rooted outside runtime-built code stays there.
    string? Open(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Interface)
            return Display(type) + ", an interface whose implementations may hold one";
        if (type.TypeKind != TypeKind.Class || type.IsSealed || type.IsStatic)
            return null;
        var closed = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        for (
            INamedTypeSymbol? current = Complete(type);
            current is not null;
            current = current.BaseType
        )
        {
            foreach (var member in current.GetMembers())
            {
                if (
                    member.IsStatic
                    || member
                        is not (
                            IMethodSymbol { MethodKind: MethodKind.Ordinary }
                            or IPropertySymbol
                            or IEventSymbol
                        )
                    || closed.Contains(member.OriginalDefinition)
                    || current.IsRecord
                        && (
                            member.IsImplicitlyDeclared
                            || Symbols.Has(member, Symbols.CompilerGenerated)
                        )
                )
                    continue;
                if (member.IsSealed)
                {
                    for (var over = Overridden(member); over is not null; over = Overridden(over))
                        closed.Add(over.OriginalDefinition);
                    continue;
                }
                if (
                    (member.IsVirtual || member.IsAbstract || member.IsOverride)
                    && Sees(Root(member).ContainingAssembly)
                )
                    return Display(type)
                        + ", whose '"
                        + member.Name
                        + "' a subclass may override to reach one";
            }
        }
        return null;
    }

    // A runtime type is reached only through its public members, whose declared effects the build verifies.
    bool Exposes(INamedTypeSymbol type, HashSet<ITypeSymbol> seen)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
                    continue;
                var reaches = member switch
                {
                    IMethodSymbol method => (Effects.Declared(method) & Effects.Moves) is > 0
                        || (
                            method.MethodKind == MethodKind.Ordinary
                            && (
                                Search(method.ReturnType, seen, inside: true) is not null
                                || method.Parameters.Any(p =>
                                    p.RefKind is RefKind.Out or RefKind.Ref
                                    && Search(p.Type, seen, inside: true) is not null
                                )
                            )
                        ),
                    IFieldSymbol field => Search(field.Type, seen, inside: true) is not null,
                    IPropertySymbol property => Search(property.Type, seen, inside: true)
                        is not null,
                    _ => false,
                };
                if (reaches)
                    return true;
            }
        }
        return false;
    }

    // A referenced assembly is imported with its public and protected members only, so a type's private fields are read from a full import.
    INamedTypeSymbol Complete(INamedTypeSymbol type)
    {
        if (
            !type.DeclaringSyntaxReferences.IsEmpty
            || type.ContainingAssembly is not { } assembly
            || compilation.GetMetadataReference(assembly) is not { } reference
        )
            return type;
        if (
            everything.Value.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol full
            || full.GetTypeByMetadataName(Symbols.MetadataName(type.OriginalDefinition))
                is not { } found
        )
            return type;
        return
            !type.IsGenericType
            || type.IsUnboundGenericType
            || type.ContainingType is { IsGenericType: true }
            ? found
            : found.Construct([.. type.TypeArguments]);
    }

    // Each base is completed on its own, since a source type's metadata bases are imported without their private fields.
    IEnumerable<(string Name, ITypeSymbol Type)> Members(INamedTypeSymbol type, bool instance)
    {
        for (
            INamedTypeSymbol? current = Complete(type);
            current is not null;
            current = current.BaseType is { } next ? Complete(next) : null
        )
        {
            foreach (var member in current.GetMembers())
            {
                if (member.IsStatic == instance)
                    continue;
                switch (member)
                {
                    case IFieldSymbol field:
                        yield return (Source(field), field.Type);
                        break;
                    case IPropertySymbol property:
                        yield return (property.Name, property.Type);
                        break;
                    case IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                        when instance && Primary(constructor):
                        foreach (var parameter in constructor.Parameters)
                            yield return (parameter.Name, parameter.Type);
                        break;
                }
            }
        }
    }

    static string Source(IFieldSymbol field) =>
        field.AssociatedSymbol?.Name
        ?? (
            field.Name.StartsWith("<") && field.Name.IndexOf('>') is > 1 and var end
                ? field.Name.Substring(1, end - 1)
                : field.Name
        );

    // A primary constructor's parameters may be captured without a field in source; any other constructor stores only into members.
    static bool Primary(IMethodSymbol constructor) =>
        constructor.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax);
}
