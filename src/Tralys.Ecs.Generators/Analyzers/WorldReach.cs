using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

readonly record struct Move(int Storage, string Label);

sealed class WorldReach(Compilation compilation)
{
    readonly Dictionary<ITypeSymbol, bool> holds = new(SymbolEqualityComparer.Default);
    readonly Dictionary<ITypeSymbol, bool> statics = new(SymbolEqualityComparer.Default);
    readonly ConcurrentDictionary<IAssemblySymbol, bool> sees = new(SymbolEqualityComparer.Default);
    readonly ConcurrentDictionary<IMethodSymbol, bool> captures = new(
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
            return new Move(Effects.Moves, EffectGraph.Name(invoke));
        if (operation is IFunctionPointerInvocationOperation pointer)
            return new Move(Effects.Moves, pointer.Target.Syntax.ToString());
        var move = default(Move);
        foreach (var callee in EffectGraph.Callees(operation))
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
        arguments = [.. arguments.Where(a => !Empty(a))];
        if (arguments.Any(a => a.Type is { TypeKind: TypeKind.Delegate }))
            return new Move(Effects.Moves, label);
        if (Effects.Declared(method) is { } declared)
            return new Move(declared & Effects.Moves, label);
        var reaches = Symbols.InRuntime(method)
            ? method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor
                && (Foreign(instance?.Type) || arguments.Any(a => Foreign(a.Type)))
                && Reaches(method, instance, arguments)
            : !Trivial(method, arguments)
                && (
                    Dispatched(method, instance)
                    || (Sees(method.ContainingAssembly) && Reaches(method, instance, arguments))
                );
        return reaches ? new Move(Effects.Moves, label) : default;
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

    bool Dispatched(IMethodSymbol method, IOperation? instance)
    {
        if (!(method.IsAbstract || method.IsVirtual || method.IsOverride) || method.IsSealed)
            return false;
        // An interface is implemented anywhere; a class virtual rooted outside code built on the runtime is taken to stay outside it.
        if (
            method.ContainingType.TypeKind != TypeKind.Interface
            && !Sees(Root(method).ContainingAssembly)
        )
            return false;
        if (method.IsStatic)
            return true;
        return instance?.Type
                is not (
                    INamedTypeSymbol { IsValueType: true }
                    or INamedTypeSymbol { IsSealed: true }
                )
            && instance is not IInstanceReferenceOperation { Syntax: BaseExpressionSyntax };
    }

    static IMethodSymbol Root(IMethodSymbol method)
    {
        var root = method.OriginalDefinition;
        while (root.OverriddenMethod is { } overridden)
            root = overridden.OriginalDefinition;
        return root;
    }

    bool Reaches(IMethodSymbol method, IOperation? instance, IOperation[] arguments)
    {
        if (
            !method.IsStatic
            && method.MethodKind != MethodKind.Constructor
            && (
                Holds(instance?.Type)
                || Holds(method.ContainingType)
                || (method.MethodKind == MethodKind.LocalFunction && Captures(method))
            )
        )
            return true;
        return HoldsStatic(method.ContainingType) || arguments.Any(a => Holds(a.Type));
    }

    // Consumer code the runtime is handed may call back into anything it holds.
    bool Foreign(ITypeSymbol? type) =>
        type is INamedTypeSymbol named
        && !Symbols.InRuntime(named)
        && Sees(named.ContainingAssembly);

    // Code built without the runtime can reach a world only by calling back through a delegate it is handed.
    bool Sees(IAssemblySymbol? assembly) =>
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
                && arguments.Any(a => Holds(a.Type))
            )
        )
        || (
            method.AssociatedSymbol
                is IPropertySymbol
                {
                    IsAbstract: false,
                    IsVirtual: false,
                    IsOverride: false,
                    IsExtern: false,
                    IsPartialDefinition: false,
                    PartialImplementationPart: null,
                }
            && method.ContainingType.TypeKind != TypeKind.Interface
            && (
                method.IsImplicitlyDeclared
                || (
                    method.DeclaringSyntaxReferences.Length == 1
                    && method.DeclaringSyntaxReferences[0].GetSyntax()
                        is AccessorDeclarationSyntax { Body: null, ExpressionBody: null }
                )
            )
        );

    bool Captures(IMethodSymbol local) =>
        captures.GetOrAdd(
            local,
            l =>
                l.DeclaringSyntaxReferences.Any(reference =>
                    reference.GetSyntax() is LocalFunctionStatementSyntax syntax
                    && compilation.GetSemanticModel(syntax.SyntaxTree).AnalyzeDataFlow(syntax)
                        is { Succeeded: true } flow
                    && flow.CapturedInside.Any(captured =>
                        Holds(
                            captured switch
                            {
                                ILocalSymbol variable => variable.Type,
                                IParameterSymbol parameter => parameter.Type,
                                _ => null,
                            }
                        )
                    )
                )
        );

    public bool Holds(ITypeSymbol? type)
    {
        if (type is null)
            return false;
        lock (holds)
        {
            if (!holds.TryGetValue(type, out var found))
                holds[type] = found = Search(type, new(SymbolEqualityComparer.Default));
            return found;
        }
    }

    bool HoldsStatic(INamedTypeSymbol? type)
    {
        if (type is null || !Sees(type.ContainingAssembly))
            return false;
        lock (holds)
        {
            if (!statics.TryGetValue(type, out var found))
                statics[type] = found = Members(type, false)
                    .Any(held => Search(held, new(SymbolEqualityComparer.Default)));
            return found;
        }
    }

    // A type seen again is already being followed; only whole searches are remembered, since one cut off by a cycle reads false.
    bool Search(ITypeSymbol type, HashSet<ITypeSymbol> seen)
    {
        if (holds.TryGetValue(type, out var known))
            return known;
        if (!seen.Add(type))
            return false;
        return type switch
        {
            IArrayTypeSymbol array => Search(array.ElementType, seen),
            ITypeParameterSymbol parameter => parameter.ConstraintTypes.Any(c => Search(c, seen)),
            INamedTypeSymbol { TypeKind: TypeKind.Delegate } => true,
            INamedTypeSymbol named => Symbols.Implements(named, Symbols.EntityView)
                || named.TypeArguments.Any(argument => Search(argument, seen))
                || (
                    Symbols.InRuntime(named)
                        ? Exposes(named, seen)
                        : Sees(named.ContainingAssembly)
                            && (Open(named) || Members(named, true).Any(held => Search(held, seen)))
                ),
            _ => false,
        };
    }

    static bool Open(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Interface
        || (type.TypeKind == TypeKind.Class && !type.IsSealed && !type.IsStatic);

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
                                Search(method.ReturnType, seen)
                                || method.Parameters.Any(p =>
                                    p.RefKind is RefKind.Out or RefKind.Ref && Search(p.Type, seen)
                                )
                            )
                        ),
                    IFieldSymbol field => Search(field.Type, seen),
                    IPropertySymbol property => Search(property.Type, seen),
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
        return
            everything.Value.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol full
            && full.GetTypeByMetadataName(Symbols.MetadataName(type.OriginalDefinition))
                is { } found
            ? found
            : type;
    }

    IEnumerable<ITypeSymbol> Members(INamedTypeSymbol type, bool instance)
    {
        for (
            INamedTypeSymbol? current = Complete(type);
            current is not null;
            current = current.BaseType
        )
        {
            foreach (var member in current.GetMembers())
            {
                if (member.IsStatic == instance)
                    continue;
                switch (member)
                {
                    case IFieldSymbol field:
                        yield return field.Type;
                        break;
                    case IPropertySymbol property:
                        yield return property.Type;
                        break;
                    case IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                        when instance && Primary(constructor):
                        foreach (var parameter in constructor.Parameters)
                            yield return parameter.Type;
                        break;
                }
            }
        }
    }

    // A primary constructor's parameters may be captured without a field in source; any other constructor stores only into members.
    static bool Primary(IMethodSymbol constructor) =>
        constructor.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax);
}
