; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
TECS0057 | Tralys.Ecs.Declarations | Error | Generic definition was built by an older generator
TECS0058 | Tralys.Ecs.Usage | Error | Hand-written code uses the plumbing generated code calls
