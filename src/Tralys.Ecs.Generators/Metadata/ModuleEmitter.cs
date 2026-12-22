using System.Text;
using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Metadata;

static class ModuleEmitter
{
    const string Unsafe = "global::System.Runtime.CompilerServices.Unsafe";

    public const string InfoName = "__EcsInfo";

    static readonly string[] InfoParameters =
    [
        "string name",
        "int schemaVersion",
        "ulong layoutHash",
        "int[] referencedFields",
        "int[] entityRefs",
        "int[] entityRefFlags",
        "int[] bufferHandles",
        "global::Tralys.Ecs.Generated.BufferOps[] bufferOps",
        "string[] typeArguments",
    ];

    public static int InfoArity => InfoParameters.Length;

    public static string Type(TypeModel model)
    {
        var writer = new CodeWriter();
        writer.Line(Source.Header);
        if (model.Namespace.Length > 0)
            writer.Line($"namespace {model.Namespace};");
        writer.Line();

        var scopes = new List<CodeWriter.Scope>();
        foreach (var container in model.Containers.Items)
            scopes.Add(writer.Block($"partial {container.Keyword} {container.Name}"));

        using (
            writer.Block(
                $"{Symbols.Partial(model.Keyword)} {model.DeclarationName} : {Interfaces(model)}"
            )
        )
        {
            Info(writer, model);
            if (model.Kind != DeclKind.Tag && !model.IsGenericDefinition)
            {
                writer.Line();
                Offsets(writer, model.FullName, "__EcsEntityRefs", model.EntityRefs, At);
                writer.Line();
                Offsets(
                    writer,
                    model.FullName,
                    "__EcsEntityRefFlags",
                    model.EntityRefs,
                    HasValueAt
                );
                writer.Line();
                Offsets(writer, model.FullName, "__EcsBufferHandles", model.BufferHandles, At);
                writer.Line();
                BufferOps(writer, "__Ecs", model.BufferHandles, model.ElementPaddings);
                if (model.Padding is { } padding)
                {
                    writer.Line();
                    Padding(writer, "__EcsPadding", padding);
                }
                writer.Line();
                Offsets(
                    writer,
                    model.FullName,
                    "__EcsReferencedFields",
                    model.ReferencedFields,
                    At,
                    mayBeAbsent: true
                );
                foreach (var index in model.Indexes.Items)
                {
                    writer.Line();
                    IndexEmitter.Keyer(writer, model, index);
                }
            }
            Accessors(
                writer,
                model
                    .Fields.Items.Select(f => f.Accessor)
                    .OfType<string>()
                    .Concat(
                        model.IsGenericDefinition
                            ? []
                            :
                            [
                                .. Declarations(
                                    model.EntityRefs,
                                    model.BufferHandles,
                                    model.ReferencedFields
                                ),
                                .. Declarations(model.Padding, model.ElementPaddings),
                            ]
                    )
            );
            if (
                model.Kind == DeclKind.Rows
                && model.KeyType is { } key
                && model.KeyField is { } keyField
            )
            {
                var field = Symbols.Identifier(keyField);
                writer.Line();
                writer.Line(Source.Obsolete);
                writer.Line(
                    $"{key} global::Tralys.Ecs.IRow<{key}>.RowKey {{ readonly get => this.{field}; set => this.{field} = value; }}"
                );
            }
        }

        for (var i = scopes.Count - 1; i >= 0; i--)
            scopes[i].Dispose();
        if (model.IndexAccessor is { } indexes)
        {
            writer.Line();
            IndexEmitter.Accessors(writer, model, indexes);
        }
        if (model.RowsAccessor is { } rows && model.KeyType is { } rowKey)
        {
            writer.Line();
            RowsAccessors(writer, model, rows, rowKey);
        }
        return writer.ToString();
    }

    static void RowsAccessors(CodeWriter writer, TypeModel model, string accessor, string key)
    {
        var name = model.RowsMethod;
        var arguments = $"<{key}, {model.FullName}>";
        var read = Effects.Declare(Effects.None);
        if (model.IsObsolete)
            writer.Line(Source.Obsolete);
        using (writer.Block($"{model.AccessorVisibility} static class {accessor}"))
        {
            writer.Line(read);
            writer.Line(
                $"public static global::Tralys.Ecs.Rows{arguments} {name}(this global::Tralys.Ecs.World world, global::Tralys.Ecs.Entity entity) => global::Tralys.Ecs.Generated.Plumbing.Rows{arguments}(world, entity);"
            );
            writer.Line(read);
            writer.Line(
                $"public static global::Tralys.Ecs.CommandRows{arguments} {name}(this global::Tralys.Ecs.Commands commands, global::Tralys.Ecs.Entity entity) => global::Tralys.Ecs.Generated.Plumbing.Rows{arguments}(commands, entity);"
            );
            writer.Line(read);
            writer.Line(
                $"public static global::Tralys.Ecs.Rows{arguments} {name}(this global::Tralys.Ecs.WorldEntity entity) => global::Tralys.Ecs.Generated.Plumbing.Rows{arguments}(entity);"
            );
            writer.Line(read);
            writer.Line(
                $"public static global::Tralys.Ecs.RowsReader{arguments} {name}(this global::Tralys.Ecs.WorldReader reader, global::Tralys.Ecs.Entity entity) => reader.Rows{arguments}(entity);"
            );
        }
    }

    static string Interfaces(TypeModel model)
    {
        var list = new List<string>();
        switch (model.Kind)
        {
            case DeclKind.Component:
                list.Add(
                    (model.Traits & Traits.ReplaceOnly) != 0
                        ? "global::Tralys.Ecs.IReplaceOnly"
                        : "global::Tralys.Ecs.IMutableComponent"
                );
                if ((model.Traits & Traits.Enableable) != 0)
                    list.Add("global::Tralys.Ecs.IEnableable");
                if ((model.Traits & Traits.Singleton) != 0)
                    list.Add("global::Tralys.Ecs.ISingleton");
                break;
            case DeclKind.Tag:
                list.Add("global::Tralys.Ecs.ITag");
                if ((model.Traits & Traits.Enableable) != 0)
                    list.Add("global::Tralys.Ecs.IEnableable");
                if ((model.Traits & Traits.Singleton) != 0)
                    list.Add("global::Tralys.Ecs.ISingleton");
                break;
            case DeclKind.Relation:
                list.Add("global::Tralys.Ecs.IRelation");
                break;
            case DeclKind.Rows:
                list.Add(
                    model.KeyType is null
                        ? "global::Tralys.Ecs.IRow"
                        : $"global::Tralys.Ecs.IRow<{model.KeyType}>"
                );
                break;
        }
        if ((model.Traits & Traits.Tracked) != 0)
            list.Add("global::Tralys.Ecs.ITracked");
        return string.Join(", ", list);
    }

    static void Prologue(CodeWriter writer, string fullName)
    {
        writer.Line($"{fullName} v = default;");
        writer.Line($"ref byte b = ref {Unsafe}.As<{fullName}, byte>(ref v);");
    }

    static string Offset(string type, string access, RootModel? root = null) =>
        $"(int){Unsafe}.ByteOffset(ref {(root is null ? "b" : $"{Unsafe}.As<{root.Type}, byte>(ref {root.Name})")}, ref {Unsafe}.As<{type}, byte>(ref {Unsafe}.AsRef(in {access})))";

    static IEnumerable<string> Declarations(params EquatableArray<RefModel>[] refs) =>
        refs.SelectMany(r => r.Items).SelectMany(r => r.Accessors.Items);

    static IEnumerable<string> Declarations(
        PaddingModel? padding,
        EquatableArray<ElementPaddingModel> elements
    ) =>
        elements
            .Items.Select(e => e.Padding)
            .Prepend(padding)
            .OfType<PaddingModel>()
            .SelectMany(p => p.Accessors.Items);

    static void Accessors(CodeWriter writer, IEnumerable<string> declarations)
    {
        foreach (var declaration in declarations.Distinct())
        {
            writer.Line();
            writer.Line(declaration);
        }
    }

    static void Info(CodeWriter writer, TypeModel model)
    {
        var fields = model.Fields.Items;
        writer.Line(Source.Hidden);
        writer.Line(Source.Obsolete);
        using (
            writer.Block(
                $"public static {(fields.Any(f => f.IsFixed) ? "unsafe " : "")}global::Tralys.Ecs.Generated.ComponentInfo {InfoName}({string.Join(", ", InfoParameters)})"
            )
        )
        {
            if (!fields.IsEmpty)
                Prologue(writer, model.FullName);
            writer.Line("return new()");
            writer.Line("{");
            using (writer.Indented())
            {
                writer.Line("SchemaVersion = schemaVersion,");
                writer.Line("Name = name,");
                writer.Line("LayoutHash = layoutHash,");
                writer.Line("ReferencedFieldOffsets = referencedFields,");
                writer.Line($"Kind = (global::Tralys.Ecs.DescriptorKind){(int)model.Kind},");
                writer.Line($"Traits = (global::Tralys.Ecs.ComponentTraits){model.Traits},");
                writer.Line($"Storage = (global::Tralys.Ecs.StorageKind){model.Storage},");
                writer.Line(
                    $"RelationTraits = (global::Tralys.Ecs.RelationTraits){model.RelationTraits},"
                );
                writer.Line(
                    $"OnTargetDestroyed = (global::Tralys.Ecs.TargetPolicy){model.OnTargetDestroyed},"
                );
                writer.Line($"Categories = {model.Categories}UL,");
                writer.Line(
                    $"Aliases = [{string.Join(", ", model.Aliases.Items.Select(Symbols.StringLiteral))}],"
                );
                writer.Line(
                    $"RequiresNames = [{string.Join(", ", model.RequiresNames.Items.Select(r => "\"" + r + "\""))}],"
                );
                writer.Line(
                    $"Indexes = [{string.Join(", ", model.Indexes.Items.Select(i => IndexEmitter.Declaration(i, model.FullName)))}],"
                );
                writer.Line($"Passthrough = {Passthrough(model.Passthrough)},");
                if (model.KeyField is not null)
                    writer.Line($"KeyField = \"{model.KeyField}\",");
                if (model.Kind != DeclKind.Tag)
                {
                    if (fields.IsEmpty)
                        writer.Line("Fields = [],");
                    else
                    {
                        writer.Line("Fields =");
                        writer.Line("[");
                        using (writer.Indented())
                        {
                            foreach (var field in fields)
                            {
                                writer.Line(
                                    $"new(\"{field.Name}\", {Offset(field.Type, field.Access)}, {(field.Length == 1 ? "" : field.Length + " * ")}{Unsafe}.SizeOf<{field.Type}>(), {field.TypeName}, "
                                        + $"(global::Tralys.Ecs.CapturePolicy){field.Capture}, {Passthrough(field.Passthrough)}),"
                                );
                            }
                        }
                        writer.Line("],");
                    }
                }
                writer.Line("EntityRefOffsets = entityRefs,");
                writer.Line("EntityRefHasValueOffsets = entityRefFlags,");
                writer.Line("BufferHandleOffsets = bufferHandles,");
                writer.Line("BufferOps = bufferOps,");
                if (model.InlineLength > 0)
                    writer.Line($"InlineLength = {model.InlineLength},");
                if (model.Kind == DeclKind.Rows && model.KeyType is { } key)
                    writer.Line(
                        $"RowFactory = global::Tralys.Ecs.Generated.RowStoreFactory.For<{key}, {model.FullName}>(),"
                    );
            }
            writer.Line("};");
        }
    }

    static void Offsets(
        CodeWriter writer,
        string fullName,
        string name,
        EquatableArray<RefModel> refs,
        Func<RefModel, string?> offsetOf,
        bool mayBeAbsent = false
    )
    {
        writer.Line(Source.Hidden);
        writer.Line(Source.Obsolete);
        using (writer.Block($"public static int[] {name}()"))
        {
            var offsets = refs.Items.Select(offsetOf).ToList();
            if (offsets.Count == 0 || (!mayBeAbsent && offsets.All(o => o is null)))
            {
                writer.Line("return [];");
                return;
            }
            Prologue(writer, fullName);
            foreach (var root in refs.Items.Select(r => r.Root).OfType<RootModel>().Distinct())
                writer.Line($"{root.Type} {root.Name} = default;");
            writer.Line(
                $"global::System.Collections.Generic.List<int> offsets = new({refs.Items.Length});"
            );
            for (var i = 0; i < offsets.Count; i++)
            {
                var add = $"offsets.Add({offsets[i] ?? "-1"});";
                // A reference assembly may declare private fields its implementation lacks.
                if (mayBeAbsent && !refs.Items[i].Accessors.Items.IsEmpty)
                    add =
                        $"try {{ {add} }} catch (global::System.MissingFieldException) {{ offsets.Add(-1); }}";
                var guard = refs.Items[i].Guard;
                writer.Line(guard is null ? add : $"if ({guard}) {add}");
            }
            writer.Line("return offsets.ToArray();");
        }
    }

    static string? At(RefModel slot) =>
        slot.Access is null ? null : Offset(slot.Type, slot.Access, slot.Root);

    static string? HasValueAt(RefModel slot) =>
        slot.HasValue is null ? null : Offset("bool", slot.HasValue);

    static void BufferOps(
        CodeWriter writer,
        string tables,
        EquatableArray<RefModel> handles,
        EquatableArray<ElementPaddingModel> elements
    )
    {
        var names = new Dictionary<string, string>();
        foreach (var element in elements.Items)
            names[element.Handle] = $"{tables}ElementPadding{names.Count}";
        writer.Line(Source.Hidden);
        writer.Line(Source.Obsolete);
        writer.Line(
            $"public static global::Tralys.Ecs.Generated.BufferOps[] {tables}BufferOps() => ["
                + string.Join(
                    ", ",
                    handles.Items.Select(h =>
                        $"global::Tralys.Ecs.Generated.BufferOps.For<{h.Type}>({(names.TryGetValue(h.Type, out var name) ? name + "()" : "")})"
                    )
                )
                + "];"
        );
        foreach (var element in elements.Items)
        {
            writer.Line();
            Padding(writer, names[element.Handle], element.Padding);
        }
    }

    static void Padding(CodeWriter writer, string name, PaddingModel padding)
    {
        writer.Line(Source.Hidden);
        writer.Line(Source.Obsolete);
        using (writer.Block($"public static int[] {name}()"))
        {
            writer.Line($"{padding.Type} v = default;");
            writer.Line(
                $"global::Tralys.Ecs.Generated.FieldBytes<{padding.Type}> bytes = new(ref v);"
            );
            foreach (var mark in padding.Marks.Items)
                writer.Line(mark);
            writer.Line("return bytes.Padding();");
        }
    }

    public static string Passthrough(EquatableArray<PassthroughModel> uses)
    {
        if (uses.Items.IsEmpty)
            return "[]";
        var parts = uses.Items.Select(use =>
            $"new global::Tralys.Ecs.PassthroughUse(\"{use.Attribute}\", new object?[] {{ {string.Join(", ", use.Arguments.Items)} }}, "
            + $"new string?[] {{ {string.Join(", ", use.Names.Items.Select(n => n.Length == 0 ? "null" : "\"" + n + "\""))} }})"
        );
        return "[" + string.Join(", ", parts) + "]";
    }

    public static string Module(
        string assembly,
        IReadOnlyList<TypeModel> types,
        IReadOnlyList<InstanceModel> instances,
        IReadOnlyList<string> sets,
        IReadOnlyList<string> referenced
    )
    {
        var writer = new CodeWriter();
        writer.Line(Source.Header);
        var names = types.Select(t => t.DisplayName).Concat(instances.Select(i => i.DisplayName));
        writer.Line(
            $"[assembly: global::Tralys.Ecs.Generated.ComponentModuleManifest(new string[] {{ {string.Join(", ", names.Select(n => "\"" + n + "\""))} }})]"
        );
        writer.Line();
        writer.Line($"namespace {Namespace(assembly)};");
        writer.Line();
        writer.Line(
            $"/// <summary>The components and system sets {assembly} declares. Pass <c>All</c> to <c>Registry.Build</c>.</summary>"
        );
        using (writer.Block("public static class EcsModule"))
        {
            var calls = new List<string>();
            var n = 0;
            foreach (var type in types)
                calls.Add($"D{n++}()");
            foreach (var instance in instances)
                calls.Add($"D{n++}()");
            writer.Line("#if DEBUG");
            writer.Line("const bool Optimized = false;");
            writer.Line("#else");
            writer.Line("const bool Optimized = true;");
            writer.Line("#endif");
            writer.Line(
                $"public static readonly global::Tralys.Ecs.ComponentModule Module = new(\"{assembly}\", [{string.Join(", ", calls)}], {(sets.Count == 0 ? "[]" : "Sets()")}, optimized: Optimized);"
            );
            writer.Line();
            writer.Line(
                "/// <summary>This assembly's module and those of every assembly it references, for <c>Registry.Build(EcsModule.All)</c>.</summary>"
            );
            writer.Line(
                $"public static readonly global::Tralys.Ecs.ComponentModule[] All = [Module{string.Concat(referenced.Select(r => $", .. global::{r}.EcsModule.All"))}];"
            );
            if (sets.Count > 0)
            {
                writer.Line();
                writer.Line("static global::Tralys.Ecs.SetOrder[] Sets() =>");
                using (writer.Indented())
                {
                    writer.Line("[");
                    using (writer.Indented())
                    {
                        foreach (var set in sets)
                            writer.Line(set + ",");
                    }
                    writer.Line("];");
                }
            }

            n = 0;
            foreach (var type in types)
            {
                writer.Line();
                var tables = type.Kind == DeclKind.Tag ? null : type.FullName + ".__Ecs";
                Descriptor(
                    writer,
                    n++,
                    type.FullName,
                    type.DisplayName,
                    type.Version,
                    type.Layout,
                    tables,
                    default,
                    type.Padding is not null
                );
            }
            foreach (var instance in instances)
            {
                writer.Line();
                var at = n++;
                var tables = instance.Kind == DeclKind.Tag ? null : $"I{at}.";
                Descriptor(
                    writer,
                    at,
                    instance.FullName,
                    instance.DisplayName,
                    instance.Version,
                    instance.Layout,
                    tables,
                    instance.TypeArguments,
                    instance.Padding is not null
                );
                if (tables is null)
                    continue;
                writer.Line();
                writer.Line(Source.Obsolete);
                using (writer.Block($"static class I{at}"))
                {
                    void Table(
                        string name,
                        EquatableArray<RefModel> refs,
                        Func<RefModel, string?> offsetOf,
                        bool mayBeAbsent = false
                    )
                    {
                        Offsets(writer, instance.FullName, name, refs, offsetOf, mayBeAbsent);
                        writer.Line();
                    }
                    Table("EntityRefs", instance.EntityRefs, At);
                    Table("EntityRefFlags", instance.EntityRefs, HasValueAt);
                    Table("BufferHandles", instance.BufferHandles, At);
                    Table("ReferencedFields", instance.ReferencedFields, At, mayBeAbsent: true);
                    BufferOps(writer, "", instance.BufferHandles, instance.ElementPaddings);
                    if (instance.Padding is { } padding)
                    {
                        writer.Line();
                        Padding(writer, "Padding", padding);
                    }
                    Accessors(
                        writer,
                        [
                            .. Declarations(
                                instance.EntityRefs,
                                instance.BufferHandles,
                                instance.ReferencedFields
                            ),
                            .. Declarations(instance.Padding, instance.ElementPaddings),
                        ]
                    );
                }
            }
        }
        return writer.ToString();
    }

    static void Descriptor(
        CodeWriter writer,
        int n,
        string fullName,
        string displayName,
        int version,
        ulong layout,
        string? tables,
        EquatableArray<string> typeArguments,
        bool padded
    )
    {
        writer.Line(Source.Obsolete);
        writer.Line($"static global::Tralys.Ecs.ComponentDescriptor D{n}() =>");
        using (writer.Indented())
        {
            writer.Line($"global::Tralys.Ecs.Generated.Plumbing.CreateDescriptor<{fullName}>(");
            using (writer.Indented())
            {
                writer.Line($"{fullName}.{InfoName}(");
                using (writer.Indented())
                {
                    writer.Line($"\"{displayName}\",");
                    writer.Line($"{version},");
                    writer.Line($"{layout}UL,");
                    writer.Line(tables is null ? "[]," : $"{tables}ReferencedFields(),");
                    writer.Line(tables is null ? "[]," : $"{tables}EntityRefs(),");
                    writer.Line(tables is null ? "[]," : $"{tables}EntityRefFlags(),");
                    writer.Line(tables is null ? "[]," : $"{tables}BufferHandles(),");
                    writer.Line(tables is null ? "[]," : $"{tables}BufferOps(),");
                    writer.Line(
                        $"[{string.Join(", ", typeArguments.Items.Select(Symbols.StringLiteral))}]"
                    );
                }
                writer.Line(padded ? ")," : ")");
                if (padded)
                    writer.Line($"{tables}Padding()");
            }
            writer.Line(");");
        }
    }

    public static string Namespace(string assembly)
    {
        var segments = assembly
            .Split('.')
            .Select(segment =>
            {
                var text = new StringBuilder();
                foreach (var c in segment)
                    text.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
                if (text.Length == 0 || char.IsDigit(text[0]))
                    text.Insert(0, '_');
                return Symbols.Identifier(text.ToString());
            });
        return string.Join(".", segments);
    }
}
