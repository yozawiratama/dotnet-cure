using System.Text.Json;
using Cure.AutoImport;
using Cure.Cli;
using Cure.Core;

namespace Cure.Tests;

/// <summary>IDE-01: 'cure map', and the refresh the editor asks for.</summary>
public class ArchitectureTests
{
    private const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        """;

    private static ArchitectureMap Map(params string[] sources)
    {
        var inputs = new List<SourceInput>
        {
            new("Usings.cs", Usings),
            new("cure/CureWire.cs", File.ReadAllText(FullStackTests.RepoFile("eng", "build", "CureWire.cs"))),
            new("Start.cs", "static class Start { static object Go(string[] args) => CureApp.Build(args); }"),
        };
        for (int i = 0; i < sources.Length; i++) inputs.Add(new SourceInput($"File{i}.cs", sources[i]));
        return WiringWriter.Map(new AutoImportRequest { Sources = inputs, References = FullStackTests.WebReferences, Config = new AutoImportConfig(), AssemblyName = "Shop" });
    }

    private const string Shop = """
        namespace Shop;
        public record Todo(int Id, string Title);
        public record NewTodo(string Title);
        public interface IStore { List<Todo> All(); }
        [Service<IStore>(ServiceLifetime.Singleton)]
        public class SqlStore : IStore { public List<Todo> All() => []; }
        [Service(ServiceLifetime.Scoped)]
        public class TodoService(IStore store, HttpClient http) { public List<Todo> All() => store.All(); object O => http; }
        [Service(ServiceLifetime.Scoped)]
        public class Nobody { }
        [Endpoints]
        public static class TodoEndpoints
        {
            public static void Map(IEndpointRouteBuilder app)
            {
                var group = app.MapGroup("/api").MapGroup("todo");
                group.MapGet("/{id:int}", async Task<List<Todo>> (int id, TodoService service, CancellationToken ct) => service.All());
                group.MapPost("/", (NewTodo todo, TodoService service) => TypedResults.Ok(new Todo(1, todo.Title)));
            }
        }
        [Worker]
        public class Cleaner(IStore store) : BackgroundService { protected override Task ExecuteAsync(CancellationToken t) => Task.FromResult(store); }
        """;

    [Fact]
    public void An_endpoint_leads_to_its_service_and_on_to_the_storage()
    {
        var map = Map(Shop);
        Assert.Empty(map.Notes);
        Assert.Equal(new[] { "POST /api/todo", "GET /api/todo/{id:int}" }, map.Endpoints.Select(e => e.Verb + " " + e.Route));

        var get = map.Endpoints[1];
        Assert.Equal(("File0.cs", 17, "TodoEndpoints", "List<Todo>"), (get.File, get.Line, get.Group, get.Returns));
        Assert.Equal("int id", Assert.Single(get.Takes));
        var service = map.Services.Single(s => s.Id == Assert.Single(get.Needs).Id);
        Assert.Equal(("TodoService", "scoped", 8), (service.Name, service.Lifetime, service.Line));

        Assert.Equal(new[] { "found", "outside" }, service.Needs.Select(n => n.State));
        var store = map.Services.Single(s => s.Id == service.Needs[0].Id);
        Assert.Equal(("IStore", "SqlStore", "singleton", 6), (store.Name, store.Implementation, store.Lifetime, store.Line));
        Assert.Equal(new[] { "service:Shop.TodoService", "worker:Shop.Cleaner" }, store.UsedBy);
        Assert.Empty(map.Services.Single(s => s.Name == "Nobody").UsedBy);
    }

    [Fact]
    public void A_class_on_post_is_the_body_unless_something_registers_it()
    {
        var post = Map(Shop).Endpoints[0];
        Assert.Equal("NewTodo todo", Assert.Single(post.Takes));
        Assert.Equal("TodoService", Assert.Single(post.Needs).Type);
        Assert.Equal(new[] { "model:Shop.NewTodo", "model:Shop.Todo" }, post.Models);
    }

    [Fact]
    public void Models_know_their_members_and_who_uses_them()
    {
        var todo = Map(Shop).Models.Single(m => m.Name == "Todo");
        Assert.Equal(("record", 2), (todo.Kind, todo.Line));
        Assert.Equal(new[] { "int Id", "string Title" }, todo.Members);
        Assert.Contains("service:Shop.TodoService", todo.UsedBy);
        Assert.Equal(2, todo.UsedBy.Count(u => u.StartsWith("endpoint:", StringComparison.Ordinal)));
    }

    [Fact]
    public void What_cannot_be_read_is_named_not_left_out()
    {
        var map = Map("""
            namespace Shop;
            public interface ICake { }
            public static class E
            {
                public static void Go(IEndpointRouteBuilder app, string address, RouteGroupBuilder group, IServiceCollection services, ServiceDescriptor d)
                {
                    app.MapGet(address, () => 1);
                    group.MapGet("/inside", () => 2);
                    app.MapMethods("/any", new[] { "HEAD" }, () => 3);
                    services.Add(d);
                    app.MapDelete("/cake", (ICake cake) => 4);
                }
            }
            """);
        Assert.Equal(new[] { (string?)"/cake", null, null }, map.Endpoints.Select(e => e.Route));
        Assert.Contains(map.Endpoints, e => e.Source == "address");
        // With an unreadable registration nobody can say that ICake is missing.
        Assert.Equal("outside", Assert.Single(map.Endpoints[0].Needs).State);
        foreach (int line in new[] { 7, 8, 9, 10 }) Assert.Contains(map.Notes, n => n.Line == line);
    }

    [Fact]
    public void A_missing_service_and_a_circle_do_not_stop_the_map()
    {
        var map = Map("""
            namespace Shop;
            public interface IGone { }
            [Service(ServiceLifetime.Scoped)] public class A(B b, IGone gone) { object O => (b, gone); }
            [Service(ServiceLifetime.Scoped)] public class B(A a) { object O => a; }
            """);
        Assert.Contains(map.Services.Single(s => s.Name == "A").Needs, n => n is { Type: "IGone", State: "missing", Id: null });
        Assert.Contains(map.Notes, n => n.Id == WiringWriter.Missing);
        Assert.Contains(map.Notes, n => n.Id == WiringWriter.Cycle);
    }

    [Fact]
    public void Half_written_code_still_gives_a_map()
    {
        var map = Map(Shop, "namespace Shop; public class Broken { void M( { app.MapGet(\"/x\", ( => ");
        Assert.Equal(2, map.Endpoints.Count(e => e.Route!.StartsWith("/api", StringComparison.Ordinal)));
    }

    // ---- the project on disk -----------------------------------------------------------------

    private sealed class OnDisk : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("cure-map-").FullName;
        public string Obj => Path.Combine(Root, "obj", "Debug", "net10.0");
        public string Wiring => Path.Combine(Obj, "CureWiring.g.cs");
        public string Imports => Path.Combine(Obj, "CureAutoImports.g.cs");
        public ProjectInputs Inputs => new(Path.Combine(Root, "Shop.csproj"));

        public OnDisk(string body = "")
        {
            Write("Shop.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><DefaultItemExcludes>$(DefaultItemExcludes);artifacts\\**;tests\\**</DefaultItemExcludes></PropertyGroup>{body}</Project>");
            Write("cure.json", File.ReadAllText(FullStackTests.RepoFile("templates", "api", "cure.json")).Replace("__AUTOIMPORT__", "true", StringComparison.Ordinal));
            Write("Usings.cs", Usings);
            Write("Program.cs", "CureApp.Build(args);");
            Write("Mark.cs", File.ReadAllText(FullStackTests.RepoFile("eng", "build", "CureWire.cs")));
            Write("Shop.cs", Shop);
            var common = new[] { "Usings.cs", "Program.cs", "Mark.cs", "Shop.cs" }.Select(f => "src=" + Path.Combine(Root, f))
                .Concat(FullStackTests.WebReferences.Select(r => "ref=" + r.Display)).ToArray();
            Write("obj/Debug/net10.0/cure-wire.rsp", string.Join('\n', common.Prepend("assembly=Shop").Prepend("out=" + Wiring)));
            Write("obj/Debug/net10.0/cure-autoimport.rsp", string.Join('\n', common.Prepend("config=" + Path.Combine(Root, "cure.json")).Prepend("mode=strict").Prepend("assembly=Shop").Prepend("out=" + Imports)));
        }

        public void Write(string name, string text)
        {
            string path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public (int Code, string Out, string Err) Cure(params string[] args)
        {
            var o = new StringWriter();
            var e = new StringWriter();
            int code = CliApp.RunAsync(args.Append("--project").Append(Root).ToArray(), new CureConsole(o, e) { Interactive = false }).GetAwaiter().GetResult();
            return (code, o.ToString(), e.ToString());
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [Fact]
    public void The_map_prints_as_a_tree_and_can_be_narrowed()
    {
        using var p = new OnDisk();
        var (code, text, _) = p.Cure("map");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("  GET /api/todo/{id:int} (int id) -> List<Todo>  Shop.cs:17\n      TodoService (scoped)\n        IStore -> SqlStore (singleton)", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("not used by anything on this map", text, StringComparison.Ordinal);

        Assert.DoesNotContain("Cleaner", p.Cure("map", "newtodo").Out, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Usage, p.Cure("map", "Zebra").Code);
        Assert.Equal(2, JsonDocument.Parse(p.Cure("map", "--json").Out).RootElement.GetProperty("endpoints").GetArrayLength());
    }

    [Fact]
    public void A_project_that_was_never_built_or_was_copied_asks_for_a_build()
    {
        using var p = new OnDisk();
        using var copy = new OnDisk();
        copy.Write("obj/Debug/net10.0/cure-wire.rsp", File.ReadAllText(Path.Combine(p.Obj, "cure-wire.rsp")));
        File.Delete(Path.Combine(copy.Obj, "cure-autoimport.rsp"));
        var (code, _, err) = copy.Cure("map");
        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains("run 'cure build' once", err, StringComparison.Ordinal);

        var answer = EditorCommand.Refresh(copy.Inputs, "1");
        Assert.False(answer.Built);
        Assert.False(File.Exists(p.Wiring)); // the other project's folder was not touched
    }

    [Fact]
    public void A_refresh_sees_new_files_and_leaves_no_stamp_a_build_would_trust()
    {
        using var p = new OnDisk();
        Assert.Equal(2, EditorCommand.Refresh(p.Inputs, "1").Changed.Count);
        File.WriteAllText(p.Imports + ".stamp", "from a build");
        File.WriteAllText(Path.Combine(p.Obj, "cure-wire.rsp.stamp"), "from a build");

        p.Write("New/Clock.cs", "namespace Shop; [Service(ServiceLifetime.Singleton)] public class Clock { public Regex Text => new(string.Empty); }");
        p.Write("tests/Ignored.cs", "namespace Shop; [Service(ServiceLifetime.Singleton)] public class Ignored { }");
        p.Write("obj/Ignored2.cs", "namespace Shop; [Service(ServiceLifetime.Singleton)] public class Ignored2 { }");
        var answer = EditorCommand.Refresh(p.Inputs, "2");
        Assert.Empty(answer.Diagnostics);
        Assert.Contains("global using global::System.Text.RegularExpressions;", File.ReadAllText(p.Imports), StringComparison.Ordinal);
        string wiring = File.ReadAllText(p.Wiring);
        Assert.Contains("Shop.Clock", wiring, StringComparison.Ordinal);
        Assert.DoesNotContain("Ignored", wiring, StringComparison.Ordinal);
        Assert.False(File.Exists(p.Imports + ".stamp"));
        Assert.False(File.Exists(Path.Combine(p.Obj, "cure-wire.rsp.stamp")));
        Assert.Empty(EditorCommand.Refresh(p.Inputs, "3").Changed);
    }

    [Fact]
    public void A_failed_check_reports_with_a_fix_and_keeps_the_last_good_result()
    {
        using var p = new OnDisk();
        EditorCommand.Refresh(p.Inputs, "1");
        string before = File.ReadAllText(p.Wiring);
        p.Write("More.cs", "namespace Shop;\n\npublic interface IClock { }\npublic class Clock : IClock { }\n[Service(ServiceLifetime.Scoped)]\npublic class Late(IClock clock) { object O => clock; }\n");
        var answer = EditorCommand.Refresh(p.Inputs, "2");
        var finding = Assert.Single(answer.Diagnostics);
        Assert.Equal(("CWI0001", "error", 5), (finding.Id, finding.Severity, finding.Line));
        Assert.Equal(before, File.ReadAllText(p.Wiring));

        // The offered edit settles it.
        var fix = Assert.Single(finding.Fixes);
        var lines = File.ReadAllText(fix.File).Split('\n').ToList();
        lines.Insert(fix.Line - 1, fix.Text.TrimEnd('\n'));
        File.WriteAllText(fix.File, string.Join('\n', lines));
        Assert.Empty(EditorCommand.Refresh(p.Inputs, "3").Diagnostics);
        Assert.Contains("AddScoped<global::Shop.IClock, global::Shop.Clock>", File.ReadAllText(p.Wiring), StringComparison.Ordinal);
    }

    [Fact]
    public void An_interface_without_a_class_offers_to_create_one()
    {
        using var p = new OnDisk();
        p.Write("More.cs", "namespace Shop;\n\npublic interface IClock\n{\n}\n\n[Service(ServiceLifetime.Scoped)]\npublic class Late(IClock clock) { object O => clock; }\n");
        var fix = Assert.Single(Assert.Single(EditorCommand.Refresh(p.Inputs, "1").Diagnostics).Fixes);
        Assert.Equal(("create", "Clock", 6), (fix.Kind, fix.Subject, fix.Line));
        Assert.Contains("[Service<IClock>(ServiceLifetime.Scoped)]\npublic sealed class Clock : IClock\n{\n}\n", fix.Text, StringComparison.Ordinal);
        p.Write("More.cs", string.Join('\n', File.ReadAllText(fix.File).Split('\n').ToList() is var l && Insert(l, fix) ? l : l));
        Assert.Empty(EditorCommand.Refresh(p.Inputs, "2").Diagnostics);

        static bool Insert(List<string> lines, LaiFix fix) { lines.Insert(fix.Line - 1, fix.Text.TrimEnd('\n')); return true; }
    }

    [Fact]
    public void An_ambiguous_name_offers_a_using_for_each_candidate_and_holds_nothing_else_back()
    {
        using var p = new OnDisk();
        p.Write("Two.cs", "// header\nusing System.IO;\n\nnamespace Shop.One { public class Twin { } }\nnamespace Shop.Two { public class Twin { } }\nnamespace Other { class User { Twin? t; Regex? s; Stream? x; } }\n");
        var finding = Assert.Single(EditorCommand.Refresh(p.Inputs, "1").Diagnostics);
        Assert.Equal("LAI0002", finding.Id);
        Assert.Equal(new[] { "using Shop.One;\n", "using Shop.Two;\n" }, finding.Fixes.Select(f => f.Text));
        Assert.All(finding.Fixes, f => Assert.Equal(3, f.Line));
        Assert.Contains("global using global::System.Text.RegularExpressions;", File.ReadAllText(p.Imports), StringComparison.Ordinal);
    }

    [Fact]
    public void The_editor_command_answers_one_line_per_request_and_ends_with_its_input()
    {
        using var p = new OnDisk();
        var output = new StringWriter();
        int code = EditorCommand.Run(new[] { "--project", p.Root }, new CureConsole(TextWriter.Null, TextWriter.Null), new StringReader("7\n\n8\n"), output);
        p.Write("cure.json", "{ broken");
        EditorCommand.Run(new[] { "--project", p.Root }, new CureConsole(TextWriter.Null, TextWriter.Null), new StringReader("9"), output);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(new[] { "7", "8", "9" }, lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("id").GetString()));
        Assert.True(JsonDocument.Parse(lines[2]).RootElement.TryGetProperty("error", out _)); // a mistake in cure.json does not end the session
    }

    [Theory]
    [InlineData("<PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>", false)]
    [InlineData("<ItemGroup><Compile Remove=\"Old\\*.cs\" /></ItemGroup>", false)]
    [InlineData("", true)]
    public void New_files_follow_the_project_file(string body, bool seen)
    {
        using var p = new OnDisk(body);
        p.Write("Old/A.cs", "class A;");
        Assert.Equal(seen, p.Inputs.SourceFiles().Any(f => f.EndsWith("A.cs", StringComparison.Ordinal)));
    }
}
