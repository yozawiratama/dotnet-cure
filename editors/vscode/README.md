# .NET Cure for VS Code (experimental)

A thin extension on top of the `cure` CLI. The CLI does all the work; the extension calls it, puts
its diagnostics in the Problems panel, and shows the publish manifest.

## Prerequisite

`cure` is installed and on PATH (`cure --version`). If it is not, set `cure.path` to its full path.

## What you get

| Where | What |
|---|---|
| Command Palette, `Cure:` prefix | New project, Build, Test, Dev, Diagnostics, Publish, Smoke, Doctor |
| Left side of the status bar | Project, target (RID), and mode. Click to change the target |
| Problems panel | `CURE*`, `LAI*`, `IL*`, `CS*`, `CA*` findings from `cure` output, clickable to the line |
| Explorer, right-click `cure-publish.json` | Show publish report |
| `.cs` files | Snippets `cure-taskscope`, `cure-taskscope-options`, `cure-channel`, `cure-buffer`, `cure-smoke` |
| `cure.json` files | Completion and key descriptions |

## Settings

- `cure.path`: the `cure` command or its path.
- `cure.target`: RID for publish. Empty means you are asked.
- `cure.mode`: `native` (default), `self-contained`, `framework-dependent`.
- `cure.allowFallback`: off by default. The mode never drops silently.
- `cure.language`: `auto` (default), `en`, or `id`. `auto` follows the VS Code display language:
  Indonesian when VS Code is Indonesian, English otherwise. The extension passes the same choice to
  the CLI through `CURE_LANG`.

## Limits

- Not a replacement for C# Dev Kit: no IntelliSense, debugging, or code navigation comes from this extension.
- AutoImport is not integrated with the editor; how it behaves next to C# Dev Kit is untested.
- The Problems panel is filled from the last command's output, not from analysis as you type.
- Tested in VS Code on Windows only. The extension has no Windows-specific code, but it has not
  been run on Linux or macOS.

## Packaging and testing

```
node --test test/logic.test.js
pwsh ../../eng/test-vscode.ps1 -Workspace <a Cure project with Bad.cs>
npx @vscode/vsce package --no-dependencies
code --install-extension dotnet-cure-0.1.0.vsix
```
