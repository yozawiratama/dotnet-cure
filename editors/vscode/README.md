# DotCure for VS Code (experimental)

Save a file and the editor knows it: imports, services, and JSON types are refreshed without a build.
Mistakes come with a one-click fix, and a panel shows how your program fits together. The `cure` CLI does
the work; this extension calls it.

## Prerequisites

- `cure` is installed and on PATH (`cure --version`). If it is not, set `cure.path` to its full path.
- The C# extension (`ms-dotnettools.csharp`) for IntelliSense, `CURE*` quick fixes, and debugging.
- The project was built once.

## What you get

| Where | What |
|---|---|
| After a save | AutoImport, services, and JSON types refreshed; `LAI*` and `CWI*` findings in Problems |
| Light bulb | Use `await`, return `Task`, register or create a missing service, add the `using` you pick |
| Mouse on a finding | What it means and what to do |
| DotCure icon on the side | The Architecture panel: endpoints, workers, services, models, who uses what, and a drawing of one flow |
| Above services, models, and endpoints | *used by N* and *show flow* |
| Explorer, right-click a folder | Generate a model, service, endpoint, worker, command, or feature |
| Top right of a `.cs` file | Run with `cure dev`, or debug |
| Command Palette, `Cure:` prefix | New project, Add package, Build, Test, Diagnostics, Publish, Smoke, Upgrade, Doctor |
| Left side of the status bar | Project, target (RID), and mode. Click to change the target |
| Problems panel | `CURE*`, `LAI*`, `IL*`, `CS*`, `CA*` findings from `cure` output, clickable to the line |
| Explorer, right-click `cure-publish.json` | Show publish report |
| `.cs` files | Snippets starting with `cure-` |
| `cure.json` files | Completion and key descriptions |

## Settings

- `cure.path`: the `cure` command or its path.
- `cure.target`: RID for publish. Empty means you are asked.
- `cure.mode`: `native` (default), `self-contained`, `framework-dependent`.
- `cure.allowFallback`: off by default. The mode never drops silently.
- `cure.refreshOnSave`: on by default. Off means the editor changes at the next build.
- `cure.codeLens`: on by default. The lines above services, models, and endpoints.
- `cure.language`: `auto` (default), `en`, or `id`. `auto` follows the VS Code display language:
  Indonesian when VS Code is Indonesian, English otherwise. The extension passes the same choice to
  the CLI through `CURE_LANG`.

## Limits

- When a `.cs` file appears or goes, the extension gives the `.csproj` a new date (never new content), because
  the C# extension does not notice new files on its own. Skipped when C# Dev Kit is installed.
- The map shows what is written in the code, not what a package registers while the program runs.
- Runs only in a trusted folder: building a project runs its code.
- Tested in VS Code on Windows only. The extension has no Windows-specific code, but it has not
  been run on Linux or macOS.

## Packaging and testing

```
node --test test/*.test.js
pwsh ../../eng/test-vscode.ps1 -Workspace <a Cure project with Bad.cs>
pwsh ../../eng/test-vscode.ps1 -Suite live -Workspace <an api with 'cure g feature Todo', built> -Extensions <folder with the C# extension>
npx @vscode/vsce package --no-dependencies
code --install-extension dotcure-0.1.0.vsix
```
