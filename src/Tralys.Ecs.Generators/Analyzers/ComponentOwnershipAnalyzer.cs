using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Tralys.Ecs.Generators.Analyzers;

/// <summary>A component, tag, rows or relation type with an owner is written only by that owner: no other type in its compilation calls
/// a write, holds a writable handle in a field or walks it by <c>ref</c> in a query, and no referencing compilation writes it at all. A
/// type that names its authorities, or whose assembly does, is written only in those assemblies. <c>[Owns&lt;Entity&gt;]</c> owns the
/// writes that name no type. A plain <c>ref</c> parameter is not a write: whoever passes one obtained it through a write this checks.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ComponentOwnershipAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [
            Diagnostics.WrittenOutsideOwner,
            Diagnostics.SecondOwner,
            Diagnostics.UnauthorizedOwner,
            Diagnostics.UnnamedWrite,
            Diagnostics.UncheckedWriteMark,
        ];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(
            GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics
        );
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (Symbols.IsRuntime(start.Compilation.Assembly))
                return;
            var ownership = Ownership.Of(start.Compilation);
            start.RegisterSymbolAction(
                symbol => CheckOwner(symbol, ownership),
                SymbolKind.NamedType
            );
            start.RegisterSymbolAction(
                CheckWriteMark,
                SymbolKind.NamedType,
                SymbolKind.Method,
                SymbolKind.Property
            );
            start.RegisterSymbolAction(CheckInheritedMarks, SymbolKind.NamedType);
            start.RegisterOperationAction(CheckLambdaMark, OperationKind.AnonymousFunction);
            if (!ownership.Applies)
                return;
            start.RegisterOperationAction(
                operation => CheckCall(operation, ownership),
                OperationKind.Invocation,
                OperationKind.MethodReference,
                OperationKind.PropertyReference,
                OperationKind.ObjectCreation,
                OperationKind.CollectionExpression
            );
            start.RegisterOperationAction(
                CheckConstructedThrough,
                OperationKind.Invocation,
                OperationKind.MethodReference,
                OperationKind.PropertyReference,
                OperationKind.FieldReference,
                OperationKind.EventReference,
                OperationKind.ObjectCreation
            );
            start.RegisterSymbolAction(CheckInheritedBindings, SymbolKind.NamedType);
            start.RegisterSymbolAction(
                symbol => CheckSignature(symbol, ownership),
                SymbolKind.Method,
                SymbolKind.Field
            );
            start.RegisterOperationAction(
                operation => CheckNested(operation, ownership),
                OperationKind.LocalFunction,
                OperationKind.AnonymousFunction
            );
        });
    }

    static void CheckOwner(SymbolAnalysisContext context, Ownership ownership)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        foreach (var attribute in type.GetAttributes())
        {
            if (
                !Symbols.IsAttribute(attribute, Symbols.Owns)
                || attribute.AttributeClass?.TypeArguments.FirstOrDefault()
                    is not INamedTypeSymbol owned
            )
                continue;
            var location =
                attribute
                    .ApplicationSyntaxReference?.GetSyntax(context.CancellationToken)
                    .GetLocation()
                ?? type.Locations.FirstOrDefault()
                ?? Location.None;
            if (ownership.Refusal(owned) is { } refusal)
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.UnauthorizedOwner,
                        location,
                        type.Name,
                        Symbols.Name(owned),
                        refusal
                    )
                );
                continue;
            }
            foreach (var other in ownership.OwnersOf(owned))
            {
                if (!SymbolEqualityComparer.Default.Equals(other, type.OriginalDefinition))
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            Diagnostics.SecondOwner,
                            location,
                            type.Name,
                            other.Name,
                            Symbols.Name(owned)
                        )
                    );
            }
        }
    }

    static void CheckWriteMark(SymbolAnalysisContext context)
    {
        var symbol = context.Symbol;
        if (context.IsGeneratedCode || Symbols.Attribute(symbol, Symbols.Writes) is not { } mark)
            return;
        if (UncheckedBecause(symbol) is not { } reason)
            return;
        context.ReportDiagnostic(
            Diagnostic.Create(
                Diagnostics.UncheckedWriteMark,
                mark.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                    ?? symbol.Locations.FirstOrDefault()
                    ?? Location.None,
                symbol.Name,
                reason
            )
        );
    }

    static void CheckLambdaMark(OperationAnalysisContext context)
    {
        var lambda = ((IAnonymousFunctionOperation)context.Operation).Symbol;
        if (Symbols.Attribute(lambda, Symbols.Writes) is { } mark)
            context.ReportDiagnostic(
                Diagnostic.Create(
                    Diagnostics.UncheckedWriteMark,
                    mark.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken)
                        .GetLocation()
                        ?? context.Operation.Syntax.GetLocation(),
                    "lambda",
                    "a call through a delegate is not checked"
                )
            );
    }

    static readonly ImmutableHashSet<string> CalledImplicitly =
    [
        "GetEnumerator",
        "GetAsyncEnumerator",
        "MoveNext",
        "MoveNextAsync",
        "Current",
        "Dispose",
        "DisposeAsync",
        "Deconstruct",
        "GetAwaiter",
        "GetResult",
    ];

    static string? UncheckedBecause(ISymbol symbol)
    {
        if (symbol is INamedTypeSymbol type)
            return type switch
            {
                { IsStatic: true } => "a static class is never constructed",
                { TypeKind: not TypeKind.Class } => "a default value is never constructed",
                { IsSealed: false } => "a subclass is constructed without it",
                _ => null,
            };
        if (symbol.IsOverride || symbol.IsVirtual || symbol.IsAbstract)
            return "a call through the member it overrides or a base is not checked";
        if (
            symbol is IMethodSymbol
            {
                MethodKind: MethodKind.UserDefinedOperator
                    or MethodKind.Conversion
                    or MethodKind.Destructor
            }
        )
            return "an operator, conversion or finalizer runs where no call is checked";
        if (
            CalledImplicitly.Contains(symbol.Name)
            || symbol is IMethodSymbol { AssociatedSymbol: not null }
        )
            return "the language can call it implicitly, where no check runs";
        if (symbol is IMethodSymbol method && RunByGeneratedCode(method))
            return "generated code runs it, where no check runs";
        if (Implements(symbol))
            return "a call through the interface it implements is not checked";
        return null;
    }

    static bool RunByGeneratedCode(IMethodSymbol method) =>
        Symbols.Has(method, Symbols.Query)
        || Symbols.Has(method, Symbols.Collect)
        || method
            .ContainingType.GetMembers()
            .Any(member =>
                Symbols.Attribute(member, Symbols.Collect) is { } collect
                && Symbols.Named<string?>(collect, Symbols.Member.Act, null) == method.Name
            );

    static void CheckInheritedMarks(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (context.IsGeneratedCode || type.TypeKind == TypeKind.Interface)
            return;
        foreach (var contract in type.AllInterfaces)
        {
            foreach (var required in contract.GetMembers())
            {
                if (
                    required is IMethodSymbol { AssociatedSymbol: not null }
                    || type.FindImplementationForInterfaceMember(required) is not { } implementation
                    || SymbolEqualityComparer.Default.Equals(
                        implementation.ContainingType.OriginalDefinition,
                        type.OriginalDefinition
                    )
                    || Symbols.Attribute(implementation, Symbols.Writes) is null
                    || UncheckedBecause(implementation.OriginalDefinition) is not null
                )
                    continue;
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        Diagnostics.UncheckedWriteMark,
                        type.Locations.FirstOrDefault() ?? Location.None,
                        implementation.ContainingType.Name + "." + implementation.Name,
                        $"'{type.Name}' implements '{contract.Name}.{required.Name}' with it, and a call through the interface is not checked"
                    )
                );
            }
        }
    }

    static bool Implements(ISymbol member)
    {
        if (
            member
            is IMethodSymbol { ExplicitInterfaceImplementations.Length: > 0 }
                or IPropertySymbol { ExplicitInterfaceImplementations.Length: > 0 }
        )
            return true;
        var type = member.ContainingType;
        foreach (var contract in type.AllInterfaces)
        {
            foreach (var required in contract.GetMembers())
            {
                if (
                    SymbolEqualityComparer.Default.Equals(
                        type.FindImplementationForInterfaceMember(required),
                        member
                    )
                )
                    return true;
            }
        }
        return false;
    }

    static void CheckCall(OperationAnalysisContext context, Ownership ownership)
    {
        if (context.Operation is ICollectionExpressionOperation collection)
        {
            foreach (var (implied, at) in Implied(collection))
                CheckCall(context, ownership, implied, at);
            return;
        }
        ISymbol? member = context.Operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IMethodReferenceOperation reference => reference.Method,
            IPropertyReferenceOperation property => property.Property,
            IObjectCreationOperation { Type: INamedTypeSymbol created } => created,
            _ => null,
        };
        if (member is not null)
            CheckCall(context, ownership, member, context.Operation.Syntax);
    }

    static IEnumerable<(ISymbol Member, SyntaxNode At)> Implied(
        ICollectionExpressionOperation collection
    )
    {
        if (collection.ConstructMethod is not { } construct)
            yield break;
        if (construct.MethodKind != MethodKind.Constructor)
        {
            yield return (construct, collection.Syntax);
            yield break;
        }
        yield return (construct.ContainingType, collection.Syntax);
        if (
            collection.Type is not { } type
            || collection.SemanticModel is not { } model
            || !model
                .LookupSymbols(
                    collection.Syntax.SpanStart,
                    type,
                    "Add",
                    includeReducedExtensionMethods: true
                )
                .Any(add =>
                    add is IMethodSymbol method
                    && Symbols.Attribute(
                        (method.ReducedFrom ?? method).OriginalDefinition,
                        Symbols.Writes
                    )
                        is not null
                )
        )
            yield break;
        foreach (var element in collection.Elements)
        {
            if (Added(model, type, collection.Syntax.SpanStart, element) is { } add)
                yield return (add, element.Syntax);
        }
    }

    static IMethodSymbol? Added(
        SemanticModel model,
        ITypeSymbol collection,
        int position,
        IOperation element
    )
    {
        var item = element is ISpreadOperation spread
            ? spread.ElementType is { } type
                ? SyntaxFactory.DefaultExpression(Name(type))
                : null
            : EffectGraph.Unwrap(element).Syntax as ExpressionSyntax;
        if (item is null)
            return null;
        var call = SyntaxFactory.InvocationExpression(
            SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.ParenthesizedExpression(
                    SyntaxFactory.DefaultExpression(Name(collection))
                ),
                SyntaxFactory.IdentifierName("Add")
            ),
            SyntaxFactory.ArgumentList(
                SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(item))
            )
        );
        return model
                .GetSpeculativeSymbolInfo(position, call, SpeculativeBindingOption.BindAsExpression)
                .Symbol as IMethodSymbol;
    }

    static TypeSyntax Name(ITypeSymbol type) =>
        SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

    static void CheckCall(
        OperationAnalysisContext context,
        Ownership ownership,
        ISymbol member,
        SyntaxNode at
    )
    {
        var method = member as IMethodSymbol;
        var definition = method is not null
            ? (method.ReducedFrom ?? method).OriginalDefinition
            : member.OriginalDefinition;
        if (Symbols.Attribute(definition, Symbols.Writes) is not { } writes)
            return;
        if (FromEcsGenerator(at.SyntaxTree))
            return;
        var delegated = Delegated(
            Enclosing(context.Operation) ?? context.ContainingSymbol,
            ownership
        );
        var container = member as INamedTypeSymbol ?? member.ContainingType;
        var lifetime = IsLifetime(writes);
        foreach (var written in Written(writes, method, container, ownership))
        {
            if (
                delegated.Any(d =>
                    SymbolEqualityComparer.Default.Equals(d.Type, written)
                    && (d.Lifetime || !lifetime || written is not ITypeParameterSymbol)
                )
            )
                continue;
            Check(
                context.ReportDiagnostic,
                at.GetLocation(),
                Writer(context.ContainingSymbol),
                written,
                ownership
            );
        }
    }

    static void CheckConstructedThrough(OperationAnalysisContext context)
    {
        if (!Binds(context.Operation))
            return;
        IEnumerable<(ITypeParameterSymbol, ITypeSymbol)> bindings = context.Operation switch
        {
            IInvocationOperation invocation => Bindings(invocation.TargetMethod),
            IMethodReferenceOperation reference => Bindings(reference.Method),
            IMemberReferenceOperation reference => Bindings(reference.Member.ContainingType),
            IObjectCreationOperation { Type: { } created } => Bindings(created),
            _ => [],
        };
        ReportConstructed(
            context.ReportDiagnostic,
            context.Operation.Syntax.GetLocation(),
            bindings
        );
    }

    static void CheckInheritedBindings(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        var inherited = type.BaseType is { } baseType
            ? type.Interfaces.Prepend(baseType)
            : type.Interfaces;
        ReportConstructed(
            context.ReportDiagnostic,
            type.Locations.FirstOrDefault() ?? Location.None,
            inherited.SelectMany(Bindings)
        );
    }

    static void ReportConstructed(
        Action<Diagnostic> report,
        Location location,
        IEnumerable<(ITypeParameterSymbol Parameter, ITypeSymbol Argument)> bindings
    )
    {
        var reported = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var (parameter, argument) in bindings)
        {
            if (
                parameter.HasConstructorConstraint
                && Symbols.Attribute(argument, Symbols.Writes) is not null
                && reported.Add(argument)
            )
                report(
                    Diagnostic.Create(
                        Diagnostics.UncheckedWriteMark,
                        location,
                        argument.Name,
                        "a new() constraint constructs it where no check runs"
                    )
                );
        }
    }

    // Most operations name no generic member, so their empty bindings are never listed.
    static bool Binds(IOperation operation) =>
        operation switch
        {
            IInvocationOperation invocation => Binds(invocation.TargetMethod),
            IMethodReferenceOperation reference => Binds(reference.Method),
            IMemberReferenceOperation reference => Binds(reference.Member.ContainingType),
            IObjectCreationOperation { Type: { } created } => Binds(created),
            _ => false,
        };

    static bool Binds(IMethodSymbol method) =>
        !(method.ReducedFrom ?? method).TypeParameters.IsEmpty || Binds(method.ContainingType);

    static bool Binds(ITypeSymbol? type) =>
        type switch
        {
            IArrayTypeSymbol array => Binds(array.ElementType),
            INamedTypeSymbol named => !named.TypeParameters.IsEmpty || Binds(named.ContainingType),
            _ => false,
        };

    static IEnumerable<(ITypeParameterSymbol, ITypeSymbol)> Bindings(IMethodSymbol method)
    {
        var full = method.ReducedFrom is null
            ? method
            : method.GetConstructedReducedFrom() ?? method;
        return Bindings(full.TypeParameters, full.TypeArguments)
            .Concat(Bindings(full.ContainingType));
    }

    static IEnumerable<(ITypeParameterSymbol, ITypeSymbol)> Bindings(ITypeSymbol? type) =>
        type switch
        {
            IArrayTypeSymbol array => Bindings(array.ElementType),
            INamedTypeSymbol named => Bindings(named.TypeParameters, named.TypeArguments)
                .Concat(Bindings(named.ContainingType)),
            _ => [],
        };

    static IEnumerable<(ITypeParameterSymbol, ITypeSymbol)> Bindings(
        ImmutableArray<ITypeParameterSymbol> parameters,
        ImmutableArray<ITypeSymbol> arguments
    ) =>
        parameters
            .Zip(arguments, (parameter, argument) => (parameter, argument))
            .SelectMany(pair => Bindings(pair.argument).Prepend(pair));

    static bool IsLifetime(AttributeData writes) =>
        writes.NamedArguments.Any(a => a is { Key: "Lifetime", Value.Value: true });

    // The analysis reports the outer member as an operation's container, not the lambda or local function around it.
    static ISymbol? Enclosing(IOperation operation)
    {
        for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is ILocalFunctionOperation local)
                return local.Symbol;
            if (parent is IAnonymousFunctionOperation lambda)
                return lambda.Symbol;
        }
        return null;
    }

    static ImmutableArray<(ITypeSymbol Type, bool Lifetime)> Delegated(
        ISymbol containing,
        Ownership ownership
    )
    {
        var delegated = ImmutableArray.CreateBuilder<(ITypeSymbol, bool)>();
        var symbol = containing;
        for (; ; symbol = symbol.ContainingSymbol)
        {
            var member = symbol is IMethodSymbol { AssociatedSymbol: { } associated }
                ? associated
                : symbol;
            if (Symbols.Attribute(member, Symbols.Writes) is { } writes)
            {
                foreach (
                    var written in Written(
                        writes,
                        member as IMethodSymbol,
                        member.ContainingType,
                        ownership
                    )
                )
                    delegated.Add((written, IsLifetime(writes)));
                break;
            }
            if (
                symbol
                is not IMethodSymbol
                {
                    MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction
                }
            )
                break;
        }
        if (
            Member(containing) is { IsStatic: false, ContainingType: { } owner }
            && Symbols.Attribute(owner, Symbols.Writes) is { } constructed
        )
        {
            foreach (var written in Written(constructed, null, owner, ownership))
                delegated.Add((written, IsLifetime(constructed)));
        }
        return delegated.ToImmutable();
    }

    static void CheckSignature(SymbolAnalysisContext context, Ownership ownership)
    {
        if (context.Symbol.IsImplicitlyDeclared || context.IsGeneratedCode)
            return;
        switch (context.Symbol)
        {
            case IMethodSymbol method:
                CheckParameters(context.ReportDiagnostic, method, ownership);
                break;
            case IFieldSymbol field
                when Handle(field.Type) is { } held
                    && !Delegated(field, ownership)
                        .Any(d => SymbolEqualityComparer.Default.Equals(d.Type, held)):
                Check(
                    context.ReportDiagnostic,
                    field.Locations.FirstOrDefault() ?? Location.None,
                    field.ContainingType,
                    held,
                    ownership
                );
                break;
        }
    }

    static void CheckNested(OperationAnalysisContext context, Ownership ownership)
    {
        var method = context.Operation switch
        {
            ILocalFunctionOperation local => local.Symbol,
            IAnonymousFunctionOperation lambda => lambda.Symbol,
            _ => null,
        };
        if (method is not null && !context.IsGeneratedCode)
            CheckParameters(context.ReportDiagnostic, method, ownership);
    }

    static void CheckParameters(
        Action<Diagnostic> report,
        IMethodSymbol method,
        Ownership ownership
    )
    {
        if (!Symbols.Has(method, Symbols.Query) && !Symbols.Has(method, Symbols.Collect))
            return;
        var writer = Writer(method);
        var delegated = Delegated(method, ownership);
        foreach (var parameter in method.Parameters)
        {
            var written =
                parameter.RefKind == RefKind.Ref && Symbols.Facts(parameter.Type) is not null
                    ? parameter.Type
                    : Handle(parameter.Type);
            if (
                written is not null
                && !delegated.Any(d => SymbolEqualityComparer.Default.Equals(d.Type, written))
            )
                Check(
                    report,
                    parameter.Locations.FirstOrDefault()
                        ?? method.Locations.FirstOrDefault()
                        ?? Location.None,
                    writer,
                    written,
                    ownership
                );
        }
    }

    static void Check(
        Action<Diagnostic> report,
        Location location,
        INamedTypeSymbol? writer,
        ITypeSymbol written,
        Ownership ownership
    )
    {
        if (
            written is ITypeParameterSymbol
            || written is INamedTypeSymbol open
                && Ownership.IsOpen(open)
                && !ownership.OwnsEveryInstance(open, writer)
        )
        {
            report(
                Diagnostic.Create(
                    Diagnostics.UnnamedWrite,
                    location,
                    writer?.Name ?? "?",
                    written.ToDisplayString()
                )
            );
            return;
        }
        if (written is INamedTypeSymbol closedOver && Ownership.IsOpen(closedOver))
            return;
        if (ownership.Denial(written, writer) is { } denial)
            report(
                Diagnostic.Create(
                    Diagnostics.WrittenOutsideOwner,
                    location,
                    writer?.Name ?? "?",
                    Symbols.Name(written),
                    denial
                )
            );
    }

    // It writes only what a query, view or bundle declares, and the declaration is checked where it is written.
    static bool FromEcsGenerator(SyntaxTree tree) =>
        tree.FilePath.IndexOf(typeof(EcsGenerator).FullName, StringComparison.Ordinal) >= 0;

    static ISymbol? Member(ISymbol symbol)
    {
        while (
            symbol
                is IMethodSymbol
                {
                    MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction
                }
        )
            symbol = symbol.ContainingSymbol;
        return symbol is IMethodSymbol { AssociatedSymbol: { } associated } ? associated : symbol;
    }

    static INamedTypeSymbol? Writer(ISymbol symbol) =>
        Member(symbol) is INamedTypeSymbol type ? type : Member(symbol)?.ContainingType;

    // A type nobody owns is its declaring assembly's; elsewhere a lifetime call through it protects no body, so it is the entity's.
    static IEnumerable<ITypeSymbol> Written(
        AttributeData writes,
        IMethodSymbol? method,
        INamedTypeSymbol container,
        Ownership? ownership
    )
    {
        var lifetime = IsLifetime(writes);
        foreach (var written in Named(writes, method, container, ownership?.Entity))
            yield return lifetime && ownership?.Entity is { } entity && !ownership.EndsHere(written)
                ? entity
                : written;
    }

    static IEnumerable<ITypeSymbol> Named(
        AttributeData writes,
        IMethodSymbol? method,
        INamedTypeSymbol container,
        ITypeSymbol? entity
    )
    {
        if (writes.ConstructorArguments.FirstOrDefault().Value is ITypeSymbol named)
        {
            yield return named;
            yield break;
        }
        var found = false;
        if (method is not null)
        {
            var full = method.ReducedFrom is null
                ? method
                : method.GetConstructedReducedFrom() ?? method;
            var definition = full.OriginalDefinition;
            var arguments = full.TypeArguments;
            for (var i = 0; i < definition.TypeParameters.Length; i++)
            {
                var parameter = definition.TypeParameters[i];
                if (IsDeclaredParameter(parameter))
                {
                    found = true;
                    yield return arguments[i];
                }
                else if (IsBundleParameter(parameter))
                {
                    found = true;
                    foreach (var part in Parts(arguments[i]))
                        yield return part;
                }
            }
        }
        if (found)
            yield break;
        for (INamedTypeSymbol? type = container; type is not null; type = type.ContainingType)
        {
            var definition = type.OriginalDefinition;
            for (var i = 0; i < definition.TypeParameters.Length; i++)
            {
                if (IsDeclaredParameter(definition.TypeParameters[i]))
                {
                    found = true;
                    yield return type.TypeArguments[i];
                }
            }
        }
        if (!found && entity is not null)
            yield return entity;
    }

    static IEnumerable<ITypeSymbol> Parts(ITypeSymbol bundle)
    {
        if (bundle is ITypeParameterSymbol)
        {
            yield return bundle;
            yield break;
        }
        foreach (var field in bundle.GetMembers().OfType<IFieldSymbol>())
        {
            if (!field.IsStatic && Symbols.Facts(field.Type) is not null)
                yield return field.Type;
        }
    }

    static bool IsDeclaredParameter(ITypeParameterSymbol parameter) =>
        parameter.ConstraintTypes.Any(constraint =>
            Symbols.Is(constraint, Symbols.IDeclared)
            || constraint.AllInterfaces.Any(i => Symbols.Is(i, Symbols.IDeclared))
        );

    static bool IsBundleParameter(ITypeParameterSymbol parameter) =>
        parameter.ConstraintTypes.Any(constraint => Symbols.Is(constraint, Symbols.IBundle));

    static ITypeSymbol? Handle(ITypeSymbol type) =>
        type is not INamedTypeSymbol named ? null
        : Symbols.Is(named, Symbols.ComponentEdit)
        || Symbols.Is(named, Symbols.OptionalRef)
        || Symbols.Is(named, Symbols.RefLookup)
        || Symbols.Is(named, Symbols.TrackedSpan)
        || Symbols.Is(named, Symbols.ColumnEdit)
        || Symbols.Is(named, Symbols.SparseEdit)
            ? named.TypeArguments[0]
        : Symbols.Is(named, Symbols.RowEdit) ? named.TypeArguments[1]
        : null;
}

/// <summary>Who may write what in one compilation: its owners, the types referenced assemblies own, and the authorities they and their
/// shared types name.</summary>
sealed class Ownership
{
    readonly Compilation compilation;
    readonly Lazy<Dictionary<ITypeSymbol, List<INamedTypeSymbol>>> owners;
    readonly Dictionary<string, string> elsewhere;
    readonly Dictionary<IAssemblySymbol, string[]> authorities;
    readonly HashSet<string> shared;

    Ownership(
        Compilation compilation,
        Dictionary<string, string> elsewhere,
        Dictionary<IAssemblySymbol, string[]> authorities,
        HashSet<string> shared
    )
    {
        this.compilation = compilation;
        owners = new(() => Owners(compilation));
        this.elsewhere = elsewhere;
        this.authorities = authorities;
        this.shared = shared;
    }

    // What references declare is read first, so walking every source type for owners waits until a check needs them.
    public bool Applies =>
        elsewhere.Count > 0 || authorities.Count > 0 || shared.Count > 0 || owners.Value.Count > 0;

    static Dictionary<ITypeSymbol, List<INamedTypeSymbol>> Owners(Compilation compilation)
    {
        var owners = new Dictionary<ITypeSymbol, List<INamedTypeSymbol>>(
            SymbolEqualityComparer.Default
        );
        foreach (var type in EffectGraph.Types(compilation.Assembly.GlobalNamespace))
        {
            foreach (var attribute in type.GetAttributes())
            {
                if (
                    Symbols.IsAttribute(attribute, Symbols.Owns)
                    && attribute.AttributeClass?.TypeArguments.FirstOrDefault() is { } owned
                )
                {
                    if (!owners.TryGetValue(owned, out var list))
                        owners[owned] = list = [];
                    list.Add(type.OriginalDefinition);
                }
            }
        }
        return owners;
    }

    public static Ownership Of(Compilation compilation)
    {
        var elsewhere = new Dictionary<string, string>(StringComparer.Ordinal);
        var authorities = new Dictionary<IAssemblySymbol, string[]>(SymbolEqualityComparer.Default);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            foreach (var attribute in assembly.GetAttributes())
            {
                var manifest = Symbols.IsAttribute(attribute, Symbols.OwnershipManifest);
                if (
                    !(manifest || Symbols.IsAttribute(attribute, Symbols.ComponentAuthority))
                    || Names(attribute) is not { } names
                )
                    continue;
                if (!manifest)
                {
                    authorities[assembly] = names;
                    continue;
                }
                foreach (var name in names)
                {
                    if (!elsewhere.ContainsKey(name))
                        elsewhere[name] = assembly.Name;
                }
                foreach (var pair in attribute.NamedArguments)
                {
                    if (pair is { Key: "Shared", Value.Kind: TypedConstantKind.Array })
                        shared.UnionWith(pair.Value.Values.Select(v => v.Value).OfType<string>());
                }
            }
        }
        return new Ownership(compilation, elsewhere, authorities, shared);
    }

    static string[]? Names(AttributeData attribute) =>
        attribute.ConstructorArguments.Length == 1
        && attribute.ConstructorArguments[0].Kind == TypedConstantKind.Array
            ? [.. attribute.ConstructorArguments[0].Values.Select(v => v.Value).OfType<string>()]
            : null;

    // Only a type the manifest lists counts as carrying its own list, so what turns the checks on and what they enforce agree.
    (string[] Names, string Namer)? AuthoritiesOf(ITypeSymbol type)
    {
        if (
            type.ContainingAssembly is not { } assembly
            || SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly)
        )
            return null;
        if (
            type is INamedTypeSymbol { OriginalDefinition: var definition }
            && shared.Contains(Symbols.Name(definition))
            && Symbols.Attribute(definition, Symbols.ComponentAuthority) is { } own
            && Names(own) is { } names
        )
            return (names, "it");
        return authorities.TryGetValue(assembly, out var assigned)
            ? (assigned, $"'{assembly.Name}'")
            : null;
    }

    public ITypeSymbol? Entity => compilation.GetTypeByMetadataName(Symbols.Entity);

    public static bool IsOpen(INamedTypeSymbol type)
    {
        for (
            INamedTypeSymbol? current = type;
            current is not null;
            current = current.ContainingType
        )
        {
            if (
                current.TypeArguments.Any(argument =>
                    argument is ITypeParameterSymbol
                    || argument is INamedTypeSymbol named && IsOpen(named)
                )
            )
                return true;
        }
        return false;
    }

    public bool OwnsEveryInstance(INamedTypeSymbol open, INamedTypeSymbol? writer)
    {
        var definition = open.OriginalDefinition;
        var shape = Unbound(Symbols.Name(definition));
        if (elsewhere.Keys.Any(name => Unbound(name) == shape))
            return false;
        var governed = false;
        if (AuthoritiesOf(definition) is { } authority)
        {
            if (!authority.Names.Contains(compilation.AssemblyName, StringComparer.Ordinal))
                return false;
            governed = true;
        }
        var instances = owners
            .Value.Where(pair =>
                pair.Key is INamedTypeSymbol closed
                && SymbolEqualityComparer.Default.Equals(closed.OriginalDefinition, definition)
            )
            .ToList();
        if (instances.Count == 0)
            return !governed;
        return instances.All(pair => Denial(pair.Key, writer) is null);
    }

    static string Unbound(string name)
    {
        var shape = new StringBuilder(name.Length);
        var depth = 0;
        foreach (var c in name)
        {
            var outside = depth == 0;
            if (c is '<' or '(' or '[')
                depth++;
            else if (c is '>' or ')' or ']')
                depth--;
            if (outside || depth == 0 || c == ',' && depth == 1)
                shape.Append(c);
        }
        return shape.ToString();
    }

    public bool EndsHere(ITypeSymbol type) =>
        type is ITypeParameterSymbol
        || SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly)
        || owners.Value.ContainsKey(type)
        || elsewhere.ContainsKey(Symbols.Name(type))
        || AuthoritiesOf(type) is not null;

    public IEnumerable<INamedTypeSymbol> OwnersOf(ITypeSymbol owned) =>
        owners.Value.TryGetValue(owned, out var list) ? list : [];

    public string? Refusal(ITypeSymbol owned)
    {
        if (Symbols.Is(owned, Symbols.Entity))
            return elsewhere.TryGetValue(Symbols.Name(owned), out var holder)
                ? $"'{holder}' owns it, and every assembly that references it ends bodies through its owners"
                : null;
        if (!Symbols.IsDeclared(owned))
            return "it is not a declared component, tag, rows or relation type";
        if (SymbolEqualityComparer.Default.Equals(owned.ContainingAssembly, compilation.Assembly))
            return null;
        if (AuthoritiesOf(owned) is not { } authority)
            return $"'{owned.ContainingAssembly.Name}' declares it and names no authorities, so only it may own it";
        return authority.Names.Contains(compilation.AssemblyName, StringComparer.Ordinal)
            ? null
            : $"{authority.Namer} names only {Describe(authority.Names)} as its authorities";
    }

    public string? Denial(ITypeSymbol written, INamedTypeSymbol? writer)
    {
        if (owners.Value.TryGetValue(written, out var list))
        {
            for (var type = writer; type is not null; type = type.ContainingType)
            {
                if (list.Contains(type.OriginalDefinition, SymbolEqualityComparer.Default))
                    return null;
            }
            return $"only '{list[0].Name}' writes in this assembly";
        }
        if (elsewhere.TryGetValue(Symbols.Name(written), out var owner))
            return $"'{owner}' owns it; write through its owner";
        if (!Symbols.Is(written, Symbols.Entity) && AuthoritiesOf(written) is { } authority)
            return authority.Names.Contains(compilation.AssemblyName, StringComparer.Ordinal)
                ? $"this assembly may own it but names no owner; give the type that writes it [Owns<{Symbols.Name(written)}>]"
                : $"only {Describe(authority.Names)} may write it; write through their owner";
        return null;
    }

    static string Describe(string[] names) =>
        names.Length == 0 ? "no assembly" : string.Join(", ", names.Select(n => "'" + n + "'"));
}
