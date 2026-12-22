using Tralys.Ecs.Generators.CodeGen;

namespace Tralys.Ecs.Generators.Queries;

static class QueryEmitter
{
    const string Ecs = "global::Tralys.Ecs.";

    public static string Emit(QueryModel model)
    {
        var writer = new CodeWriter();
        writer.Line(Source.HeaderIn(model.IsAnnotated));
        if (model.Namespace.Length > 0)
            writer.Line($"namespace {model.Namespace};");
        writer.Line();
        var scopes = new List<CodeWriter.Scope>();
        foreach (var container in model.Containers.Items)
            scopes.Add(writer.Block($"partial {container.Keyword} {container.Name}"));

        using (
            writer.Block(
                $"{(model.IsUnsafe ? "unsafe " : "")}partial {model.TypeKeyword} {model.TypeName}"
            )
        )
        {
            Desc(writer, model);
            writer.Line();
            var names = new RunNames(model);
            Run(writer, model, names);
            if (!model.IsCollect)
            {
                writer.Line();
                SingleRuns(writer, model, names);
            }
            writer.Line();
            Kernel(writer, model);
            if (model.IsCollect)
            {
                writer.Line();
                CollectActEmitter.Act(writer, model);
            }
        }

        for (var i = scopes.Count - 1; i >= 0; i--)
            scopes[i].Dispose();
        return writer.ToString();
    }

    public static string QueryField(QueryModel model) => $"__{model.Method}_Query";

    static string OwnerField(QueryModel model) => $"__{model.Method}_Owner";

    static string KernelName(QueryModel model) => $"__{model.Method}_Kernel";

    static void Desc(CodeWriter writer, QueryModel model)
    {
        var chain = model
            .Terms.Items.Select(term =>
                term.Kind == TermKind.AnyOf
                    ? $".AnyOf<{term.Type}>({term.Group})"
                    : $".{term.Kind}<{term.Type}>()"
            )
            .ToList();
        if (model.IncludePending)
            chain.Add(".IncludePendingDestroy()");
        if (model.IncludeDetached)
            chain.Add(".IncludeDetached()");
        var own = model.Terms.Items.Any(t => t.Kind == TermKind.Changed);
        if (own)
            chain[chain.Count - 1] += ");";
        else
            chain.Add(".Build();");
        writer.Line(
            $"static readonly {Ecs}QueryDesc {QueryField(model)} = {(own ? $"{Ecs}Generated.Plumbing.OwnDesc(" : "")}{Ecs}QueryDesc.Builder()"
        );
        using (writer.Indented())
        {
            foreach (var line in chain)
                writer.Line(line);
        }
        if (!model.IsSystem)
        {
            writer.Line();
            writer.Line(
                $"static readonly {Ecs}SystemId {OwnerField(model)} = {Ecs}SystemId.Next();"
            );
        }
    }

    sealed class RunNames
    {
        public readonly string World;
        public readonly string Entity;
        public readonly string Entities;
        public readonly string Root;
        public readonly string Parent;
        public readonly string Source;
        public readonly string Relation;

        public RunNames(QueryModel model)
        {
            var taken = new HashSet<string>(
                model
                    .Params.Items.Where(p => p.Kind == ParamKind.Arg)
                    .Select(p => p.Name)
                    .Concat(model.TypeParameters.Items)
            );
            string Name(string name)
            {
                while (taken.Contains(name))
                    name = "__" + name;
                return name;
            }
            World = Name("world");
            Entity = Name("entity");
            Entities = Name("entities");
            Root = Name("root");
            Parent = Name("parent");
            Source = Name("source");
            Relation = Name("TRelation");
        }
    }

    static IEnumerable<ParamModel> Args(QueryModel model) =>
        model.Params.Items.Where(p => p.Kind == ParamKind.Arg);

    static string ArgList(QueryModel model) =>
        string.Concat(
            Args(model)
                .Select(a =>
                    ", "
                    + a.CallerInfo
                    + (a.IsParams ? "params " : "")
                    + (a.Modifier.Length > 0 ? a.Modifier + " " : "")
                    + $"{a.Type} {Symbols.Identifier(a.Name)}"
                    + (a.Default is { } value ? " = " + value : "")
                )
        );

    static string ReturnType(QueryModel model) => model.Accumulator ?? "void";

    static void Run(CodeWriter writer, QueryModel model, RunNames names)
    {
        var modifiers = model.Accessibility + (model.RunStatic ? " static" : "");
        using (
            writer.Block(
                $"{modifiers} {ReturnType(model)} Run{model.Method}({Ecs}World {names.World}{ArgList(model)})"
            )
        )
        {
            Prologue(writer, model, names);
            var query = $"{names.World}.Query({QueryField(model)})";
            if (model.IsCollect)
            {
                CollectActEmitter.CreateAct(writer, model, names.World);
                writer.Line($"{query}.Collect(ref __kernel, ref __act);");
            }
            else if (model.Accumulator is { } accumulator)
                writer.Line(
                    $"return {query}.{(model.Parallel ? "ReduceParallel" : "Reduce")}<{accumulator}, {KernelName(model)}>(ref __kernel);"
                );
            else
                writer.Line(
                    $"{query}.{(model.Parallel ? "RunParallel" : model.DepthOrdered ? "RunDepthOrdered" : "Run")}(ref __kernel);"
                );
        }
    }

    static void SingleRuns(CodeWriter writer, QueryModel model, RunNames names)
    {
        var modifiers = model.Accessibility + (model.RunStatic ? " static" : "");
        var forward = string.Concat(
            Args(model)
                .Select(a =>
                    ", "
                    + (a.Modifier.Length > 0 ? a.Modifier + " " : "")
                    + Symbols.Identifier(a.Name)
                )
        );
        writer.Line(
            $"{modifiers} {ReturnType(model)} Run{model.Method}For({Ecs}World {names.World}, {Ecs}Entity {names.Entity}{ArgList(model)}) =>"
        );
        writer.Line(
            $"    Run{model.Method}For({names.World}, new global::System.ReadOnlySpan<{Ecs}Entity>(in {names.Entity}){forward});"
        );
        writer.Line();
        using (
            writer.Block(
                $"{modifiers} {ReturnType(model)} Run{model.Method}For({Ecs}World {names.World}, global::System.ReadOnlySpan<{Ecs}Entity> {names.Entities}{ArgList(model)})"
            )
        )
        {
            Prologue(writer, model, names);
            RunFor(writer, model, names, names.Entities);
        }
        Scoped(
            writer,
            model,
            names,
            $"Run{model.Method}ForSubtree",
            $"{Ecs}Entity {names.Root}",
            $"SnapshotSubtree({names.Root})",
            ""
        );
        Scoped(
            writer,
            model,
            names,
            $"Run{model.Method}ChildrenOf",
            $"{Ecs}Entity {names.Parent}",
            $"SnapshotChildren({names.Parent})",
            ""
        );
        if (model.DepthOrdered)
            return;
        Scoped(
            writer,
            model,
            names,
            $"Run{model.Method}TargetsOf<{names.Relation}>",
            $"{Ecs}Entity {names.Source}",
            $"SnapshotTargets<{names.Relation}>({names.Source})",
            $"where {names.Relation} : struct, {Ecs}IRelation"
        );
    }

    static void Scoped(
        CodeWriter writer,
        QueryModel model,
        RunNames names,
        string method,
        string parameter,
        string snapshot,
        string constraint
    )
    {
        var modifiers = model.Accessibility + (model.RunStatic ? " static" : "");
        writer.Line();
        writer.Line(
            $"{modifiers} {ReturnType(model)} {method}({Ecs}World {names.World}, {parameter}{ArgList(model)})"
        );
        if (constraint.Length > 0)
            writer.Line("    " + constraint);
        using (writer.Open())
        {
            Prologue(writer, model, names);
            writer.Line(
                $"using {Ecs}ScratchBuffer<{Ecs}Entity> __scope = {names.World}.{snapshot};"
            );
            RunFor(writer, model, names, "__scope.Span");
        }
    }

    static void RunFor(CodeWriter writer, QueryModel model, RunNames names, string entities)
    {
        var query = $"{names.World}.Query({QueryField(model)})";
        var records =
            model.Parallel && model.Params.Items.Any(p => p.Kind == ParamKind.Commands)
                ? "Parallel"
                : "";
        writer.Line(
            model.Accumulator is { } accumulator
                ? $"return {query}.Reduce{records}For<{accumulator}, {KernelName(model)}>(ref __kernel, {entities});"
                : $"{query}.Run{records}For(ref __kernel, {entities});"
        );
    }

    static void Prologue(CodeWriter writer, QueryModel model, RunNames names)
    {
        var run = model.IsSystem ? $"{model.FullName}.Descriptor.Id" : OwnerField(model);
        var host = model.IsSystem && !model.RunStatic ? ", this" : "";
        writer.Line(
            $"using {Ecs}SystemRunScope __run = global::Tralys.Ecs.Generated.Plumbing.EnsureSystemRun({names.World}, {run}{host});"
        );
        foreach (var lookup in model.Lookups.Items)
        {
            if (lookup.IsStatic || !model.RunStatic)
                writer.Line($"{lookup.Access} = new({names.World});");
        }
        var fields = new List<string>();
        if (!model.IsStatic)
            fields.Add("__self = this");
        if (TakesWorld(model))
            fields.Add($"__world = {names.World}");
        fields.AddRange(Args(model).Select(a => $"__arg_{a.Name} = {Symbols.Identifier(a.Name)}"));
        writer.Line(
            fields.Count == 0
                ? $"{KernelName(model)} __kernel = new();"
                : $"{KernelName(model)} __kernel = new() {{ {string.Join(", ", fields)} }};"
        );
    }

    static bool TakesWorld(QueryModel model) =>
        model.Params.Items.Any(p => p.Kind == ParamKind.World);

    static void Kernel(CodeWriter writer, QueryModel model)
    {
        var kind = model.Parallel ? "struct" : "ref struct";
        var contract = model.Accumulator is { } accumulator
            ? $"{Ecs}IReducingKernel<{accumulator}>"
            : $"{Ecs}IChunkKernel";
        using (writer.Block($"{kind} {KernelName(model)} : {contract}"))
        {
            if (!model.IsStatic)
                writer.Line($"public {model.FullName} __self;");
            if (TakesWorld(model))
                writer.Line($"public {Ecs}World __world;");
            foreach (var arg in Args(model))
                writer.Line($"public {arg.Type} __arg_{arg.Name};");
            if (!model.IsStatic || TakesWorld(model) || Args(model).Any())
                writer.Line();
            var accumulatorParam = model.Accumulator is { } acc ? $", ref {acc} __acc" : "";
            using (
                writer.Block($"public void Execute(ref {Ecs}ChunkView __chunk{accumulatorParam})")
            )
                Body(writer, model);
        }
    }

    static void Body(CodeWriter writer, QueryModel model)
    {
        var parameters = model.Params.Items;
        if (
            parameters.Any(p =>
                p.Kind is ParamKind.Entity or ParamKind.Parent or ParamKind.Up
                || (p.Sparse && p.Term >= 0)
            )
        )
            writer.Line($"global::System.ReadOnlySpan<{Ecs}Entity> __entities = __chunk.Entities;");
        var chunkLocals = new HashSet<ParamKind>();
        for (var n = 0; n < parameters.Length; n++)
        {
            var p = parameters[n];
            switch (p.Kind)
            {
                case ParamKind.In or ParamKind.Optional when !p.Sparse:
                    writer.Line(
                        $"global::System.Span<{p.Type}> __c{n} = {Ecs}Generated.Plumbing.Column<{p.Type}>(in __chunk, {p.Term});"
                    );
                    break;
                case ParamKind.Ref or ParamKind.OptionalRef when !p.Sparse:
                    writer.Line(
                        $"{Ecs}TrackedSpan<{p.Type}> __t{n} = {Ecs}Generated.Plumbing.Tracked<{p.Type}>(in __chunk, {p.Term});"
                    );
                    break;
                case ParamKind.In or ParamKind.Optional or ParamKind.Ref or ParamKind.OptionalRef:
                    writer.Line(
                        $"{Ecs}SparseTerm<{p.Type}> __s{n} = {Ecs}Generated.Plumbing.Sparse<{p.Type}>(in __chunk, {p.Term});"
                    );
                    break;
                case ParamKind.Commands when chunkLocals.Add(p.Kind):
                    writer.Line($"{Ecs}Commands __commands = __chunk.Commands;");
                    break;
                case ParamKind.Context when chunkLocals.Add(p.Kind):
                    writer.Line($"{Ecs}ChunkContext __context = __chunk.Context;");
                    break;
                case ParamKind.Reader when chunkLocals.Add(p.Kind):
                    writer.Line($"{Ecs}WorldReader __reader = __chunk.Reader;");
                    break;
                case ParamKind.Up:
                    writer.Line($"{Ecs}Generated.UpCache<{p.Type}> __u{n} = new(in __chunk);");
                    break;
            }
        }

        var reduces = model.Accumulator is not null;
        if (reduces)
            writer.Line($"{model.Accumulator} __a = __acc;");
        var hoisted = new List<string>();
        var guards = new List<string>();
        var before = new List<string>();
        var after = new List<string>();
        var args = new List<string>();
        for (var n = 0; n < parameters.Length; n++)
            Row(parameters[n], n, hoisted, guards, before, after, args);
        var guarded = after.Count > 0;
        if (guarded)
        {
            foreach (var line in hoisted)
                writer.Line(line);
            writer.Line("int __at = -1;");
            using (writer.Block("try"))
                Rows(writer, model, guards, before, after, args, reduces, guarded);
            // One guard per chunk, not a try per row: a try per row made generated loops about 45% slower.
            using (writer.Block("catch"))
            {
                using (writer.Block("if (__at >= 0)"))
                {
                    writer.Line("int __i = __at;");
                    ReleaseEach(writer, after, 0);
                }
                writer.Line("throw;");
            }
        }
        else
            Rows(writer, model, guards, before, after, args, reduces, guarded);
        if (reduces)
            writer.Line("__acc = __a;");
    }

    // Each in the finally of the one before, so a release that throws too keeps none of the rest back.
    static void ReleaseEach(CodeWriter writer, List<string> releases, int from)
    {
        if (from == releases.Count - 1)
        {
            writer.Line(releases[from]);
            return;
        }
        using (writer.Block("try"))
            writer.Line(releases[from]);
        using (writer.Block("finally"))
            ReleaseEach(writer, releases, from + 1);
    }

    static void Rows(
        CodeWriter writer,
        QueryModel model,
        List<string> guards,
        List<string> before,
        List<string> after,
        List<string> args,
        bool reduces,
        bool guarded
    )
    {
        var parameters = model.Params.Items;
        using (
            writer.Block(
                $"for (ulong __bits = {Ecs}Generated.Plumbing.RowMask(in __chunk); __bits != 0; __bits &= __bits - 1)"
            )
        )
        {
            writer.Line(
                "int __i = global::System.Numerics.BitOperations.TrailingZeroCount(__bits);"
            );
            writer.Line($"if (!{Ecs}Generated.Plumbing.Visits(in __chunk, __i)) continue;");
            if (parameters.Any(IsValue))
                writer.Line($"bool __p = {Ecs}Generated.Plumbing.Pending(in __chunk, __i);");
            foreach (var line in guards.Concat(before))
                writer.Line(line);

            var target = model.IsStatic ? model.FullName : "__self";
            var call = $"{target}.{Symbols.Identifier(model.Method)}({string.Join(", ", args)})";
            if (model.IsCollect)
            {
                Call(writer, $"bool __hit = {call};", after, guarded);
                writer.Line("if (__hit)");
                writer.Line($"    {Ecs}Generated.Plumbing.Collect(in __chunk, __i);");
            }
            else if (model.ReturnsBool)
            {
                Call(writer, $"bool __go = {call};", after, guarded);
                using (writer.Block("if (!__go)"))
                {
                    if (reduces)
                        writer.Line("__acc = __a;");
                    writer.Line("__chunk.Stop();");
                    writer.Line("return;");
                }
            }
            else
                Call(writer, call + ";", after, guarded);
        }
    }

    static void Call(CodeWriter writer, string statement, List<string> after, bool guarded)
    {
        if (guarded)
            writer.Line("__at = __i;");
        writer.Line(statement);
        foreach (var line in after)
            writer.Line(line);
        // Last, so when one term's release throws, the catch still releases the row's other terms.
        if (guarded)
            writer.Line("__at = -1;");
    }

    static void Row(
        ParamModel p,
        int n,
        List<string> hoisted,
        List<string> guards,
        List<string> before,
        List<string> after,
        List<string> args
    )
    {
        var value = p.Modifier.Length > 0 ? p.Modifier + " " : "";
        switch (p.Kind)
        {
            case ParamKind.Entity:
                args.Add("__entities[__i]");
                return;
            case ParamKind.Commands:
                args.Add("__commands");
                return;
            case ParamKind.Context:
                args.Add("__context");
                return;
            case ParamKind.World:
                args.Add("__world");
                return;
            case ParamKind.Reader:
                args.Add("__reader");
                return;
            case ParamKind.Arg:
                args.Add($"{value}__arg_{p.Name}");
                return;
            case ParamKind.Accumulator:
                args.Add("ref __a");
                return;
            case ParamKind.Parent:
                args.Add(
                    $"{Ecs}Generated.Plumbing.ParentTerm<{p.Type}>(in __chunk, __entities[__i])"
                );
                return;
            case ParamKind.Up:
                args.Add($"__u{n}.Find(__entities[__i])");
                return;
        }

        const string P = Ecs + "Generated.Plumbing";
        const string Null = "global::System.Runtime.CompilerServices.Unsafe.IsNullRef";
        var term = p.Sparse ? $"__s{n}" : $"__t{n}";
        var at = p.Sparse ? "__entities[__i]" : "__i";
        // A written row's locals outlive the loop body, so the catch can release the row the body threw in.
        string Edit(string verb)
        {
            hoisted.Add(
                $"scoped ref {p.Type} __v{n} = ref global::System.Runtime.CompilerServices.Unsafe.NullRef<{p.Type}>();"
            );
            hoisted.Add($"{Ecs}Generated.TermWrite<{p.Type}> __w{n} = default;");
            // The no-op test stays in the row loop, so an unchanged row makes no call.
            after.Add(
                $"if ({P}.Owes(in {term}, in __w{n}, in __v{n})) {P}.Release(in {term}, {at}, ref __v{n}, in __w{n});"
            );
            return $"__v{n} = ref {P}.{verb}(in {term}, {at}, __p, out __w{n});";
        }
        var read = p.Sparse
            ? $"{P}.Find(in __s{n}, __entities[__i], __p)"
            : $"{P}.{(p.Kind == ParamKind.In ? "Get" : "Find")}(in __chunk, __c{n}, {p.Term}, __i, __p)";
        switch (p.Kind)
        {
            case ParamKind.In when p.Sparse:
                guards.Add($"ref readonly {p.Type} __v{n} = ref {read};");
                guards.Add($"if ({Null}(in __v{n})) continue;");
                args.Add($"{value}__v{n}");
                return;
            case ParamKind.In:
                before.Add($"ref readonly {p.Type} __v{n} = ref {read};");
                args.Add($"{value}__v{n}");
                return;
            case ParamKind.Ref when p.Sparse:
                guards.Add(Edit("FindEdit"));
                guards.Add($"if ({Null}(ref __v{n})) continue;");
                args.Add($"ref __v{n}");
                return;
            case ParamKind.Ref:
                before.Add(Edit("Edit"));
                args.Add($"ref __v{n}");
                return;
            case ParamKind.Optional:
                args.Add($"{P}.Optional<{p.Type}>(in {read})");
                return;
            case ParamKind.OptionalRef:
                before.Add(Edit("FindEdit"));
                args.Add($"{P}.OptionalRef<{p.Type}>(ref __v{n})");
                return;
        }
    }

    static bool IsValue(ParamModel p) =>
        p.Kind is ParamKind.In or ParamKind.Ref or ParamKind.Optional or ParamKind.OptionalRef;
}
