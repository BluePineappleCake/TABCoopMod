# .NET Framework Version Upgrade Plan

## Upgrade Options

| Option | Selected | Why |
|--------|----------|-----|
| Upgrade Strategy | All-at-Once | The assessment covers one project with no project dependencies, so a single atomic upgrade avoids unnecessary sequencing. |
| Project Approach | In-place | The game mod is a single SDK-style project with no dependants. |
| Windows Native APIs | No Compatibility Pack | The selected .NET Framework target already includes the project's Windows Forms and GDI+ APIs; the compatibility package is unnecessary. |

### Selected Strategy
**All-at-Once** — All projects upgraded simultaneously in a single operation.  
**Rationale**: One SDK-style .NET Framework project, with no project dependencies or incompatible APIs.

## Project Group

- **Game mod**: `src/TABCoopMod/TABCoopMod.csproj` (`net46` → `net481-windows`)
- **Unchanged**: `src/TABCoopMod.Mcp/TABCoopMod.Mcp.csproj` remains `net10.0`.

### 01-upgrade-game-mod-framework: Retarget the game mod to .NET Framework 4.8.1

Update only `src/TABCoopMod/TABCoopMod.csproj` from `net46` to `net481-windows`. The project is SDK-style and WinForms-based, and the assessment found four compatible packages, no API migration issues, and no project dependants; no project-format conversion or compatibility package is needed. Leave the MCP project on `net10.0`.

The mod is injected into They Are Billions, whose documented target is .NET Framework 4.6. A successful build alone does not establish that the game host can load an assembly targeting 4.8.1, so inspect the existing loader/runtime assumptions and perform a game-load check if the local game and its reference assemblies are available. Do not modify the game executable or its runtime binaries.

**Done when**: The mod project targets `net481-windows`; the MCP project remains unchanged; dependency restore and the mod build succeed; applicable existing tests pass; runtime compatibility is verified where the game fixture is available, otherwise clearly recorded as unverified; and no unrelated or pre-staged files are included in the upgrade commit.
