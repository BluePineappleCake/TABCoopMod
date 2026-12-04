# .NET Version Upgrade

## Confirmed parameters

- Target framework: `net481-windows` (confirmed after assessment)
- Scope: `C:\dev\privat\TABCoopMod\src\TABCoopMod\TABCoopMod.csproj`
- Assessment mode: `projects`
- Flow mode: `guided`
- Working branch: `english-ui` (use the current branch; do not create or switch branches)
- Commit strategy: single commit at end (the selected All-at-Once strategy has one implementation task)

## Constraints

- Do not change `src\TABCoopMod.Mcp\TABCoopMod.Mcp.csproj`; it remains `net10.0`.
- Do not add `Microsoft.Windows.Compatibility`; the selected .NET Framework target already includes the project's WinForms/GDI+ APIs.
- Do not modify or include the pre-existing staged change in `src\TABCoopMod\Core\Loc.cs` in any upgrade commit.
- Stage and commit only files changed for a completed upgrade task.

## Upgrade Options

### Strategy
- Upgrade Strategy: All-at-Once

### Project Structure
- Project Approach: In-place

### Compatibility
- Windows Native APIs: No Compatibility Pack

## Strategy
**Selected**: All-at-Once
**Rationale**: The assessment covers one SDK-style project with no project dependencies, so a single atomic framework retarget is appropriate.

### Execution Constraints
- Keep the change limited to the game mod project; the MCP server remains on `net10.0`.
- The project is already SDK-style, so do not add a project-format conversion task.
- Validate the .NET Framework 4.8.1 target with a restore and build, then run any applicable existing tests.
- Commit the source change once after validation, staging only task-owned files and preserving the pre-staged `Loc.cs` change.
