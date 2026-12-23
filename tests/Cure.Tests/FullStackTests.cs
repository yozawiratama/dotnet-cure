using System.Threading.Channels;
using Cure.AutoImport;
using Cure.Cli;
using Cure.Core;
using Microsoft.CodeAnalysis;

namespace Cure.Tests;

/// <summary>CURE-FS-01: the typed client, the front end beside 'cure dev', and 'cure new --web'.</summary>
public class FullStackTests
{
    // ---- the typed client ------------------------------------------------------------------

    internal static readonly IReadOnlyList<MetadataReference> WebReferences = LoadWebReferences();

    private static IReadOnlyList<MetadataReference> LoadWebReferences()
    {
        var core = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var aspnet = Path.Combine(core, "..", "..", "Microsoft.AspNetCore.App", Path.GetFileName(core));
        Assert.True(Directory.Exists(aspnet), "the ASP.NET Core shared framework was not found next to the .NET runtime: " + aspnet);
        return Directory.EnumerateFiles(core, "*.dll").Concat(Directory.EnumerateFiles(aspnet, "*.dll"))
            .Where(IsManaged)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();

        static bool IsManaged(string path)
        {
            try { System.Reflection.AssemblyName.GetAssemblyName(path); return true; }
            catch (BadImageFormatException) { return false; }
        }
    }

    internal static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Cure.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray());
    }

    private const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Http.HttpResults;
        global using Microsoft.AspNetCore.Routing;
        """;

    private static ApiContractResult Contract(params string[] sources)
    {
        var inputs = new List<SourceInput> { new("Usings.cs", Usings) };
        // The real files that 'cure new' copies in: the test follows what ships.
        inputs.Add(new SourceInput("cure/CureLive.cs", File.ReadAllText(RepoFile("eng", "build", "CureLive.cs"))));
        for (int i = 0; i < sources.Length; i++) inputs.Add(new SourceInput($"File{i}.cs", sources[i]));
        return ApiContractWriter.Write(new AutoImportRequest
        {
            Sources = inputs,
            References = WebReferences,
            Config = new AutoImportConfig(),
            AssemblyName = "ContractProbe",
        });
    }

    private const string Start = "var app = WebApplication.CreateSlimBuilder(args).Build();\n";

    [Fact]
    public void Each_endpoint_becomes_one_typed_function()
    {
        var result = Contract(Start + """
            app.MapGet("/api/tasks", () => new List<TaskItem>());
            app.MapGet("/api/tasks/{id}", (int id) => new TaskItem(id, "x", false, null));
            app.MapPost("/api/tasks", (NewTask task) => new TaskItem(1, task.Title, false, null));
            app.MapDelete("/api/tasks/{id:int}", (int id) => { });
            app.Run();
            public record TaskItem(int Id, string Title, bool Done, DateTime? DueAt);
            public record NewTask(string Title);
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Contains("getTasks(): Promise<TaskItem[]>", result.TypeScript);
        Assert.Contains("getTasksById(id: number): Promise<TaskItem>", result.TypeScript);
        Assert.Contains("request<TaskItem>('GET', `/api/tasks/${encodeURIComponent(String(id))}`, undefined, undefined)", result.TypeScript);
        Assert.Contains("postTasks(task: NewTask): Promise<TaskItem>", result.TypeScript);
        Assert.Contains("request<TaskItem>('POST', `/api/tasks`, undefined, task)", result.TypeScript);
        Assert.Contains("deleteTasksById(id: number): Promise<void>", result.TypeScript);
        // Property names follow what the server writes: camelCase.
        Assert.Contains("export interface TaskItem {\n  id: number;\n  title: string;\n  done: boolean;\n  dueAt: string | null;\n}", result.TypeScript);
    }

    [Fact]
    public void Simple_parameters_outside_the_address_become_the_query()
    {
        var result = Contract(Start + """
            app.MapGet("/api/tasks", (bool? done, int page, string? search) => new List<string>());
            app.MapGet("/api/all", (int limit = 10) => new List<string>());
            app.Run();
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Contains("getTasks(query: { done?: boolean; page: number; search?: string }): Promise<string[]>", result.TypeScript);
        Assert.Contains("getAll(query: { limit?: number } = {}): Promise<string[]>", result.TypeScript);
    }

    [Fact]
    public void What_the_server_supplies_itself_is_not_a_parameter_of_the_client()
    {
        var result = Contract(Start + """
            app.MapGet("/api/time", (IClock clock, HttpContext context, CancellationToken ct) => clock.Now);
            app.MapPost("/api/tasks", (NewTask task, IClock clock) => task);
            app.Run();
            public interface IClock { DateTimeOffset Now { get; } }
            public record NewTask(string Title);
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Contains("getTime(): Promise<string>", result.TypeScript);
        Assert.Contains("postTasks(task: NewTask): Promise<NewTask>", result.TypeScript);
    }

    [Fact]
    public void A_group_with_a_literal_prefix_is_followed()
    {
        var result = Contract(Start + """
            var tasks = app.MapGroup("/api").MapGroup("tasks");
            tasks.MapGet("/", () => "all");
            tasks.MapGet("{id}", (Guid id) => "one");
            app.Run();
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Contains("request<string>('GET', `/api/tasks`", result.TypeScript);
        Assert.Contains("getTasksById(id: string): Promise<string>", result.TypeScript);
    }

    [Fact]
    public void An_address_that_cannot_be_read_is_reported_and_left_out_never_guessed()
    {
        var result = Contract(Start + """
            string name = args.Length > 0 ? args[0] : "x";
            app.MapGet("/api/" + name, () => "dynamic");
            Extra.Map(app.MapGroup("/api/extra"));
            app.MapGet("/api/known", () => "known");
            app.Run();
            public static class Extra
            {
                public static void Map(RouteGroupBuilder group) => group.MapGet("/inside", () => "inside");
            }
            """);

        Assert.False(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Id == ApiContractWriter.NotConstant && d.Severity == LaiSeverity.Warning && d.File == "File0.cs" && d.Line == 3);
        Assert.Contains(result.Diagnostics, d => d.Id == ApiContractWriter.UnknownPrefix && d.Message.Contains("/inside"));
        Assert.Contains("getKnown()", result.TypeScript);
        Assert.DoesNotContain("dynamic", result.TypeScript);
        Assert.DoesNotContain("nside", result.TypeScript);
    }

    [Fact]
    public void Two_endpoints_with_the_same_client_name_stop_the_build()
    {
        var result = Contract(Start + """
            app.MapGet("/api/tasks/{id}", (int id) => "a");
            app.MapGet("/api/tasks/by-id", () => "b");
            app.Run();
            """);

        // Both would be getTasksById. Picking one would be a guess.
        Assert.True(result.HasErrors);
        var clash = Assert.Single(result.Diagnostics, d => d.Id == ApiContractWriter.NameClash);
        Assert.Contains("getTasksById", clash.Message);
    }

    [Fact]
    public void Types_are_translated_and_what_cannot_be_known_is_unknown()
    {
        var result = Contract(Start + """
            app.MapGet("/api/shape", () => new Shape(1, 2, 3m, Level.High, new[] { "a" }, new(), new(), null, new Inner("x"), "secret", "n", Guid.Empty, new object()));
            app.MapGet("/api/result", IResult () => Results.Ok(1));
            app.MapGet("/api/typed", () => TypedResults.Ok(new Inner("x")));
            app.MapGet("/api/union/{id}", Results<Ok<Inner>, NotFound> (int id) => TypedResults.NotFound());
            app.MapGet("/api/async", async Task<Inner> () => { await Task.Yield(); return new Inner("x"); });
            app.MapGet("/api/none", () => TypedResults.NoContent());
            app.Run();
            public enum Level { Low, High }
            public record Inner(string Name);
            public record Shape(int Count, long Big, decimal Price, Level Level, string[] Tags, List<Inner> Items, Dictionary<string, int> Scores, Inner? Maybe, Inner Sure,
                [property: System.Text.Json.Serialization.JsonIgnore] string Hidden,
                [property: System.Text.Json.Serialization.JsonPropertyName("display_name")] string Display,
                Guid Key, object Anything);
            """);

        Assert.Empty(result.Diagnostics);
        string ts = result.TypeScript;
        Assert.Contains("  count: number;\n  big: number;\n  price: number;\n  level: number;\n  tags: string[];\n  items: Inner[];\n  scores: Record<string, number>;\n  maybe: Inner | null;\n  sure: Inner;\n  display_name: string;\n  key: string;\n  anything: unknown;\n}", ts);
        Assert.DoesNotContain("hidden", ts);
        Assert.Contains("getResult(): Promise<unknown>", ts);
        Assert.Contains("cannot be known at build time", ts);
        Assert.Contains("getTyped(): Promise<Inner>", ts);
        Assert.Contains("getUnionById(id: number): Promise<Inner>", ts);
        Assert.Contains("getAsync(): Promise<Inner>", ts);
        Assert.Contains("getNone(): Promise<void>", ts);
    }

    [Fact]
    public void A_publication_becomes_a_subscription_and_cures_own_files_are_not_part_of_the_api()
    {
        var result = Contract(
            "// <auto-generated/>\ninternal static class Own { public static void Map(WebApplication app) => app.MapGet(\"/own\", () => \"x\"); }",
            Start + """
            var feed = app.Publish<Note>("/live/notes");
            app.MapPost("/api/notes", (Note note) => { feed.Send(note); return note; });
            app.Run();
            public record Note(string Text);
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Contains("notes(onItem: (item: Note) => void, onConnect?: () => void): () => void", result.TypeScript);
        Assert.Contains("subscribe<Note>('/live/notes', onItem, onConnect)", result.TypeScript);
        Assert.DoesNotContain("/own", result.TypeScript);
        Assert.Equal(new[] { "POST /api/notes -> postNotes", "LIVE /live/notes -> notes" }, result.Entries);
    }

    [Fact]
    public void The_client_does_not_depend_on_the_order_of_the_files()
    {
        string a = Start + "app.MapGet(\"/api/b\", () => new B(1)); Other.Map(app); app.Run();\npublic record B(int X);";
        string b = "public static class Other { public static void Map(WebApplication app) => app.MapGet(\"/api/a\", () => new A(\"x\")); }\npublic record A(string Y);";

        var first = Contract(a, b);
        var second = ApiContractWriter.Write(new AutoImportRequest
        {
            Sources = new[]
            {
                new SourceInput("File1.cs", b), new SourceInput("File0.cs", a), new SourceInput("Usings.cs", Usings),
                new SourceInput("cure/CureLive.cs", File.ReadAllText(RepoFile("eng", "build", "CureLive.cs"))),
            },
            References = WebReferences,
            Config = new AutoImportConfig(),
            AssemblyName = "ContractProbe",
        });

        Assert.Contains("getA()", first.TypeScript);
        Assert.Equal(first.TypeScript, second.TypeScript);
    }

    [Theory]
    [InlineData("GET", "/", "getRoot")]
    [InlineData("GET", "/api", "getRoot")]
    [InlineData("GET", "/api/tasks", "getTasks")]
    [InlineData("PUT", "/api/tasks/{id}/done", "putTasksByIdDone")]
    [InlineData("DELETE", "/api/task-lists/{listId:guid}", "deleteTaskListsByListId")]
    [InlineData("GET", "/files/{*path}", "getFilesByPath")]
    public void Endpoint_names_follow_the_address(string verb, string route, string expected) =>
        Assert.Equal(expected, ApiContractWriter.EndpointName(verb, route));

    [Theory]
    [InlineData("/live/tasks", "tasks")]
    [InlineData("/live/task-list/changes", "taskListChanges")]
    [InlineData("/ticker", "ticker")]
    public void Publication_names_follow_the_address(string route, string expected) =>
        Assert.Equal(expected, ApiContractWriter.FeedName(route));

    // ---- the build's call: cure api resolve ------------------------------------------------

    private static (string Rsp, string Out, string Source) ApiProject(string program)
    {
        var dir = Directory.CreateTempSubdirectory("cure-api-").FullName;
        string source = Path.Combine(dir, "Program.cs"), usings = Path.Combine(dir, "Usings.cs"), output = Path.Combine(dir, "web", "src", "cure.gen.ts");
        File.WriteAllText(source, program);
        File.WriteAllText(usings, Usings);
        var lines = new List<string> { "out=" + output, "assembly=Probe", "src=" + source, "src=" + usings, "src=" + RepoFile("eng", "build", "CureLive.cs") };
        lines.AddRange(WebReferences.Select(r => "ref=" + r.Display));
        string rsp = Path.Combine(dir, "cure-api.rsp");
        File.WriteAllLines(rsp, lines);
        return (rsp, output, source);
    }

    private static async Task<(int Code, string Console)> Resolve(string rsp)
    {
        // The command writes its diagnostics to the real standard output, as MSBuild expects.
        var captured = new StringWriter();
        var original = Console.Out;
        Console.SetOut(captured);
        try
        {
            int code = await CliApp.RunAsync(new[] { "api", "resolve", "--rsp", rsp, "--verbose" }, new CureConsole(new StringWriter(), new StringWriter()));
            return (code, captured.ToString());
        }
        finally { Console.SetOut(original); }
    }

    [Fact]
    public async Task The_client_is_only_worked_out_again_when_something_it_is_made_from_changed()
    {
        var (rsp, output, source) = ApiProject(Start + "app.MapGet(\"/api/one\", () => \"1\"); app.Run();");
        try
        {
            var first = await Resolve(rsp);
            Assert.Equal(ExitCodes.Ok, first.Code);
            Assert.Contains("getOne()", File.ReadAllText(output));
            Assert.DoesNotContain("api: unchanged", first.Console);

            var second = await Resolve(rsp);
            Assert.Contains("api: unchanged", second.Console);

            // The C# changed: the remembered result must not be used.
            File.WriteAllText(source, Start + "app.MapGet(\"/api/two\", () => \"2\"); app.Run();");
            var third = await Resolve(rsp);
            Assert.DoesNotContain("api: unchanged", third.Console);
            Assert.Contains("getTwo()", File.ReadAllText(output));
            Assert.DoesNotContain("getOne()", File.ReadAllText(output));

            // The client was deleted or edited by hand: it is written again.
            File.WriteAllText(output, "// edited by hand");
            await Resolve(rsp);
            Assert.Contains("getTwo()", File.ReadAllText(output));
        }
        finally { Directory.Delete(Path.GetDirectoryName(rsp)!, recursive: true); }
    }

    [Fact]
    public async Task A_warning_is_repeated_on_every_build_and_an_error_writes_nothing()
    {
        var (rsp, output, source) = ApiProject(Start + "string n = args[0]; app.MapGet(\"/api/\" + n, () => \"x\"); app.Run();");
        try
        {
            var first = await Resolve(rsp);
            var second = await Resolve(rsp);
            Assert.Equal(ExitCodes.Ok, second.Code);
            Assert.Contains("warning CAP0001", first.Console);
            Assert.Contains("warning CAP0001", second.Console);

            File.Delete(output);
            File.WriteAllText(source, Start + "app.MapGet(\"/api/a/{id}\", (int id) => \"x\"); app.MapGet(\"/api/a/by-id\", () => \"y\"); app.Run();");
            var clash = await Resolve(rsp);
            Assert.Equal(ExitCodes.Failure, clash.Code);
            Assert.Contains("error CAP0003", clash.Console);
            Assert.False(File.Exists(output), "a client with a guessed name must not be written");
        }
        finally { Directory.Delete(Path.GetDirectoryName(rsp)!, recursive: true); }
    }

    // ---- cure dev with a front end -----------------------------------------------------------

    [Theory]
    [InlineData("[web]   ➜  Local:   http://localhost:5173/", "http://localhost:5173/")]
    [InlineData("[web] Local: https://127.0.0.1:5174/app", "https://127.0.0.1:5174/app")]
    // What Vite really prints through a pipe: colour codes, and the port in bold.
    [InlineData("[web]   \u001b[32m➜\u001b[39m  \u001b[1mLocal\u001b[22m:   \u001b[36mhttp://localhost:\u001b[1m5173\u001b[22m/\u001b[39m", "http://localhost:5173/")]
    [InlineData("  ➜  Local:   http://localhost:5173/", null)]                 // not from the front end
    [InlineData("[web]   ➜  Local:   http://evil.example/", null)]            // not this machine
    [InlineData("[web]   ➜  Local:   file:///c:/windows", null)]
    [InlineData("[web]   ➜  Network: http://192.168.1.5:5173/", null)]
    public void Only_a_local_address_printed_by_the_front_end_is_taken(string line, string? expected) =>
        Assert.Equal(expected, DevSession.WebUrl(line));

    [Fact]
    public async Task The_front_end_starts_after_the_application_listens_and_stops_with_it()
    {
        var lines = new List<string>();
        string? given = null;
        bool webStopped = false;
        using var stop = new CancellationTokenSource();

        var run = DevSession.WithFrontEndAsync(
            async (onLine, ct) =>
            {
                onLine("building...");
                onLine("Now listening on: http://localhost:5000");
                onLine("Now listening on: https://localhost:5001"); // a second address starts nothing more
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            },
            async (api, onLine, ct) =>
            {
                given = api;
                onLine("  ➜  Local:   http://localhost:5173/");
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { await Task.Delay(200, CancellationToken.None); webStopped = true; }
                return 0;
            },
            line => { lock (lines) lines.Add(line); }, stop.Token);

        for (int i = 0; i < 200 && given is null; i++) await Task.Delay(10);
        Assert.Equal("http://localhost:5000/", given);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        // An orphaned dev server would keep its port: the call returns only after it stopped.
        Assert.True(webStopped, "the front end was still running when the session returned");
        Assert.Single(lines, l => l.StartsWith("[web]", StringComparison.Ordinal));
        Assert.Equal("http://localhost:5173/", DevSession.WebUrl(lines.Single(l => l.StartsWith("[web]", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task The_front_end_is_stopped_when_the_application_ends_on_its_own()
    {
        bool webStopped = false;
        int code = await DevSession.WithFrontEndAsync(
            async (onLine, ct) =>
            {
                onLine("Now listening on: http://localhost:5000");
                await Task.Delay(100, ct);
                return 3;
            },
            async (_, _, ct) =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { webStopped = true; }
                return 0;
            },
            _ => { }, CancellationToken.None);

        Assert.Equal(3, code);
        Assert.True(webStopped);
    }

    [Fact]
    public async Task With_a_front_end_the_o_key_opens_the_page_not_the_api()
    {
        var opened = new List<string>();
        var keys = Channel.CreateUnbounded<char>();
        var output = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool pageShown = false;

        var session = DevSession.RunAsync("Site",
            (onLine, ct) => DevSession.WithFrontEndAsync(
                async (appLine, appCt) =>
                {
                    appLine("Now listening on: http://localhost:5000");
                    await Task.Delay(Timeout.Infinite, appCt);
                    return 0;
                },
                async (_, webLine, webCt) =>
                {
                    webLine("  ➜  Local:   http://localhost:5173/");
                    pageShown = true;
                    await Task.Delay(Timeout.Infinite, webCt);
                    return 0;
                },
                onLine, ct),
            ct => keys.Reader.ReadAsync(ct).AsTask(), opened.Add, new CureConsole(output, new StringWriter()), timeout.Token);

        for (int i = 0; i < 400 && !pageShown; i++) await Task.Delay(10);
        await Task.Delay(50);
        await keys.Writer.WriteAsync('o');
        for (int i = 0; i < 400 && opened.Count == 0; i++) await Task.Delay(10);
        await keys.Writer.WriteAsync('q');

        Assert.Equal(ExitCodes.Ok, await session);
        Assert.Equal(new[] { "http://localhost:5173/" }, opened);
        Assert.Contains("-> http://localhost:5173/", output.ToString());
    }

    // ---- cure new --web ----------------------------------------------------------------------

    private static async Task<(int Code, string Out, string Err)> Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = await CliApp.RunAsync(args, new CureConsole(o, e));
        return (code, o.ToString(), e.ToString());
    }

    [Theory]
    [InlineData("svelte", "App.svelte")]
    [InlineData("react", "App.tsx")]
    public async Task New_with_a_front_end_creates_the_page_the_endpoints_and_the_publication(string framework, string page)
    {
        var dir = Path.Combine(Directory.CreateTempSubdirectory("cure-fs-").FullName, "Site");
        try
        {
            var (code, _, err) = await Run("new", "api", "My.Site", "--output", dir, "--web", framework);

            Assert.True(code == ExitCodes.Ok, err);
            Assert.True(File.Exists(Path.Combine(dir, "web", "package.json")));
            Assert.True(File.Exists(Path.Combine(dir, "web", "vite.config.ts")));
            Assert.Contains("My.Site", File.ReadAllText(Path.Combine(dir, "web", "src", page)));
            string program = File.ReadAllText(Path.Combine(dir, "Program.cs"));
            Assert.Contains("app.Publish<Message>(\"/live/messages\")", program);
            Assert.Contains("\"/api/greeting\"", program);
            Assert.Contains("namespace My.Site;", File.ReadAllText(Path.Combine(dir, "Message.cs")));
            Assert.True(File.Exists(Path.Combine(dir, "cure", "Cure.Web.targets")));
            Assert.Contains("Cure.Web.targets", File.ReadAllText(Path.Combine(dir, "My.Site.csproj")));
            // npm never sees the project name: a package name may not have capitals or dots at will.
            Assert.Contains("\"name\": \"web\"", File.ReadAllText(Path.Combine(dir, "web", "package.json")));
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true); }
    }

    [Fact]
    public async Task New_without_the_option_has_no_front_end()
    {
        var dir = Path.Combine(Directory.CreateTempSubdirectory("cure-fs-").FullName, "Api");
        try
        {
            var (code, _, _) = await Run("new", "api", "Api", "--output", dir);
            Assert.Equal(ExitCodes.Ok, code);
            Assert.False(Directory.Exists(Path.Combine(dir, "web")));
            Assert.DoesNotContain("Publish", File.ReadAllText(Path.Combine(dir, "Program.cs")));
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true); }
    }

    [Theory]
    [InlineData("api", "angular", "svelte, react")]
    [InlineData("worker", "svelte", "needs an api project")]
    [InlineData("api", "..\\..\\evil", "svelte, react")]
    public async Task New_refuses_a_front_end_it_does_not_have(string kind, string framework, string expected)
    {
        var dir = Path.Combine(Directory.CreateTempSubdirectory("cure-fs-").FullName, "X");
        try
        {
            var (code, _, err) = await Run("new", kind, "X", "--output", dir, "--web", framework);
            Assert.Equal(ExitCodes.Usage, code);
            Assert.Contains(expected, err);
            Assert.False(Directory.Exists(dir), "nothing may be created when the request is refused");
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true); }
    }

    [Fact]
    public async Task The_build_command_for_the_client_is_documented_but_not_listed()
    {
        var (_, general, _) = await Run("help");
        Assert.DoesNotContain("api resolve", general);
        var (code, own, _) = await Run("api", "--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("cure.gen.ts", own);
    }
}
