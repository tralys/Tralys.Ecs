using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tralys.Ecs.Generators.Bundles;
using Tralys.Ecs.Generators.CodeGen;
using Tralys.Ecs.Generators.Metadata;
using Tralys.Ecs.Generators.Queries;
using Tralys.Ecs.Generators.Schedules;
using Tralys.Ecs.Generators.Systems;
using Tralys.Ecs.Generators.Views;

namespace Tralys.Ecs.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class EcsGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var components = Declarations(context, Symbols.Component, DeclKind.Component);
        var tags = Declarations(context, Symbols.Tag, DeclKind.Tag);
        var relations = Declarations(context, Symbols.Relation, DeclKind.Relation);
        var rows = Declarations(context, Symbols.Rows, DeclKind.Rows);

        var instances = context.CompilationProvider.Select(
            static (compilation, _) =>
                new EquatableArray<InstanceModel>([
                    .. compilation
                        .Assembly.GetAttributes()
                        .Where(a => Symbols.IsAttribute(a, Symbols.Instance))
                        .Select(a => ComponentModelBuilder.Instance(compilation, a))
                        .OfType<InstanceModel>(),
                ])
        );
        var assembly = context.CompilationProvider.Select(
            static (c, _) => c.AssemblyName ?? "Assembly"
        );

        var declared = components
            .Collect()
            .Combine(tags.Collect())
            .Combine(relations.Collect())
            .Combine(rows.Collect())
            .Select(
                static (all, _) =>
                    new EquatableArray<TypeModel>([
                        .. all.Left.Left.Left,
                        .. all.Left.Left.Right,
                        .. all.Left.Right,
                        .. all.Right,
                    ])
            );
        var typeHints = declared.Select(
            static (types, _) => IncrementalProviders.Hints(types.Items, HintOf)
        );
        foreach (var provider in new[] { components, tags, relations, rows })
            context.RegisterSourceOutput(
                provider
                    .Select(static (model, _) => model with { Location = null })
                    .WithHints(typeHints, HintOf),
                EmitType
            );
        context.RegisterSourceOutput(
            declared.Select(
                static (types, _) =>
                    new EquatableArray<AccessorClaim>([.. types.Items.SelectMany(AccessorClaim.Of)])
            ),
            ReportAccessorClashes
        );
        var placeless = declared.Select(
            static (types, _) =>
                new EquatableArray<TypeModel>([
                    .. types.Items.Select(model => model with { Location = null }),
                ])
        );

        var referenced = context.CompilationProvider.Select(
            static (c, _) =>
                new EquatableArray<string>([
                    .. c
                        .SourceModule.ReferencedAssemblySymbols.Where(a =>
                            a.GetAttributes()
                                .Any(x => Symbols.IsAttribute(x, Symbols.ModuleManifest))
                        )
                        .Select(a => a.Name)
                        .OrderBy(ModuleEmitter.Namespace, StringComparer.Ordinal),
                ])
        );
        var sets = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.SystemSet,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (ctx, _) => SetEmitter.Build(ctx)
            )
            .WhereNotNull();
        context.RegisterSourceOutput(
            sets,
            static (ctx, set) =>
            {
                foreach (var problem in set.Problems.Items)
                    problem.Report(ctx);
            }
        );
        var described = sets.Where(static set => set.Problems.Items.IsEmpty)
            .Collect()
            .Select(
                static (all, _) =>
                    new EquatableArray<SetModel>([
                        .. all.OrderBy(set => set.FullName, StringComparer.Ordinal),
                    ])
            );
        context.RegisterSourceOutput(described, SetEmitter.Emit);

        context.RegisterSourceOutput(
            placeless.Combine(instances).Combine(assembly).Combine(referenced).Combine(described),
            EmitModule
        );

        var bundles = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.Bundle,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => BundleEmitter.Build(ctx)
            )
            .WhereNotNull();
        context.RegisterSourceOutput(
            bundles.WithHints(static m =>
                m.Problems.Items.IsEmpty ? m.FullName.Replace("global::", "") : null
            ),
            EmitBundle
        );

        IncrementalValuesProvider<QueryModel> Queries(string attribute, bool collect) =>
            context
                .SyntaxProvider.ForAttributeWithMetadataName(
                    attribute,
                    static (node, _) => node is MethodDeclarationSyntax,
                    (ctx, _) => QueryModelBuilder.Build(ctx, collect)
                )
                .WhereNotNull();
        var queries = Queries(Symbols.Query, collect: false);
        var collects = Queries(Symbols.Collect, collect: true);
        var queryHints = queries
            .Collect()
            .Combine(collects.Collect())
            .Select(
                static (all, _) =>
                    IncrementalProviders.Hints(all.Left.Concat(all.Right), QueryHintOf)
            );
        foreach (var provider in new[] { queries, collects })
            context.RegisterSourceOutput(provider.WithHints(queryHints, QueryHintOf), EmitQuery);

        var systems = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.System,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => SystemModelBuilder.Build(ctx)
            )
            .WhereNotNull();
        context.RegisterSourceOutput(
            systems.WithHints(static m => m.Problems.Items.IsEmpty ? m.DisplayName : null),
            EmitSystem
        );
        var allSystems = systems
            .Collect()
            .Select(static (all, _) => new EquatableArray<SystemModel>([.. all]));
        context.RegisterSourceOutput(
            allSystems.Select(
                static (all, _) =>
                    new EquatableArray<SetMember>([
                        .. all
                            .Items.Where(s => !s.Published.Items.IsEmpty)
                            .Select(s => new SetMember(s.FullName, s.DisplayName, s.Published))
                            .OrderBy(s => s.FullName, StringComparer.Ordinal),
                    ])
            ),
            EmitSystemManifest
        );
        var referencedSystems = context.CompilationProvider.Select(
            static (c, _) => ScheduleEmitter.Referenced(c)
        );

        var schedules = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.Schedule,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (ctx, _) => ScheduleEmitter.Build(ctx)
            )
            .WhereNotNull();
        context.RegisterSourceOutput(
            schedules
                .WithHints(static m => m.Problems.Items.IsEmpty ? m.DisplayName : null)
                .Combine(allSystems)
                .Combine(referencedSystems),
            static (ctx, all) =>
                ScheduleEmitter.Emit(
                    ctx,
                    all.Left.Left.Model,
                    all.Left.Left.Hint,
                    all.Left.Right.Items,
                    all.Right.Items
                )
        );

        context.RegisterSourceOutput(
            schedules.Collect().Combine(allSystems),
            static (ctx, all) => ScheduleEmitter.ReportUnnameable(ctx, all.Left, all.Right.Items)
        );

        var views = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.View,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => ViewEmitter.Build(ctx)
            )
            .WhereNotNull();
        context.RegisterSourceOutput(
            views.WithHints(static m => m.Problems.Items.IsEmpty ? m.DisplayName : null),
            EmitView
        );

        var owned = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.Owns,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) =>
                    new EquatableArray<string>([
                        .. ctx
                            .Attributes.Select(a =>
                                a.AttributeClass?.TypeArguments.FirstOrDefault()
                            )
                            .OfType<ITypeSymbol>()
                            .Select(Symbols.Name),
                    ])
            )
            .Collect()
            .Select(static (all, _) => Sorted(all.SelectMany(names => names.Items)));
        var shared = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.ComponentAuthority,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) =>
                    ctx.TargetSymbol is ITypeSymbol type && Symbols.IsDeclared(type)
                        ? Symbols.Name(type)
                        : null
            )
            .WhereNotNull()
            .Collect()
            .Select(static (all, _) => Sorted(all));
        context.RegisterSourceOutput(owned.Combine(shared), EmitOwnership);
    }

    static EquatableArray<string> Sorted(IEnumerable<string> names) =>
        new([.. names.Distinct().OrderBy(name => name, StringComparer.Ordinal)]);

    static void EmitOwnership(
        SourceProductionContext context,
        (EquatableArray<string> Owned, EquatableArray<string> Shared) manifest
    )
    {
        if (manifest.Owned.Items.IsEmpty && manifest.Shared.Items.IsEmpty)
            return;
        context.AddSource(
            "ComponentOwnership.g.cs",
            Source.Header
                + "[assembly: global::Tralys.Ecs.Generated.ComponentOwnershipManifest("
                + Strings(manifest.Owned)
                + (manifest.Shared.Items.IsEmpty ? "" : ", Shared = " + Strings(manifest.Shared))
                + ")]\n"
        );
    }

    static string Strings(EquatableArray<string> names) =>
        "new string[] { " + string.Join(", ", names.Items.Select(Symbols.StringLiteral)) + " }";

    static void EmitSystemManifest(
        SourceProductionContext context,
        EquatableArray<SetMember> systems
    )
    {
        if (systems.Items.IsEmpty)
            return;
        context.AddSource(
            "SystemManifest.g.cs",
            Source.Header
                + "[assembly: global::Tralys.Ecs.Generated.SystemManifest(new global::System.Type[] { "
                + string.Join(", ", systems.Items.Select(s => $"typeof({s.FullName})"))
                + " }, new global::System.Type[] { "
                + string.Join(", ", systems.Items.Select(s => $"typeof({s.Set})"))
                + " })]\n"
        );
    }

    static void EmitQuery(
        SourceProductionContext context,
        (QueryModel Model, string? Hint) query
    ) =>
        Emit(
            context,
            query.Model.Problems,
            query.Hint,
            ".Query.g.cs",
            () => QueryEmitter.Emit(query.Model)
        );

    static void EmitSystem(
        SourceProductionContext context,
        (SystemModel Model, string? Hint) system
    ) =>
        Emit(
            context,
            system.Model.Problems,
            system.Hint,
            ".System.g.cs",
            () => SystemEmitter.Emit(system.Model)
        );

    static void EmitView(SourceProductionContext context, (ViewModel Model, string? Hint) view) =>
        Emit(
            context,
            view.Model.Problems,
            view.Hint,
            ".View.g.cs",
            () => ViewEmitter.Emit(view.Model)
        );

    static void Emit(
        SourceProductionContext context,
        EquatableArray<Problem> problems,
        string? hint,
        string suffix,
        Func<string> emit
    )
    {
        foreach (var problem in problems.Items)
            problem.Report(context);
        if (hint is not null)
            context.AddSource(hint + suffix, emit());
    }

    static IncrementalValuesProvider<TypeModel> Declarations(
        IncrementalGeneratorInitializationContext context,
        string attribute,
        DeclKind kind
    ) =>
        context
            .SyntaxProvider.ForAttributeWithMetadataName(
                attribute,
                static (node, _) => node is TypeDeclarationSyntax,
                (ctx, _) => ComponentModelBuilder.Build(ctx, kind)
            )
            .WhereNotNull();

    static string? HintOf(TypeModel model) => model.CanEmit ? model.DisplayName : null;

    static string? QueryHintOf(QueryModel model) =>
        model.CanEmit ? $"{model.DisplayName}.{model.Method}" : null;

    static void EmitType(SourceProductionContext context, (TypeModel Model, string? Hint) type) =>
        Emit(
            context,
            type.Model.Problems,
            type.Hint,
            ".Ecs.g.cs",
            () => ModuleEmitter.Type(type.Model)
        );

    static void ReportAccessorClashes(
        SourceProductionContext context,
        EquatableArray<AccessorClaim> claims
    )
    {
        foreach (var clash in claims.Items.GroupBy(c => (c.Namespace, c.Kind, c.Accessor)))
        {
            var claimants = clash.ToList();
            if (claimants.Count < 2)
                continue;
            foreach (var claim in claimants)
            {
                var others = string.Join(
                    ", ",
                    claimants.Where(c => c != claim).Select(c => $"'{c.DisplayName}'")
                );
                new Problem(
                    Diagnostics.InvalidDeclaration,
                    claim.Location,
                    claim.DisplayName,
                    $"generates the {claim.Kind} '{claim.Accessor}', as {others} does; rename one of them"
                ).Report(context);
            }
        }
    }

    static void EmitModule(
        SourceProductionContext context,
        (
            (
                (
                    (
                        EquatableArray<TypeModel> Types,
                        EquatableArray<InstanceModel> Instances
                    ) Declared,
                    string Assembly
                ) Own,
                EquatableArray<string> Referenced
            ) Module,
            EquatableArray<SetModel> Sets
        ) all
    )
    {
        var input = all.Module.Own;
        var referenced = Unambiguous(context, input.Assembly, all.Module.Referenced);
        var sets = SetEmitter.ModuleOrders(all.Sets);
        var types = input
            .Declared.Types.Items.Where(t => t.CanEmit && !t.IsGenericDefinition)
            .OrderBy(t => t.DisplayName, StringComparer.Ordinal)
            .ToList();
        var unemitted = new HashSet<string>(
            input
                .Declared.Types.Items.Where(t => t.IsGenericDefinition && !t.CanEmit)
                .Select(t => t.FullName),
            StringComparer.Ordinal
        );
        var instances = new List<InstanceModel>();
        foreach (var instance in input.Declared.Instances.Items)
        {
            foreach (var problem in instance.Problems.Items)
                problem.Report(context);
            if (
                instance.CanEmit
                && (instance.OwnDefinition is null || !unemitted.Contains(instance.OwnDefinition))
            )
                instances.Add(instance);
        }
        if (
            types.Count == 0
            && instances.Count == 0
            && all.Module.Referenced.Items.IsEmpty
            && sets.Count == 0
        )
            return;
        context.AddSource(
            "EcsModule.g.cs",
            ModuleEmitter.Module(input.Assembly, types, instances, sets, referenced)
        );
    }

    static List<string> Unambiguous(
        SourceProductionContext context,
        string own,
        EquatableArray<string> referenced
    )
    {
        var modules = new List<string>();
        foreach (var clash in referenced.Items.GroupBy(ModuleEmitter.Namespace))
        {
            var assemblies = clash.ToList();
            if (clash.Key == ModuleEmitter.Namespace(own))
                assemblies.Insert(0, own);
            if (assemblies.Count == 1)
                modules.Add(clash.Key);
            else
                new Problem(
                    Diagnostics.InvalidDeclaration,
                    null,
                    clash.Key + ".EcsModule",
                    $"is the module of each of the assemblies {string.Join(", ", assemblies.Select(a => $"'{a}'"))}; rename all but one, since code using two cannot tell their modules apart"
                ).Report(context);
        }
        return modules;
    }

    static void EmitBundle(
        SourceProductionContext context,
        (BundleModel Model, string? Hint) bundle
    ) =>
        Emit(
            context,
            bundle.Model.Problems,
            bundle.Hint,
            ".Bundle.g.cs",
            () => BundleEmitter.Emit(bundle.Model)
        );
}
