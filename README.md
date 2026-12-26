<p align="center">
  <img src="assets/banner.svg" alt=".CURE: Build Better. Ship Smaller." width="100%">
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10-512BD4" alt=".NET 10">
  <img src="https://img.shields.io/badge/status-experimental-orange" alt="Status: experimental">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-0f766e" alt="License: MIT"></a>
</p>

<p align="center">
  <b>English</b> · <a href="README.id.md">Bahasa Indonesia</a> · <a href="https://github.com/yozawiratama/dotcure-docs">Documentation</a>
</p>

**DotCure (.CURE) is one command, `cure`, on top of the official .NET SDK.** It creates a project, writes the
wiring you would otherwise forget, checks it while you build, and publishes a small native program that
runs on a machine without .NET.

This is a complete API:

```csharp
var app = CureApp.Build(args);

app.MapGet("/", () => Greeting.For("Hello"));

await app.RunAsync();
```

It is still plain C# and ASP.NET Core. No new language, no new runtime, no fork.

> [!NOTE]
> Version 0.1 is an experiment. It is ready to try, not to run your business on.

## Why

- **Easy to create.** `cure generate` puts files where they belong. You never edit a registration list.
- **Simple to read.** What Cure adds sits in one `cure/` folder: C# and MSBuild files you can open, plus
  the analyzers. Plain `dotnet` commands keep working.
- **Strict to build.** A missing service or a wrong lifetime stops the build instead of surprising you in
  production. A blocked thread is flagged too, and the strict profile turns it into an error.
- **Honest to ship.** NativeAOT comes first. If your code is not ready for it, the publish fails and says
  why. It never switches mode behind your back.

## Install

You need **Git**, the **[.NET SDK 10](https://dotnet.microsoft.com/download/dotnet/10.0)**, and, for
native publishing only, a C++ linker:

| System | For `cure publish` |
|---|---|
| Windows x64 | Visual Studio or its Build Tools, with *Desktop development with C++* |
| Linux x64 (tested on Ubuntu 24.04) | `sudo apt install clang zlib1g-dev` |

Cure is not on nuget.org yet, so you build the package from this repository. Run these three commands
in the folder where you keep your projects.

**Windows** (PowerShell)

```powershell
git clone https://github.com/yozawiratama/dotcure
powershell -ExecutionPolicy Bypass -File dotcure\eng\pack.ps1
dotnet tool install --global dotcure --source .\dotcure\artifacts\feed
```

**Linux** (bash)

```bash
git clone https://github.com/yozawiratama/dotcure
bash dotcure/eng/pack.sh
dotnet tool install --global dotcure --source ./dotcure/artifacts/feed
```

Open a new terminal and check your machine:

```
cure --version
cure doctor
```

<details>
<summary><code>cure</code> is not found, or it says .NET must be installed</summary>

- Global tools live in `%USERPROFILE%\.dotnet\tools` (Windows) or `~/.dotnet/tools` (Linux). That folder
  must be on your `PATH`. On Linux: `export PATH="$PATH:$HOME/.dotnet/tools"`.
- If you installed the SDK in your own folder on Linux, say where it is:
  `export DOTNET_ROOT="$HOME/.dotnet"`.

</details>

<details>
<summary>You installed it before under its old name, <code>dotnet-cure</code></summary>

Both packages provide the command `cure`, so remove the old one before you install `dotcure`:

```
dotnet tool uninstall --global dotnet-cure
```

Your projects keep working; nothing in them has to change.

</details>

## Write your first feature

Create the project next to `dotcure`, not inside it:

```
cure new api Shop
cd Shop
cure generate feature Todo
```

You now have a `Todo/` folder with three small files. Make them yours.

`Todo/Todo.cs`

```csharp
namespace Shop;

public record Todo(int Id, string Title);

public record NewTodo(string Title);
```

`Todo/TodoService.cs`

```csharp
using System.Collections.Concurrent;

namespace Shop;

[Service(ServiceLifetime.Singleton)]
public sealed class TodoService
{
    private readonly ConcurrentDictionary<int, Todo> _items = new();
    private int _lastId;

    public IEnumerable<Todo> All() => _items.Values.OrderBy(todo => todo.Id);

    public Todo Add(string title)
    {
        var todo = new Todo(Interlocked.Increment(ref _lastId), title);
        _items[todo.Id] = todo;
        return todo;
    }
}
```

`Todo/TodoEndpoints.cs`

```csharp
namespace Shop;

[Endpoints]
public static class TodoEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/todo", (TodoService todos) => todos.All());
        app.MapPost("/todo", (NewTodo input, TodoService todos) => todos.Add(input.Title));
    }
}
```

Run it:

```
cure dev
```

Then, in a second terminal:

```powershell
# PowerShell
Invoke-RestMethod http://localhost:5000/todo -Method Post -ContentType application/json -Body '{"title":"Try Cure"}'
```

```bash
# bash
curl -X POST http://localhost:5000/todo -H 'Content-Type: application/json' -d '{"title":"Try Cure"}'
```

Open <http://localhost:5000/todo> and your item is there:

```json
[{"id":1,"title":"Try Cure"}]
```

You did not touch `Program.cs`, register a service, or write a JSON context. The build did that, in
generated code you can open and read.

**Now break it.** Delete the `[Service(...)]` line and run `cure build`. The build names what is missing
and tells you how to fix it.

## Ship it

```
cure publish --target win-x64      # on Windows
cure publish --target linux-x64    # on Linux
```

The result is a native program, a manifest of what it needs, and a size report. The machine that runs it
needs no .NET; a Linux machine does need libicu and OpenSSL, and the manifest says so.

| The sample API, without debug symbols | Size |
|---|---|
| NativeAOT, the default | 10.7 MB on Windows, 12.3 MB on Linux |
| Self-contained, small by default | 13.2 MB on Windows, 14.8 MB on Linux |
| Self-contained with plain `dotnet publish` | about 105 MB |

Code that nothing reaches is left out of the program. And code that does nothing does not get that far: an
unused variable, `using`, or private method is a warning while you work and stops `cure publish`.
Self-contained is the way out when a library cannot run as NativeAOT.

Debug symbols are written next to the program as separate, larger files. You do not have to ship them.

## What is in the box

| Command | What it does |
|---|---|
| `cure new api\|worker\|console` | A project that builds, tests, and publishes from the first minute |
| `cure new api <Name> --web svelte\|react` | The same API with a front end in one program, and a typed client written from your C# |
| `cure generate` (`cure g`) | A model, service, endpoint, or whole feature, in its place |
| `cure map` | What the program is made of, and who uses what |
| `cure dev` · `build` · `test` | The daily loop; `cure dev` restarts with `r` and quits with `q` |
| `cure add` · `cure list` | NuGet packages by short name |
| `cure publish` · `cure smoke` | A native build with a gate, then a test of the result |
| `cure upgrade` | A newer `cure/` folder for an older project, with the old one kept |
| `cure doctor` · `cure diagnostics` | What your machine is missing; what the strict rules found |

`cure help <command>` explains each one. For messages in Indonesian, set `CURE_LANG=id`.

## How it compares

HTTP on one Windows machine: 64 connections, 10 seconds, median of three runs. Runs differed by 19–34%,
so ignore small gaps.

| | Requests/second | Memory | Size |
|---|---:|---:|---:|
| Rust | 39,449 | 9.4 MB | 0.95 MB |
| **Cure, NativeAOT** | **28,794** | **28.4 MB** | **10.7 MB** |
| .NET, JIT | 25,939 | 57.2 MB | 105.5 MB |
| Go | 19,362 | 20.7 MB | 5.81 MB |

Speed and memory were measured with `--opt balanced` (12.5 MB). The size is that of today's default; two
request types timed with both had medians within 3% of each other.

Rust wins on all three, and Go is smaller. What Cure shows is that you can stay in C#, use about half the
memory of regular .NET, and ship about a tenth of the size. The programs are in
[`benchmarks/`](benchmarks).

## Not there yet

- **macOS, Alpine (musl), and Linux arm64** are not supported.
- **nuget.org:** no package yet; install from source as above.
- **Mobile, games, and WebAssembly:** nothing has been tried.
- **Independent review:** none so far. All tests are the author's own, run on one Windows machine and its
  Ubuntu under WSL.

## Learn more

The [documentation](https://github.com/yozawiratama/dotcure-docs) has step-by-step tutorials in English and
Indonesian: a larger API, a front end, a command-line tool, a background service, and publishing.

## Work on Cure itself

This part needs SDK **10.0.405 or newer** (see `global.json`).

```
dotnet build Cure.slnx
dotnet test tests/Cure.Tests/Cure.Tests.csproj
```

| Folder | Contents |
|---|---|
| `src/` | The CLI, the publish engine, analyzers, generators, and the optional `Cure.*` libraries |
| `eng/build` | The files every project receives in `cure/` |
| `templates/`, `samples/` | Project templates and reference applications |
| `tests/`, `eng/e2e*` | Unit tests and end-to-end scripts for Windows and Linux |
| `editors/vscode` | The VS Code extension: refresh on save, quick fixes, architecture panel |

Found something broken or confusing? [Open an issue](https://github.com/yozawiratama/dotcure/issues)
with the command you ran and what it printed.

## License

[MIT](LICENSE)
