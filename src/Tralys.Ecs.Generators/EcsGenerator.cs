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

        foreach (var provider in new[] { components, tags, relations, rows })
            context.RegisterSourceOutput(
                provider.Select(static (model, _) => model with { Location = null }),
                EmitType
            );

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
                        .Select(a => ModuleEmitter.Namespace(a.Name))
                        .OrderBy(n => n, StringComparer.Ordinal),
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
        context.RegisterSourceOutput(bundles, EmitBundle);

        foreach (
            var (attribute, collect) in new[] { (Symbols.Query, false), (Symbols.Collect, true) }
        )
        {
            var queries = context
                .SyntaxProvider.ForAttributeWithMetadataName(
                    attribute,
                    static (node, _) => node is MethodDeclarationSyntax,
                    (ctx, _) => QueryModelBuilder.Build(ctx, collect)
                )
                .WhereNotNull();
            context.RegisterSourceOutput(queries, EmitQuery);
        }

        var systems = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.System,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => SystemModelBuilder.Build(ctx)
            )
            .WhereNotNull();
        context.RegisterSourceOutput(systems, EmitSystem);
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
            schedules.Combine(allSystems).Combine(referencedSystems),
            static (ctx, all) =>
                ScheduleEmitter.Emit(ctx, all.Left.Left, all.Left.Right.Items, all.Right.Items)
        );

        var views = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                Symbols.View,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => ViewEmitter.Build(ctx)
            )
            .WhereNotNull();
        context.RegisterSourceOutput(views, EmitView);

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

    static void EmitQuery(SourceProductionContext context, QueryModel model)
    {
        foreach (var problem in model.Problems.Items)
            problem.Report(context);
        if (model.CanEmit)
            context.AddSource(QueryEmitter.HintName(model), QueryEmitter.Emit(model));
    }

    static void EmitSystem(SourceProductionContext context, SystemModel model)
    {
        foreach (var problem in model.Problems.Items)
            problem.Report(context);
        if (model.Problems.Items.IsEmpty)
            context.AddSource(model.TypeHint + ".System.g.cs", SystemEmitter.Emit(model));
    }

    static void EmitView(SourceProductionContext context, ViewModel model)
    {
        foreach (var problem in model.Problems.Items)
            problem.Report(context);
        if (model.Problems.Items.IsEmpty)
            context.AddSource(model.TypeHint + ".View.g.cs", ViewEmitter.Emit(model));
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

    static void EmitType(SourceProductionContext context, TypeModel model)
    {
        foreach (var problem in model.Problems.Items)
            problem.Report(context);
        if (model.CanEmit)
            context.AddSource(
                Source.HintName(model.DisplayName) + ".Ecs.g.cs",
                ModuleEmitter.Type(model)
            );
    }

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
        var referenced = all.Module.Referenced;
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
        if (types.Count == 0 && instances.Count == 0 && referenced.Items.IsEmpty && sets.Count == 0)
            return;
        context.AddSource(
            "EcsModule.g.cs",
            ModuleEmitter.Module(input.Assembly, types, instances, sets, referenced)
        );
    }

    static void EmitBundle(SourceProductionContext context, BundleModel model)
    {
        foreach (var problem in model.Problems.Items)
            problem.Report(context);
        if (model.Problems.Items.IsEmpty)
            context.AddSource(
                Source.HintName(model.FullName.Replace("global::", "")) + ".Bundle.g.cs",
                BundleEmitter.Emit(model)
            );
    }
}
