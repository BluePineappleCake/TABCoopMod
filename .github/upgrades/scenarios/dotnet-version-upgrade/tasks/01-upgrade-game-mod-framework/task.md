# Task: 01-upgrade-game-mod-framework

## Objective

Retarget the game mod project from `net46` to `net481-windows` without changing the MCP server or unrelated files.

## Research and assessment

- Project: `src/TABCoopMod/TABCoopMod.csproj`; SDK-style WinForms project, 58 code files, no project dependants.
- Assessment issue: `Project.0002` requires a target-framework change. It reports no API migration issues.
- Packages: `Lib.Harmony` 2.3.3, `Krafs.Publicizer` 2.2.1, and both reference-assemblies packages are compatible; no package upgrades were recommended.
- Windows APIs: existing WinForms/GDI+ APIs are provided by .NET Framework 4.8.1. Do not add `Microsoft.Windows.Compatibility`.
- `System.Web.Script.Serialization.JavaScriptSerializer` is used by test/replay tooling; this is not an ASP.NET application and remains available on the selected .NET Framework target.
- Stub scan: no `// STUB:` markers found.
- No test-coverage recommendation or test project was reported.

## Scope and known risk

Change only the mod project's target framework. The game host is documented as .NET Framework 4.6 and loads the mod through its AppDomain manager; build success alone cannot establish runtime compatibility. The repository's referenced `lib` folder is absent locally, so the game-load check may not be possible.

The project file's x64 target, package versions, references, output paths, and other properties must remain unchanged. Do not modify the game executable or its runtime binaries.

## Validation

- `dotnet restore src\TABCoopMod\TABCoopMod.csproj`: passed.
- `dotnet build src\TABCoopMod\TABCoopMod.csproj -c Release`: passed with 0 warnings and 0 errors after running the repository's documented SDK-reference extraction script.
- Game main-menu smoke check: passed. The .NET Framework 4.8.1 process loaded `ModAppDomainManager`, loaded They Are Billions v1.0.14.29, initialized `GameBridge`, and applied Harmony patches. No save was loaded.
- No separate test project exists; the assessment did not recommend test coverage.
- Original game config and deployed mod/Harmony files were restored and hash-verified after the smoke check.
- Verify the MCP project remains `net10.0` and that the pre-existing staged `src/TABCoopMod/Core/Loc.cs` change is untouched and excluded from any upgrade commit.

## Behavioral API review

The assessment reported zero API issues, including no behavioral-change notices. No API remediation is indicated for this target change; the local game-host load was separately verified by the no-save main-menu smoke test.
