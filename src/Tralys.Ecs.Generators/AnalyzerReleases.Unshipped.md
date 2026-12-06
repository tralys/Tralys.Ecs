; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
TECS0051 | Tralys.Ecs.Declarations | Error | Owned component written outside its owner
TECS0052 | Tralys.Ecs.Declarations | Error | Component owned twice in one assembly
TECS0053 | Tralys.Ecs.Declarations | Error | Owner declared where the component may not be owned
TECS0054 | Tralys.Ecs.Declarations | Error | Write of a component type the code cannot name
TECS0055 | Tralys.Ecs.Declarations | Error | A suppression names an ownership rule
TECS0056 | Tralys.Ecs.Declarations | Error | Write mark where its callers cannot be checked

### Removed Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
TECS0049 | Tralys.Ecs.Declarations | Error | Owned protocol step reached outside its owner
TECS0050 | Tralys.Ecs.Declarations | Error | Owner name does not name exactly one member
