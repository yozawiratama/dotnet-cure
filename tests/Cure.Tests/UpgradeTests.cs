using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Cure.Cli;
using Cure.Core;

namespace Cure.Tests;

/// <summary>CURE-UP-01: 'cure upgrade' on projects made by an older cure.</summary>
public class UpgradeTests
{
    private const string Web = "Microsoft.NET.Sdk.Web", Worker = "Microsoft.NET.Sdk.Worker", Plain = "Microsoft.NET.Sdk";
    private const string AppImport = "<Import Project=\"cure\\Cure.App.targets\"", WebImport = "<Import Project=\"cure\\Cure.Web.targets\"";

    /// <summary>A project as the first cure wrote it: no CureApp, no record, only the first imports.</summary>
    private sealed class Old : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("cure-up-").FullName;
        public string File => Path.Combine(Root, "Shop.csproj");
        public string Cure => Path.Combine(Root, "cure");

        public Old(string sdk = Web, string newline = "\n", string excludes = @"artifacts\**;cure\**", string program = "WebApplication.CreateSlimBuilder(args).Build().Run();\n")
        {
            Write("Shop.csproj", $"""
                <Project Sdk="{sdk}">

                  <Import Project="cure\Cure.Quality.props" Condition="Exists('cure\Cure.Quality.props')" />

                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <DefaultItemExcludes>$(DefaultItemExcludes);{excludes}</DefaultItemExcludes>
                  </PropertyGroup>

                  <Import Project="cure\Cure.AutoImport.targets" Condition="Exists('cure\Cure.AutoImport.targets')" />

                </Project>

                """.ReplaceLineEndings(newline));
            Write("Program.cs", program);
            Write("cure.json", "{ \"mine\": true }");
            Write("cure/Cure.Quality.props", "<Project><!-- old --></Project>");
            Write("cure/Cure.AutoImport.targets", "<Project><!-- old --></Project>");
        }

        public void Write(string name, string text)
        {
            string path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
        }

        public string Read(string name) => System.IO.File.ReadAllText(Path.Combine(Root, name));

        public string[] Backups() => Directory.Exists(Path.Combine(Root, "artifacts"))
            ? Directory.GetDirectories(Path.Combine(Root, "artifacts")).Select(d => Path.GetFileName(d)!).Order(StringComparer.Ordinal).ToArray() : Array.Empty<string>();

        /// <summary>Every file with its content: equal before and after means nothing was written.</summary>
        public string Snapshot() => string.Join("\n", Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(f => f + " " + Convert.ToHexString(SHA256.HashData(System.IO.File.ReadAllBytes(f)))));

        public async Task<(int Code, string Out, string Err)> Run(string? typed, params string[] args)
        {
            var o = new StringWriter();
            var e = new StringWriter();
            var console = new CureConsole(o, e) { Interactive = typed is not null, Input = new StringReader(typed ?? "") };
            int code = await CliApp.RunAsync(args.Append("--project").Append(File).ToArray(), console);
            return (code, o.ToString(), e.ToString());
        }

        public void Dispose()
        {
            foreach (var link in Directory.GetDirectories(Root).Where(d => new DirectoryInfo(d).LinkTarget is not null)) Directory.Delete(link);
            Directory.Delete(Root, recursive: true);
        }
    }

    [Theory]
    [InlineData(Web, "\r\n", true)]
    [InlineData(Worker, "\n", false)]
    [InlineData(Plain, "\n", false)]
    public async Task An_old_project_gets_the_new_folder_and_the_missing_imports(string sdk, string newline, bool web)
    {
        using var p = new Old(sdk, newline);
        string program = p.Read("Program.cs"), settings = p.Read("cure.json");
        var (code, output, err) = await p.Run(null, "upgrade", "--yes");
        Assert.True(code == ExitCodes.Ok, err);

        Assert.Equal(CureFolder.Hashes(CureFolder.AssetsDirectory), CureFolder.Hashes(p.Cure));
        Assert.Equal(CureFolder.Revision, CureFolder.ReadLock(p.Cure)!.Revision);
        string backup = Assert.Single(p.Backups());
        Assert.StartsWith("cure-backup-", backup);
        Assert.Contains("artifacts/" + backup, output);
        Assert.Contains("<!-- old -->", p.Read($"artifacts/{backup}/Cure.Quality.props"));

        string project = p.Read("Shop.csproj");
        Assert.Contains(AppImport, project);
        Assert.Equal(web, project.Contains(WebImport, StringComparison.Ordinal));
        Assert.True(project.IndexOf(AppImport, StringComparison.Ordinal) > project.IndexOf("Cure.AutoImport.targets", StringComparison.Ordinal));
        Assert.Equal(newline == "\r\n", project.Contains("\r\n", StringComparison.Ordinal));
        Assert.DoesNotContain("\n", project.Replace(newline, "", StringComparison.Ordinal));
        Assert.Equal((program, settings), (p.Read("Program.cs"), p.Read("cure.json")));
    }

    [Fact]
    public async Task A_second_run_writes_nothing()
    {
        using var p = new Old();
        await p.Run(null, "upgrade", "--yes");
        string before = p.Snapshot();
        var (code, output, _) = await p.Run(null, "upgrade", "--yes");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("up to date", output);
        Assert.Equal(before, p.Snapshot());
    }

    [Fact]
    public async Task Dry_run_names_the_changes_and_writes_nothing()
    {
        using var p = new Old();
        string before = p.Snapshot();
        var (code, output, _) = await p.Run(null, "upgrade", "--dry-run", "--yes");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("would add     cure/CureWire.cs", output);
        Assert.Contains("would update  cure/Cure.Quality.props", output);
        Assert.Contains(AppImport, output);
        Assert.Equal(before, p.Snapshot());
    }

    [Theory]
    [InlineData("y\n", true)]
    [InlineData("n\n", false)]
    [InlineData(null, false)]
    public async Task The_project_file_changes_only_after_a_yes(string? typed, bool changed)
    {
        using var p = new Old();
        string before = p.Read("Shop.csproj");
        var (code, output, err) = await p.Run(typed, "upgrade");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains(AppImport, output); // shown either way
        Assert.Equal(changed, before != p.Read("Shop.csproj"));
        Assert.Equal(!changed, err.Contains("was not changed", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(p.Cure, "CureWire.cs")));
    }

    [Fact]
    public async Task With_a_record_an_edit_is_named_and_kept_in_the_backup()
    {
        using var p = new Old();
        await p.Run(null, "upgrade", "--yes");
        p.Write("cure/CureApp.cs", "// mine");
        p.Write("cure/Extra.cs", "// also mine");
        var (code, _, err) = await p.Run(null, "upgrade");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("CureApp.cs, Extra.cs", err);
        Assert.DoesNotContain("CureWire.cs", err);
        Assert.NotEqual("// mine", p.Read("cure/CureApp.cs"));
        Assert.Equal(2, p.Backups().Length);
        Assert.Contains(p.Backups(), b => p.Read($"artifacts/{b}/Cure.Quality.props").Length > 0
            && File.Exists(Path.Combine(p.Root, "artifacts", b, "Extra.cs")) && p.Read($"artifacts/{b}/CureApp.cs") == "// mine");
    }

    [Fact]
    public async Task Without_a_record_it_says_that_an_edit_cannot_be_recognised()
    {
        using var p = new Old();
        Assert.Contains("cannot be recognised", (await p.Run(null, "upgrade")).Out);
        // The same files with only the record missing: nothing is lost, so nothing is moved.
        File.Delete(Path.Combine(p.Cure, CureFolder.LockName));
        int backups = p.Backups().Length;
        Assert.DoesNotContain("cannot be recognised", (await p.Run(null, "upgrade", "--yes")).Out);
        Assert.Equal(backups, p.Backups().Length);
        Assert.NotNull(CureFolder.ReadLock(p.Cure));
    }

    [Fact]
    public async Task Line_endings_changed_by_git_are_not_an_edit()
    {
        using var p = new Old();
        await p.Run(null, "upgrade", "--yes");
        string text = p.Read("cure/CureApp.cs");
        p.Write("cure/CureApp.cs", text.ReplaceLineEndings(text.Contains("\r\n", StringComparison.Ordinal) ? "\n" : "\r\n"));
        Assert.Contains("up to date", (await p.Run(null, "upgrade")).Out);
    }

    [Fact]
    public async Task A_folder_from_a_newer_cure_is_left_alone()
    {
        using var p = new Old();
        await p.Run(null, "upgrade", "--yes");
        p.Write("cure/" + CureFolder.LockName, p.Read("cure/" + CureFolder.LockName).Replace($"\"revision\": {CureFolder.Revision}", "\"revision\": 9999", StringComparison.Ordinal));
        p.Write("cure/CureApp.cs", "// newer");
        string before = p.Snapshot();
        var (code, _, err) = await p.Run(null, "upgrade");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("newer cure", err);
        Assert.Equal(before, p.Snapshot());
    }

    [Fact]
    public async Task A_damaged_record_counts_as_no_record()
    {
        using var p = new Old();
        p.Write("cure/" + CureFolder.LockName, "{ \"revision\": \"x\"");
        var (code, output, _) = await p.Run(null, "upgrade");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("cannot be recognised", output);
    }

    [Fact]
    public async Task A_file_that_is_in_use_leaves_everything_as_it_was()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere an open file does not stop a move
        using var p = new Old();
        string before = p.Snapshot();
        (int Code, string Out, string Err) result;
        using (new FileStream(Path.Combine(p.Cure, "Cure.Quality.props"), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await p.Run(null, "upgrade", "--yes");
        Assert.Equal(ExitCodes.Failure, result.Code);
        Assert.Contains("Nothing was changed", result.Err);
        Assert.Equal(before, p.Snapshot());
        Assert.Empty(p.Backups());
    }

    [Fact]
    public async Task A_cure_folder_that_leads_outside_the_project_is_refused()
    {
        using var p = new Old();
        string outside = Directory.CreateTempSubdirectory("cure-up-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
            Directory.Delete(p.Cure, recursive: true);
            if (OperatingSystem.IsWindows())
            {
                // A junction needs no special right, unlike a symbolic link.
                using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{p.Cure}\" \"{outside}\"") { RedirectStandardOutput = true })!;
                await mklink.WaitForExitAsync();
            }
            else Directory.CreateSymbolicLink(p.Cure, outside);
            Assert.True(File.Exists(Path.Combine(p.Cure, "keep.txt")));

            var (code, _, err) = await p.Run(null, "upgrade", "--yes");
            Assert.Equal(ExitCodes.Failure, code);
            Assert.Contains("is a link", err);
            Assert.Equal(new[] { "keep.txt" }, Directory.GetFiles(outside).Select(Path.GetFileName));
        }
        finally
        {
            if (Directory.Exists(p.Cure)) Directory.Delete(p.Cure);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task A_project_cure_did_not_make_is_refused()
    {
        using var p = new Old();
        Directory.Delete(p.Cure, recursive: true);
        p.Write("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        string before = p.Snapshot();
        Assert.Equal(ExitCodes.Usage, (await p.Run(null, "upgrade", "--yes")).Code);
        Assert.Equal(before, p.Snapshot());
    }

    [Fact]
    public async Task A_lost_cure_folder_comes_back()
    {
        using var p = new Old();
        Directory.Delete(p.Cure, recursive: true);
        Assert.Equal(ExitCodes.Ok, (await p.Run(null, "upgrade")).Code);
        Assert.True(File.Exists(Path.Combine(p.Cure, "CureApp.cs")));
        Assert.Empty(p.Backups());
    }

    [Fact]
    public async Task A_backup_that_would_be_compiled_is_not_made()
    {
        using var p = new Old(excludes: @"cure\**");
        string before = p.Snapshot();
        var (code, _, err) = await p.Run(null, "upgrade", "--yes");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("DefaultItemExcludes", err);
        Assert.Equal(before, p.Snapshot());
    }

    [Fact]
    public async Task A_program_with_its_own_host_is_told_what_the_marks_need()
    {
        using var own = new Old();
        Assert.Contains("CureApp.Build(args)", (await own.Run(null, "upgrade")).Out);
        using var ours = new Old(program: "await CureApp.Build(args).RunAsync();\n");
        Assert.DoesNotContain("builds its own host", (await ours.Run(null, "upgrade")).Out);
        using var console = new Old(Plain);
        Assert.DoesNotContain("builds its own host", (await console.Run(null, "upgrade")).Out);
    }

    [Fact]
    public async Task Generate_sends_an_old_project_to_upgrade_and_works_after_it()
    {
        using var p = new Old();
        // The folder alone is not enough: without the import the marks would not even compile.
        await p.Run(null, "upgrade");
        var (code, _, err) = await p.Run(null, "g", "feature", "Todo");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("cure upgrade", err);
        await p.Run(null, "upgrade", "--yes");
        Assert.Equal(ExitCodes.Ok, (await p.Run(null, "g", "feature", "Todo")).Code);
    }

    [Fact]
    public void A_changed_file_in_cure_needs_a_new_revision()
    {
        // The analyzer DLLs differ from build to build, so only the text files are pinned.
        string all = string.Join("\n", CureFolder.Hashes(Path.GetDirectoryName(FullStackTests.RepoFile("eng", "build", "CureApp.cs"))!)
            .Where(f => !f.Key.EndsWith(".dll", StringComparison.Ordinal)).Select(f => f.Key + " " + f.Value));
        string pinned = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all)))[..16];
        Assert.True((CureFolder.Revision, pinned) == (5, "1b6f849bd93752ce"),
            $"A file in eng/build changed: raise CureFolder.Revision by one and pin \"{pinned}\" here.");
    }
}
