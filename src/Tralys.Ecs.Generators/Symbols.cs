using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators;

static class Symbols
{
    public const string Component = "Tralys.Ecs.ComponentAttribute";
    public const string Tag = "Tralys.Ecs.TagAttribute";
    public const string Relation = "Tralys.Ecs.RelationAttribute";
    public const string Rows = "Tralys.Ecs.RowsAttribute";
    public const string Bundle = "Tralys.Ecs.BundleAttribute";
    public const string Instance = "Tralys.Ecs.ComponentInstanceAttribute`1";
    public const string Requires = "Tralys.Ecs.RequiresAttribute`1";
    public const string Entity = "Tralys.Ecs.Entity";
    public const string BufferHandle = "Tralys.Ecs.BufferHandle`1";
    public const string Commands = "Tralys.Ecs.Commands";
    public const string ChunkView = "Tralys.Ecs.ChunkView";
    public const string CachedQuery = "Tralys.Ecs.CachedQuery";
    public const string IComponent = "Tralys.Ecs.IComponent";
    public const string IDeclared = "Tralys.Ecs.IDeclared";
    public const string IRow = "Tralys.Ecs.IRow";
    public const string KeyedRow = "Tralys.Ecs.IRow`1";
    public const string Query = "Tralys.Ecs.QueryAttribute";
    public const string Collect = "Tralys.Ecs.CollectAttribute";
    public const string With = "Tralys.Ecs.WithAttribute`1";
    public const string Without = "Tralys.Ecs.WithoutAttribute`1";
    public const string AnyOf = "Tralys.Ecs.AnyOfAttribute`1";
    public const string Changed = "Tralys.Ecs.ChangedAttribute`1";
    public const string IncludePendingDestroy = "Tralys.Ecs.IncludePendingDestroyAttribute";
    public const string IncludeDetached = "Tralys.Ecs.IncludeDetachedAttribute";
    public const string Arg = "Tralys.Ecs.ArgAttribute";
    public const string System = "Tralys.Ecs.SystemAttribute";
    public const string View = "Tralys.Ecs.ViewAttribute";
    public const string Part = "Tralys.Ecs.PartAttribute`1";
    public const string World = "Tralys.Ecs.World";
    public const string WorldEntity = "Tralys.Ecs.WorldEntity";
    public const string WorldReader = "Tralys.Ecs.WorldReader";
    public const string RowsHandle = "Tralys.Ecs.Rows`2";
    public const string ObserverContext = "Tralys.Ecs.ObserverContext";
    public const string EntityView = "Tralys.Ecs.IEntityView`1";
    public const string Optional = "Tralys.Ecs.Optional`1";
    public const string OptionalRef = "Tralys.Ecs.OptionalRef`1";
    public const string ParentTerm = "Tralys.Ecs.Parent`1";
    public const string UpTerm = "Tralys.Ecs.Up`1";
    public const string ChunkContext = "Tralys.Ecs.ChunkContext";
    public const string ChunkKernel = "Tralys.Ecs.IChunkKernel";
    public const string ReducingKernel = "Tralys.Ecs.IReducingKernel`1";
    public const string ComponentVisitor = "Tralys.Ecs.IComponentVisitor";
    public const string SystemBase = "Tralys.Ecs.SystemBase";
    public const string Lookup = "Tralys.Ecs.Lookup`1";
    public const string RefLookup = "Tralys.Ecs.RefLookup`1";
    public const string ViewLookup = "Tralys.Ecs.ViewLookup`1";
    public const string IndexLookup = "Tralys.Ecs.IndexLookup`1";
    public const string Reduction = "Tralys.Ecs.IReduction`1";
    public const string SystemSet = "Tralys.Ecs.SystemSetAttribute";
    public const string InSet = "Tralys.Ecs.InSetAttribute`1";
    public const string RunsAfter = "Tralys.Ecs.AfterAttribute`1";
    public const string RunsBefore = "Tralys.Ecs.BeforeAttribute`1";
    public const string Schedule = "Tralys.Ecs.ScheduleAttribute";
    public const string ScheduleSet = "Tralys.Ecs.SetAttribute`1";
    public const string PlaybackPoint = "Tralys.Ecs.PlaybackPointAttribute";
    public const string Storage = "Tralys.Ecs.StorageAttribute";
    public const string StorageKind = "Tralys.Ecs.StorageKind";
    public const string Enableable = "Tralys.Ecs.EnableableAttribute";
    public const string ReplaceOnly = "Tralys.Ecs.ReplaceOnlyAttribute";
    public const string Singleton = "Tralys.Ecs.SingletonAttribute";
    public const string Tracked = "Tralys.Ecs.TrackedAttribute";
    public const string PropagateChanges = "Tralys.Ecs.PropagateChangesAttribute";
    public const string Alias = "Tralys.Ecs.AliasAttribute";
    public const string RowKey = "Tralys.Ecs.RowKeyAttribute";
    public const string Capture = "Tralys.Ecs.CaptureAttribute";
    public const string CapturePolicy = "Tralys.Ecs.CapturePolicy";
    public const string ComponentCategory = "Tralys.Ecs.ComponentCategoryAttribute";
    public const string MetadataPassthrough = "Tralys.Ecs.MetadataPassthroughAttribute";
    public const string UniqueIndex = "Tralys.Ecs.UniqueIndexAttribute";
    public const string MultiIndex = "Tralys.Ecs.MultiIndexAttribute";
    public const string OrderedIndex = "Tralys.Ecs.OrderedIndexAttribute";
    public const string SystemConfig = "Tralys.Ecs.SystemConfig";
    public const string SetConfig = "Tralys.Ecs.SetConfig";
    public const string EffectAttribute = "Tralys.Ecs.Generated.EffectAttribute";
    public const string EffectFlags = "Tralys.Ecs.Generated.Effects";
    public const string BorrowAttribute = "Tralys.Ecs.Generated.BorrowAttribute";
    public const string CompilerGenerated =
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute";
    public const string MustDisposeAttribute = "Tralys.Ecs.Generated.MustDisposeAttribute";
    public const string ModuleManifest = "Tralys.Ecs.Generated.ComponentModuleManifestAttribute";
    public const string Owns = "Tralys.Ecs.OwnsAttribute`1";
    public const string ComponentAuthority = "Tralys.Ecs.ComponentAuthorityAttribute";
    public const string Writes = "Tralys.Ecs.WritesAttribute";
    public const string OwnershipManifest =
        "Tralys.Ecs.Generated.ComponentOwnershipManifestAttribute";
    public const string SystemManifest = "Tralys.Ecs.Generated.SystemManifestAttribute";
    public const string IBundle = "Tralys.Ecs.IBundle";
    public const string ComponentEdit = "Tralys.Ecs.ComponentEdit`1";
    public const string TrackedSpan = "Tralys.Ecs.TrackedSpan`1";
    public const string ColumnEdit = "Tralys.Ecs.ColumnEdit`1";
    public const string SparseEdit = "Tralys.Ecs.SparseEdit`1";
    public const string RowEdit = "Tralys.Ecs.RowEdit`2";
    public const string RuntimeNamespace = "Tralys.Ecs";

    public static class Member
    {
        public const string Inherited = "Inherited";
        public const string PresenceMask = "PresenceMask";
        public const string ReverseKeyIndex = "ReverseKeyIndex";
        public const string RelationTraits = "Traits";
        public const string OnTargetDestroyed = "OnTargetDestroyed";
        public const string SchemaVersion = "SchemaVersion";
        public const string ToAncestors = "ToAncestors";
        public const string ToRelationSources = "ToRelationSources";
        public const string CategoryBit = "Bit";
        public const string Group = "Group";
        public const string Parallel = "Parallel";
        public const string DepthOrdered = "DepthOrdered";
        public const string ReadOnly = "ReadOnly";
        public const string Optional = "Optional";
        public const string After = "After";
        public const string Before = "Before";
        public const string FinalizesDestroys = "FinalizesDestroys";
        public const string KeyFrom = "KeyFrom";
        public const string PerParent = "PerParent";
        public const string IndexName = "Name";
        public const string OnConflict = "OnConflict";
        public const string Sparse = "Sparse";
        public const string Copy = "Copy";
        public const string Rebase = "Rebase";
        public const string RunIf = "RunIf";
        public const string Create = "Create";
        public const string Commands = "Commands";
        public const string Execute = "Execute";
        public const string Visit = "Visit";
        public const string Act = "Act";
        public const string ChunkEnumerator = "ChunkEnumerator";
    }

    public static readonly (string Type, string Member)[] Members =
    [
        (Tag, Member.Inherited),
        (Rows, Member.PresenceMask),
        (Rows, Member.ReverseKeyIndex),
        (Relation, Member.RelationTraits),
        (Relation, Member.OnTargetDestroyed),
        (Component, Member.SchemaVersion),
        (Tag, Member.SchemaVersion),
        (Relation, Member.SchemaVersion),
        (Rows, Member.SchemaVersion),
        (Instance, Member.SchemaVersion),
        (PropagateChanges, Member.ToAncestors),
        (PropagateChanges, Member.ToRelationSources),
        (ComponentCategory, Member.CategoryBit),
        (AnyOf, Member.Group),
        (Query, Member.Parallel),
        (Query, Member.DepthOrdered),
        (Part, Member.ReadOnly),
        (Part, Member.Optional),
        (PlaybackPoint, Member.After),
        (PlaybackPoint, Member.Before),
        (PlaybackPoint, Member.FinalizesDestroys),
        (UniqueIndex, Member.KeyFrom),
        (UniqueIndex, Member.PerParent),
        (UniqueIndex, Member.IndexName),
        (UniqueIndex, Member.OnConflict),
        (MultiIndex, Member.KeyFrom),
        (MultiIndex, Member.PerParent),
        (OrderedIndex, Member.KeyFrom),
        (StorageKind, Member.Sparse),
        (CapturePolicy, Member.Copy),
        (CapturePolicy, Member.Rebase),
        (SystemConfig, Member.RunIf),
        (SetConfig, Member.RunIf),
        (Commands, Member.Create),
        (ChunkView, Member.Commands),
        (ChunkKernel, Member.Execute),
        (ReducingKernel, Member.Execute),
        (ComponentVisitor, Member.Visit),
        (Collect, Member.Act),
        (CachedQuery, Member.ChunkEnumerator),
    ];

    public static readonly SymbolDisplayFormat Display =
        SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(
            SymbolDisplayGlobalNamespaceStyle.Omitted
        );

    public static string Full(ITypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    static readonly SymbolDisplayFormat AnnotatedFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
        );

    public static string Annotated(ITypeSymbol type) => type.ToDisplayString(AnnotatedFormat);

    public static string Name(ITypeSymbol type) => type.ToDisplayString(Display);

    public static bool Is(ITypeSymbol? type, string metadataName) =>
        type is INamedTypeSymbol named && Matches(named.OriginalDefinition, metadataName);

    public static AttributeData? Attribute(ISymbol symbol, string metadataName) =>
        symbol.GetAttributes().FirstOrDefault(a => IsAttribute(a, metadataName));

    public static bool IsAttribute(AttributeData attribute, string metadataName) =>
        attribute.AttributeClass is { } cls
        && Matches(cls.IsGenericType ? cls.OriginalDefinition : cls, metadataName);

    public static string MetadataName(INamedTypeSymbol type) =>
        type.ContainingType is { } outer ? MetadataName(outer) + "+" + type.MetadataName
        : type.ContainingNamespace is { IsGlobalNamespace: false } space
            ? space.ToDisplayString() + "." + type.MetadataName
        : type.MetadataName;

    static bool Matches(INamedTypeSymbol definition, string metadataName)
    {
        var dot = metadataName.LastIndexOf('.');
        var name = definition.MetadataName;
        if (
            name.Length != metadataName.Length - dot - 1
            || string.CompareOrdinal(name, 0, metadataName, dot + 1, name.Length) != 0
        )
            return false;
        var space = definition.ContainingNamespace?.ToDisplayString();
        return space is not null
            && space.Length == dot
            && string.CompareOrdinal(space, 0, metadataName, 0, dot) == 0;
    }

    static readonly string[] IndexAttributes = [UniqueIndex, MultiIndex, OrderedIndex];

    public static int? IndexKindOf(AttributeData attribute)
    {
        for (var kind = 0; kind < IndexAttributes.Length; kind++)
        {
            if (IsAttribute(attribute, IndexAttributes[kind]))
                return kind;
        }
        return null;
    }

    public static T Named<T>(AttributeData attribute, string name, T fallback)
    {
        foreach (var pair in attribute.NamedArguments)
        {
            if (pair.Key == name && pair.Value.Value is T value)
                return value;
        }
        return fallback;
    }

    public static bool IsDeclared(ITypeSymbol type) =>
        type.GetAttributes()
            .Any(a =>
                IsAttribute(a, Component)
                || IsAttribute(a, Tag)
                || IsAttribute(a, Relation)
                || IsAttribute(a, Rows)
            );

    public static bool Has(ISymbol symbol, string metadataName) =>
        symbol.GetAttributes().Any(a => IsAttribute(a, metadataName));

    public static bool InRuntime(ISymbol symbol) => IsRuntime(symbol.ContainingAssembly);

    public static bool IsRuntime(IAssemblySymbol? assembly) =>
        assembly?.GetTypeByMetadataName(EffectAttribute) is not null;

    /// <summary>What a query, view or system needs to know about a declared component or tag; null for any other type.</summary>
    public static ComponentFacts? Facts(ITypeSymbol type) =>
        Declaration(type) is var facts && (facts.IsComponent || facts.IsTag) ? facts : null;

    public static ComponentFacts Declaration(ITypeSymbol type)
    {
        var facts = new ComponentFacts();
        if (type is not INamedTypeSymbol named)
            return facts;
        foreach (var attribute in named.OriginalDefinition.GetAttributes())
        {
            if (IsAttribute(attribute, Component))
                facts.IsComponent = true;
            else if (IsAttribute(attribute, Tag))
            {
                facts.IsTag = true;
                facts.IsInherited = Named(attribute, Member.Inherited, false);
            }
            else if (IsAttribute(attribute, Relation))
                facts.IsRelation = true;
            else if (IsAttribute(attribute, Rows))
                facts.IsRows = true;
            else if (IsAttribute(attribute, Storage))
            {
                var kind = attribute.ConstructorArguments.FirstOrDefault();
                facts.Storage = kind.Value is int value ? value : 0;
                facts.IsSparse = EnumMember(kind) == Member.Sparse;
            }
            else if (IsAttribute(attribute, Enableable))
                facts.IsEnableable = true;
            else if (IsAttribute(attribute, ReplaceOnly))
                facts.IsReplaceOnly = true;
            else if (IsAttribute(attribute, Tracked))
                facts.IsTracked = true;
            else if (IsAttribute(attribute, Singleton))
                facts.IsSingleton = true;
            else if (IsAttribute(attribute, Requires))
                facts.HasRequirements = true;
            else if (IsAttribute(attribute, PropagateChanges))
            {
                facts.Propagates = true;
                facts.ToAncestors = Named(attribute, Member.ToAncestors, false);
                facts.ToRelationSources = Named(attribute, Member.ToRelationSources, false);
            }
        }
        return facts;
    }

    public static string? EnumMember(TypedConstant constant) =>
        constant.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } type
            ? type.GetMembers()
                .OfType<IFieldSymbol>()
                .FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, constant.Value))
                ?.Name
            : null;

    public static bool Implements(ITypeSymbol type, string metadataName) =>
        type.AllInterfaces.Any(i => Is(i, metadataName));

    public static bool DerivesFrom(ITypeSymbol type, string metadataName)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (Is(current, metadataName))
                return true;
        }
        return false;
    }

    /// <summary>The narrowest of <paramref name="access"/> and what <paramref name="type"/> and its type arguments allow generated code in
    /// the same assembly; null when generated code cannot name it.</summary>
    public static string? Visibility(ITypeSymbol type, string? access)
    {
        if (access is null)
            return null;
        if (type is IArrayTypeSymbol array)
            return Visibility(array.ElementType, access);
        if (type is not INamedTypeSymbol named)
            return access;
        foreach (var current in Nesting(named))
        {
            if (current.IsFileLocal)
                return null;
            switch (current.DeclaredAccessibility)
            {
                case Microsoft.CodeAnalysis.Accessibility.Public:
                    break;
                case Microsoft.CodeAnalysis.Accessibility.Internal
                or Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal:
                    access = "internal";
                    break;
                default:
                    return null;
            }
            foreach (var argument in current.TypeArguments)
                access = Visibility(argument, access);
        }
        return access;
    }

    public static bool IsKernelExecute(IMethodSymbol method) =>
        Implements(method, ChunkKernel, Member.Execute)
        || Implements(method, ReducingKernel, Member.Execute);

    public static bool RunsInWalk(IMethodSymbol method) =>
        IsKernelExecute(method) || Implements(method, ComponentVisitor, Member.Visit);

    static bool Implements(IMethodSymbol method, string contractName, string memberName) =>
        method.ContainingType.AllInterfaces.Any(contract =>
            Is(contract, contractName)
            && contract
                .GetMembers(memberName)
                .Any(member =>
                    SymbolEqualityComparer.Default.Equals(
                        method.ContainingType.FindImplementationForInterfaceMember(member),
                        method
                    )
                )
        );

    /// <summary>A type after each type it is nested in, outermost first.</summary>
    public static IEnumerable<INamedTypeSymbol> Nesting(INamedTypeSymbol type) =>
        type.ContainingType is { } outer ? Nesting(outer).Append(type) : [type];

    /// <summary>Whether <paramref name="holds"/> of the type, a type it is nested in, an element type or a type argument of any of them.</summary>
    public static bool Mentions(ITypeSymbol type, Func<INamedTypeSymbol, bool> holds) =>
        type switch
        {
            IArrayTypeSymbol array => Mentions(array.ElementType, holds),
            INamedTypeSymbol named => Nesting(named)
                .Any(t => holds(t) || t.TypeArguments.Any(a => Mentions(a, holds))),
            _ => false,
        };

    /// <summary>Whether naming the type takes an <c>unsafe</c> context.</summary>
    public static bool MentionsPointer(ITypeSymbol type) =>
        type switch
        {
            IPointerTypeSymbol or IFunctionPointerTypeSymbol => true,
            IArrayTypeSymbol array => MentionsPointer(array.ElementType),
            INamedTypeSymbol named => named.TypeArguments.Any(MentionsPointer),
            _ => false,
        };

    /// <summary>The field the compiler keeps a primary-constructor parameter in; no code can name it.</summary>
    public static bool IsCapturedParameter(IFieldSymbol field) =>
        field is { IsImplicitlyDeclared: true, AssociatedSymbol: null };

    /// <summary>Marked <c>[Obsolete(error: true)]</c>, so only an obsolete member may name it.</summary>
    public static bool IsObsoleteError(INamedTypeSymbol type) =>
        type.GetAttributes()
            .Any(a =>
                a.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute"
                && a.ConstructorArguments.Length == 2
                && a.ConstructorArguments[1].Value is true
            );

    public static bool InGenericType(INamedTypeSymbol type)
    {
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            if (outer.TypeParameters.Length > 0)
                return true;
        }
        return false;
    }

    /// <summary>The generated accessor for a rows type: <c>EffectRows</c> for <c>Effect</c>, <c>StatusEffectRows</c> for <c>StatusEffectRow</c>.</summary>
    public static string RowsAccessor(string typeName) =>
        typeName.EndsWith("Row", StringComparison.Ordinal) ? typeName + "s" : typeName + "Rows";

    public static string AccessibilityKeyword(Accessibility accessibility) =>
        accessibility switch
        {
            Microsoft.CodeAnalysis.Accessibility.Public => "public",
            Microsoft.CodeAnalysis.Accessibility.Internal => "internal",
            Microsoft.CodeAnalysis.Accessibility.Protected => "protected",
            Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => "protected internal",
            Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => "private protected",
            _ => "private",
        };

    public static string Keyword(TypeDeclarationSyntax syntax)
    {
        var modifiers = string.Join(
            " ",
            syntax
                .Modifiers.Where(m =>
                    m.IsKind(SyntaxKind.ReadOnlyKeyword) || m.IsKind(SyntaxKind.RefKeyword)
                )
                .Select(m => m.Text)
        );
        var keyword = Kind(syntax);
        return modifiers.Length == 0 ? keyword : modifiers + " " + keyword;
    }

    // The syntax spells a kind this compiler version has no node type for, such as union.
    static string Kind(TypeDeclarationSyntax syntax) =>
        syntax is RecordDeclarationSyntax record
            ? record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword)
                ? "record struct"
                : "record"
            : syntax.Keyword.Text;

    /// <summary>A type header with <c>partial</c> where C# requires it: after modifiers such as <c>readonly</c>, before the type kind.</summary>
    public static string Partial(string keyword)
    {
        var padded = " " + keyword + " ";
        foreach (var kind in new[] { "record", "struct", "class", "interface", "union" })
        {
            var at = padded.IndexOf(" " + kind + " ", StringComparison.Ordinal);
            if (at >= 0)
                return keyword.Insert(at, "partial ");
        }
        return "partial " + keyword;
    }

    public static bool IsPartial(INamedTypeSymbol type) => PartialDeclaration(type) is not null;

    static TypeDeclarationSyntax? PartialDeclaration(INamedTypeSymbol type) =>
        type
            .DeclaringSyntaxReferences.Select(r => r.GetSyntax())
            .OfType<TypeDeclarationSyntax>()
            .FirstOrDefault(syntax =>
                syntax.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword))
            );

    public static string DeclarationName(INamedTypeSymbol type) =>
        type.TypeParameters.Length == 0
            ? Identifier(type.Name)
            : Identifier(type.Name)
                + "<"
                + string.Join(", ", type.TypeParameters.Select(p => Identifier(p.Name)))
                + ">";

    /// <summary>The types <paramref name="type"/> is nested in, and why the generator cannot add a part to it, or null when it can.</summary>
    public static (EquatableArray<ContainerModel> Containers, Problem? Refused) Host(
        INamedTypeSymbol type,
        LocationInfo? location
    )
    {
        var (containers, notPartial) = Containers(type);
        if (IsInFile(type))
            return (
                containers,
                new Problem(
                    Diagnostics.InvalidDeclaration,
                    location,
                    Name(type),
                    "is file-local, so no generated file can add its members; drop 'file'"
                )
            );
        return IsPartial(type) && notPartial is null
            ? (containers, null)
            : (containers, new Problem(Diagnostics.NotPartial, location, Name(notPartial ?? type)));
    }

    public static bool IsInFile(INamedTypeSymbol type) => Nesting(type).Any(t => t.IsFileLocal);

    /// <summary>How <paramref name="type"/> already takes the name of the property the generator adds to every
    /// <paramref name="kind"/>, or null when it is free.</summary>
    public static string? Taken(INamedTypeSymbol type, string property, string kind) =>
        type.Name == property || type.TypeParameters.Any(p => p.Name == property)
            ? $"takes the name '{property}', which a member of every {kind} has; rename it"
        : type.GetMembers(property).IsEmpty ? null
        : $"declares '{property}', which the generator adds to every {kind}; rename it";

    public static (
        EquatableArray<ContainerModel> Containers,
        INamedTypeSymbol? NotPartial
    ) Containers(INamedTypeSymbol type)
    {
        var chain = new List<ContainerModel>();
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            if (PartialDeclaration(outer) is not { } syntax)
                return (default, outer);
            chain.Insert(0, new ContainerModel(Kind(syntax), DeclarationName(outer)));
        }
        return (new EquatableArray<ContainerModel>([.. chain]), null);
    }

    public static string Namespace(INamedTypeSymbol type) =>
        type.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? string.Join(".", ns.ToDisplayString().Split('.').Select(Identifier))
            : "";

    public static string Literal(TypedConstant constant)
    {
        if (constant.IsNull)
            return "null";
        if (constant.Kind == TypedConstantKind.Array)
            return constant.Type is IArrayTypeSymbol array
                ? "new "
                    + Full(array.ElementType)
                    + "[] { "
                    + string.Join(", ", constant.Values.Select(Literal))
                    + " }"
                : constant.ToCSharpString();
        if (constant.Kind == TypedConstantKind.Type && constant.Value is ITypeSymbol type)
            return "typeof(" + Full(type) + ")";
        if (constant.Kind == TypedConstantKind.Enum && constant.Type is not null)
            return EnumLiteral(constant.Type, constant.Value);
        return Scalar(constant.Value) ?? constant.ToCSharpString();
    }

    public static string? DefaultValue(IParameterSymbol parameter)
    {
        if (!parameter.HasExplicitDefaultValue)
            return null;
        if (parameter.ExplicitDefaultValue is not { } value)
            return "default";
        var type = parameter.Type
            is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable
            ? nullable.TypeArguments[0]
            : parameter.Type;
        return type.TypeKind == TypeKind.Enum ? EnumLiteral(type, value) : Scalar(value);
    }

    static string EnumLiteral(ITypeSymbol type, object? value) =>
        "((" + Full(type) + ")(" + Invariant(value) + "))";

    static string? Scalar(object? constant) =>
        constant switch
        {
            bool value => value ? "true" : "false",
            char value => SymbolDisplay.FormatLiteral(value, quote: true),
            string value => StringLiteral(value),
            sbyte value => "(sbyte)(" + Invariant(value) + ")",
            byte value => "(byte)" + Invariant(value),
            short value => "(short)(" + Invariant(value) + ")",
            ushort value => "(ushort)" + Invariant(value),
            int value => Invariant(value),
            uint value => Invariant(value) + "U",
            long value => Invariant(value) + "L",
            ulong value => Invariant(value) + "UL",
            float value => float.IsNaN(value) ? "float.NaN"
            : float.IsPositiveInfinity(value) ? "float.PositiveInfinity"
            : float.IsNegativeInfinity(value) ? "float.NegativeInfinity"
            : value.ToString("R", global::System.Globalization.CultureInfo.InvariantCulture) + "F",
            double value => double.IsNaN(value) ? "double.NaN"
            : double.IsPositiveInfinity(value) ? "double.PositiveInfinity"
            : double.IsNegativeInfinity(value) ? "double.NegativeInfinity"
            : value.ToString("R", global::System.Globalization.CultureInfo.InvariantCulture) + "D",
            decimal value => value.ToString(
                global::System.Globalization.CultureInfo.InvariantCulture
            ) + "M",
            _ => null,
        };

    static string Invariant(object? value) =>
        Convert.ToString(value, global::System.Globalization.CultureInfo.InvariantCulture) ?? "";

    public static string Identifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None
        && SyntaxFacts.GetContextualKeywordKind(name) == SyntaxKind.None
            ? name
            : "@" + name;

    public static string StringLiteral(string text) =>
        SymbolDisplay.FormatLiteral(text, quote: true);
}

sealed class ComponentFacts
{
    public bool IsComponent;
    public bool IsTag;
    public bool IsRelation;
    public bool IsRows;
    public bool IsSparse;
    public int Storage;
    public bool IsEnableable;
    public bool IsInherited;
    public bool IsReplaceOnly;
    public bool IsTracked;
    public bool IsSingleton;
    public bool HasRequirements;
    public bool Propagates;
    public bool ToAncestors;
    public bool ToRelationSources;
}
