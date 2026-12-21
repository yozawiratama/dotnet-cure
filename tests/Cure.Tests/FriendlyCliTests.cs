using System.Threading.Channels;
using Cure.Cli;
using Cure.Core;

namespace Cure.Tests;

public class FriendlyCliTests
{
    private static async Task<(int Code, string Out, string Err)> Run(string? typed, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var console = new CureConsole(o, e)
        {
            Interactive = typed is not null,
            Input = new StringReader(typed ?? ""),
        };
        int code = await CliApp.RunAsync(args, console);
        return (code, o.ToString(), e.ToString());
    }

    private static string TempDir() => Directory.CreateTempSubdirectory("cure-cli-").FullName;

    // ---- cure help -------------------------------------------------------------------------

    [Fact]
    public async Task Help_as_a_command_is_the_general_help_and_exits_zero()
    {
        var (code, output, _) = await Run(null, "help");
        var (_, flag, _) = await Run(null, "--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(flag, output);
    }

    [Fact]
    public async Task Help_for_one_command_is_the_same_as_its_help_option()
    {
        var (code, output, _) = await Run(null, "help", "publish");
        var (_, flag, _) = await Run(null, "publish", "--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(flag, output);
    }

    [Fact]
    public async Task Help_for_a_command_that_does_not_exist_is_a_usage_error()
    {
        var (code, _, err) = await Run(null, "help", "frobnicate");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("frobnicate", err);
    }

    [Fact]
    public async Task The_general_help_lists_what_a_person_types_and_not_what_the_build_calls()
    {
        var (_, output, _) = await Run(null, "help");
        foreach (var command in CliApp.PublicCommands) Assert.Contains("  " + command, output);
        Assert.DoesNotContain("autoimport resolve", output);
        Assert.DoesNotContain("json resolve", output);
        // Hidden from the list, still documented.
        var (code, own, _) = await Run(null, "autoimport", "--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("autoimport resolve", own);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("help")]
    [InlineData("add")]
    public async Task The_new_commands_have_their_own_help(string command)
    {
        var (code, output, _) = await Run(null, command, "--help");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains(command, output);
    }

    // ---- mistyped commands -----------------------------------------------------------------

    [Theory]
    [InlineData("biuld", "cure build")]
    [InlineData("tset", "cure test")]
    [InlineData("run", "cure dev")]
    [InlineData("install", "cure add")]
    [InlineData("ls", "cure list")]
    public async Task A_mistyped_or_borrowed_command_is_named_but_not_run(string typed, string suggestion)
    {
        var (code, output, err) = await Run(null, typed);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains(suggestion, err);
        Assert.Equal("", output);
    }

    [Fact]
    public async Task A_word_far_from_every_command_gets_no_suggestion()
    {
        var (code, _, err) = await Run(null, "frobnicate");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.DoesNotContain("did you mean", err);
        Assert.Contains("cure help", err);
    }

    [Theory]
    [InlineData("generate")]
    [InlineData("g")]
    public async Task Generate_says_it_is_planned_and_does_nothing(string command)
    {
        var (code, _, err) = await Run(null, command, "model", "Task");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("planned", err);
    }

    // ---- cure new, interactive -------------------------------------------------------------

    [Fact]
    public async Task New_without_arguments_asks_and_creates_the_same_project_as_the_arguments_would()
    {
        var dir = TempDir();
        try
        {
            string asked = Path.Combine(dir, "asked"), given = Path.Combine(dir, "given");
            var (code, output, _) = await Run("3\nHello\n", "new", "--output", asked);
            var (code2, _, _) = await Run(null, "new", "console", "Hello", "--output", given);

            Assert.Equal(ExitCodes.Ok, code);
            Assert.Equal(ExitCodes.Ok, code2);
            Assert.Contains("1) api", output);
            var a = Directory.EnumerateFiles(asked, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(asked, f)).Order().ToList();
            var g = Directory.EnumerateFiles(given, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(given, f)).Order().ToList();
            Assert.Equal(g, a);
            Assert.Contains("Hello.csproj", a);
            foreach (var f in a) Assert.Equal(File.ReadAllBytes(Path.Combine(given, f)), File.ReadAllBytes(Path.Combine(asked, f)));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task New_with_only_the_kind_asks_for_the_name_and_accepts_the_kind_by_name()
    {
        var dir = TempDir();
        try
        {
            var (code, output, _) = await Run("Svc\n", "new", "worker", "--output", Path.Combine(dir, "w"));
            Assert.Equal(ExitCodes.Ok, code);
            Assert.DoesNotContain("1) api", output);
            Assert.True(File.Exists(Path.Combine(dir, "w", "Svc.csproj")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task New_never_asks_without_a_terminal()
    {
        var (code, output, err) = await Run(null, "new");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Equal("", output);
        Assert.Contains("new <api|worker|console> <name>", err);
    }

    [Fact]
    public async Task No_input_turns_the_questions_off_at_a_terminal()
    {
        var (code, output, err) = await Run("1\nHello\n", "new", "--no-input");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Equal("", output);
        Assert.Contains("error:", err);
    }

    [Fact]
    public async Task A_wrong_choice_is_asked_again_and_three_wrong_answers_end_in_a_usage_error()
    {
        var dir = TempDir();
        try
        {
            var (code, output, _) = await Run("9\napi\nGood\n", "new", "--output", Path.Combine(dir, "ok"));
            Assert.Equal(ExitCodes.Ok, code);
            Assert.Contains("'9' is not one of the choices", output);

            var (code2, _, err) = await Run("x\ny\nz\n", "new", "--output", Path.Combine(dir, "no"));
            Assert.Equal(ExitCodes.Usage, code2);
            Assert.Contains("error:", err);
            Assert.False(Directory.Exists(Path.Combine(dir, "no")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData(@"..\escape")]
    [InlineData("../escape")]
    [InlineData("a b")]
    [InlineData("1abc")]
    [InlineData("x;calc")]
    public async Task A_name_typed_at_the_prompt_passes_the_same_rule_as_the_argument(string bad)
    {
        var dir = TempDir();
        try
        {
            string target = Path.Combine(dir, "out");
            var (code, output, _) = await Run($"{bad}\n{bad}\n{bad}\n", "new", "api", "--output", target);
            Assert.Equal(ExitCodes.Usage, code);
            Assert.Contains("not a valid project name", output);
            Assert.False(Directory.Exists(target));
            Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task The_end_of_input_at_a_prompt_is_a_usage_error_not_a_hang()
    {
        var (code, _, err) = await Run("", "new");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("error:", err);
    }

    // ---- cure add, interactive -------------------------------------------------------------

    [Fact]
    public async Task Add_without_a_name_shows_the_short_names_and_the_choice_goes_through_the_normal_path()
    {
        var dir = TempDir();
        try
        {
            // An empty folder: the pick is resolved, then the missing project stops it before the SDK.
            var (code, output, err) = await Run("1\n", "add", "--project", dir);
            Assert.Equal(ExitCodes.Usage, code);
            foreach (var (alias, _) in AddCommand.Aliases) Assert.Contains(alias, output);
            Assert.Contains(".csproj", err);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Add_without_a_name_never_asks_without_a_terminal()
    {
        var (code, output, err) = await Run(null, "add");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Equal("", output);
        Assert.Contains("error:", err);
    }

    // ---- cure list -------------------------------------------------------------------------

    private const string ProjectWithPackages = """
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <ItemGroup>
            <PackageReference Include="Microsoft.Data.Sqlite" Version="9.0.1" />
            <PackageReference Include="Some.Other.Package" Version="1.2.3" />
            <PackageReference Include="Dapper"><Version>2.1.35</Version></PackageReference>
          </ItemGroup>
        </Project>
        """;

    [Fact]
    public async Task List_shows_the_packages_of_the_project_with_version_and_short_name()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "App.csproj"), ProjectWithPackages);
            var (code, output, _) = await Run(null, "list", "--project", dir);
            Assert.Equal(ExitCodes.Ok, code);
            var lines = output.Split('\n').Select(l => l.TrimEnd()).ToList();
            Assert.Contains(lines, l => l.Contains("Microsoft.Data.Sqlite") && l.Contains("9.0.1") && l.EndsWith("Sqlite"));
            Assert.Contains(lines, l => l.Contains("Some.Other.Package") && l.Contains("1.2.3") && l.EndsWith("-"));
            Assert.Contains(lines, l => l.Contains("Dapper") && l.Contains("2.1.35"));
            Assert.DoesNotContain("Redis", output);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task List_all_marks_what_the_project_has_and_leaves_the_rest_unmarked()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "App.csproj"), ProjectWithPackages);
            var (code, output, _) = await Run(null, "list", "--all", "--project", dir);
            Assert.Equal(ExitCodes.Ok, code);
            var lines = output.Split('\n').Select(l => string.Join(" ", l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim()).ToList();
            Assert.Contains(lines, l => l.StartsWith("[x] Sqlite") && l.EndsWith("9.0.1"));
            Assert.Contains(lines, l => l.StartsWith("[x] Dapper") && l.EndsWith("2.1.35"));
            Assert.Contains(lines, l => l.StartsWith("[ ] Redis"));
            Assert.Equal(AddCommand.Aliases.Count, lines.Count(l => (l.StartsWith("[x] ") && !l.StartsWith("[x] =")) || l.StartsWith("[ ] ")));
            Assert.Contains("2 of " + AddCommand.Aliases.Count, output);
            Assert.Contains("1 other package(s)", output);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task List_of_a_project_without_packages_says_so_and_points_at_add()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var (code, output, _) = await Run(null, "list", "--project", dir);
            Assert.Equal(ExitCodes.Ok, code);
            Assert.Contains("No packages in App.csproj", output);
            Assert.Contains("cure add", output);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task List_outside_a_project_is_a_usage_error_and_a_wrong_project_for_all_is_too()
    {
        var dir = TempDir();
        try
        {
            var (code, _, err) = await Run(null, "list", "--project", dir);
            Assert.Equal(ExitCodes.Usage, code);
            Assert.Contains(".csproj", err);

            var (code2, _, err2) = await Run(null, "list", "--all", "--project", Path.Combine(dir, "missing.csproj"));
            Assert.Equal(ExitCodes.Usage, code2);
            Assert.Contains("missing.csproj", err2);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task A_broken_project_file_is_reported_and_an_external_entity_is_never_read()
    {
        var dir = TempDir();
        try
        {
            string secret = Path.Combine(dir, "secret.txt");
            File.WriteAllText(secret, "TOP-SECRET-VALUE");
            File.WriteAllText(Path.Combine(dir, "App.csproj"),
                $"<!DOCTYPE p [<!ENTITY x SYSTEM \"{new Uri(secret).AbsoluteUri}\">]>" +
                "<Project><ItemGroup><PackageReference Include=\"&x;\" Version=\"1\" /></ItemGroup></Project>");
            var (code, output, err) = await Run(null, "list", "--project", dir);
            Assert.Equal(ExitCodes.Failure, code);
            Assert.DoesNotContain("TOP-SECRET-VALUE", output + err);
            Assert.Contains("next step", err);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task List_rejects_a_name_and_an_unknown_option()
    {
        var (code, _, _) = await Run(null, "list", "Sqlite");
        Assert.Equal(ExitCodes.Usage, code);
        var (code2, _, err) = await Run(null, "list", "--everything");
        Assert.Equal(ExitCodes.Usage, code2);
        Assert.Contains("--everything", err);
    }

    // ---- cure dev at a terminal ------------------------------------------------------------

    [Theory]
    [InlineData("      Now listening on: http://localhost:5210", "http://localhost:5210/")]
    [InlineData("info: Microsoft.Hosting.Lifetime[14] Now listening on: https://127.0.0.1:7001", "https://127.0.0.1:7001/")]
    public void The_address_is_read_from_the_listening_line(string line, string expected) =>
        Assert.Equal(expected, DevSession.ListeningUrl(line));

    [Theory]
    [InlineData("Now listening on: file:///C:/Windows/System32/calc.exe")]
    [InlineData("Now listening on: calc.exe")]
    [InlineData("Now listening on: javascript:alert(1)")]
    [InlineData("Now listening on: ")]
    [InlineData("Application started. Press Ctrl+C to shut down.")]
    public void Anything_that_is_not_an_http_address_is_never_taken_as_one(string line) =>
        Assert.Null(DevSession.ListeningUrl(line));

    private sealed class FakeApp
    {
        public int Starts;
        public readonly List<string> Opened = new();
        public Func<int, Action<string>, CancellationToken, Task<int>> Body = async (_, onLine, ct) =>
        {
            onLine("Now listening on: http://localhost:5210");
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        };
        public Task<int> Launch(Action<string> onLine, CancellationToken ct) => Body(Interlocked.Increment(ref Starts), onLine, ct);
    }

    private static async Task<(int Code, string Out, string Err, FakeApp App)> Session(FakeApp app, Func<ChannelWriter<char>, FakeApp, Task> script)
    {
        var keys = Channel.CreateUnbounded<char>();
        var o = new StringWriter();
        var e = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var session = DevSession.RunAsync("Tasks", app.Launch, ct => keys.Reader.ReadAsync(ct).AsTask(), app.Opened.Add, new CureConsole(o, e), timeout.Token);
        await script(keys.Writer, app);
        int code = await session;
        return (code, o.ToString(), e.ToString(), app);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 400 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), "the session did not reach the expected state in time");
    }

    [Fact]
    public async Task Dev_shows_the_address_and_r_restarts_o_opens_q_quits_with_zero()
    {
        var (code, output, _, app) = await Session(new FakeApp(), async (keys, a) =>
        {
            await Until(() => a.Starts == 1);
            await keys.WriteAsync('o');
            await Until(() => a.Opened.Count == 1);
            await keys.WriteAsync('R');
            await Until(() => a.Starts == 2);
            await keys.WriteAsync('x'); // not a key: ignored
            await keys.WriteAsync('q');
        });

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(2, app.Starts);
        Assert.Equal(new[] { "http://localhost:5210/" }, app.Opened);
        Assert.Contains("cure dev  Tasks", output);
        Assert.Contains("-> http://localhost:5210/", output);
        Assert.Contains("r restart", output);
        Assert.Contains("Restarting", output);
    }

    [Fact]
    public async Task Dev_keeps_the_session_after_a_failure_then_r_runs_again()
    {
        var app = new FakeApp();
        app.Body = async (start, onLine, ct) =>
        {
            if (start == 1) { onLine("error CS1002: ; expected"); return 1; }
            onLine("Now listening on: http://localhost:5210");
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        };
        var (code, output, err, _) = await Session(app, async (keys, a) =>
        {
            await Until(() => a.Starts == 1);
            await keys.WriteAsync('r');
            await Until(() => a.Starts == 2);
            await keys.WriteAsync('q');
        });

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("error CS1002", output);
        Assert.Contains("exit code 1", err);
        Assert.Contains("press r", err);
    }

    [Fact]
    public async Task Dev_after_a_failure_q_returns_the_exit_code_of_the_application()
    {
        var app = new FakeApp { Body = (_, _, _) => Task.FromResult(7) };
        var (code, _, _, _) = await Session(app, async (keys, a) =>
        {
            await Until(() => a.Starts == 1);
            await keys.WriteAsync('q');
        });
        Assert.Equal(7, code);
        Assert.Equal(1, app.Starts);
    }

    [Fact]
    public async Task Dev_ends_with_zero_when_the_application_ends_by_itself()
    {
        var app = new FakeApp { Body = (_, _, _) => Task.FromResult(0) };
        var (code, _, err, _) = await Session(app, (_, _) => Task.CompletedTask);
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal("", err);
    }

    [Fact]
    public async Task Dev_o_before_any_address_opens_nothing()
    {
        var app = new FakeApp { Body = async (_, onLine, ct) => { onLine("Building..."); await Task.Delay(Timeout.Infinite, ct); return 0; } };
        var (code, output, _, _) = await Session(app, async (keys, a) =>
        {
            await Until(() => a.Starts == 1);
            await keys.WriteAsync('o');
            await keys.WriteAsync('q');
        });
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Empty(app.Opened);
        Assert.Contains("has not reported an address", output);
    }

    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk.Web\">", true)]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\">", false)]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk.Worker\">", false)]
    public void Only_a_web_project_gets_the_keys(string firstLine, bool expected)
    {
        var dir = TempDir();
        try
        {
            string project = Path.Combine(dir, "App.csproj");
            File.WriteAllText(project, firstLine + "\n</Project>");
            Assert.Equal(expected, DevSession.IsWebProject(project));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Every_line_of_the_general_help_is_one_short_command_line()
    {
        // A broken edit once spliced a whole help page into one line; 'contains' checks did not see it.
            var (_, output, _) = await Run(null, "help");
            var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            Assert.All(lines, l => Assert.True(l.Length <= 100, l));
            int listed = lines.Count(l => CliApp.PublicCommands.Any(c => l.StartsWith("  " + c + " ", StringComparison.Ordinal)));
            Assert.Equal(CliApp.PublicCommands.Length, listed);
    }

    [Fact]
    public async Task Dev_interrupted_waits_for_the_application_to_be_stopped_before_it_returns()
    {
        // Ctrl+C once left the application running on its port: the session returned while the
        // kill was still on its way.
        bool stopped = false;
        var app = new FakeApp();
        app.Body = async (_, onLine, ct) =>
        {
            onLine("Now listening on: http://localhost:5210");
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { await Task.Delay(300, CancellationToken.None); stopped = true; }
            return 0;
        };
        var keys = Channel.CreateUnbounded<char>();
        using var interrupt = new CancellationTokenSource();
        var session = DevSession.RunAsync("Tasks", app.Launch, ct => keys.Reader.ReadAsync(ct).AsTask(), _ => { },
            new CureConsole(new StringWriter(), new StringWriter()), interrupt.Token);
        await Until(() => app.Starts == 1);
        interrupt.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        Assert.True(stopped, "the session returned before the application was stopped");
    }
}
