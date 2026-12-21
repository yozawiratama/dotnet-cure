using Cure.Cli;
using Cure.Core;

namespace Cure.Tests;

public class AddCommandTests
{
    [Theory]
    [InlineData("Sqlite", "Microsoft.Data.Sqlite")]
    [InlineData("sqlite", "Microsoft.Data.Sqlite")]
    [InlineData("Redis", "StackExchange.Redis")]
    public void A_short_name_on_the_list_becomes_its_package_id(string spec, string expected)
    {
        var r = AddCommand.Resolve(spec, exactId: false);
        Assert.Null(r.Error);
        Assert.Equal(expected, r.PackageId);
        Assert.NotNull(r.Alias);
        Assert.Null(r.Version);
    }

    [Fact]
    public void A_name_with_a_dot_is_used_as_written()
    {
        var r = AddCommand.Resolve("Some.Package.NotOnTheList", exactId: false);
        Assert.Null(r.Error);
        Assert.Equal("Some.Package.NotOnTheList", r.PackageId);
        Assert.Null(r.Alias);
    }

    [Fact]
    public void A_version_after_the_at_sign_is_kept()
    {
        var r = AddCommand.Resolve("Sqlite@9.0.0", exactId: false);
        Assert.Equal("Microsoft.Data.Sqlite", r.PackageId);
        Assert.Equal("9.0.0", r.Version);

        Assert.NotNull(AddCommand.Resolve("Sqlite@", exactId: false).Error);
    }

    [Fact]
    public void A_short_name_not_on_the_list_is_refused_with_a_suggestion_and_no_choice_made()
    {
        var r = AddCommand.Resolve("Sqlit", exactId: false);
        Assert.NotNull(r.Error);
        Assert.Null(r.PackageId);
        Assert.Contains("Sqlite", r.NextStep);

        var unknown = AddCommand.Resolve("Bogus", exactId: false);
        Assert.NotNull(unknown.Error);
        Assert.Null(unknown.PackageId);
    }

    [Fact]
    public void The_id_flag_takes_a_name_without_a_dot_as_a_package_id()
    {
        var r = AddCommand.Resolve("Bogus", exactId: true);
        Assert.Null(r.Error);
        Assert.Equal("Bogus", r.PackageId);
        Assert.Null(r.Alias);
    }

    [Theory]
    [InlineData("Sqlite;calc")]
    [InlineData("a b")]
    [InlineData("--source=http://x")]
    [InlineData("")]
    public void Anything_that_is_not_a_package_name_is_refused(string spec)
    {
        Assert.NotNull(AddCommand.Resolve(spec, exactId: true).Error);
    }

    [Fact]
    public void Every_alias_is_unique_and_points_at_a_dotted_or_identical_id()
    {
        Assert.Equal(AddCommand.Aliases.Count, AddCommand.Aliases.Select(a => a.Alias.ToLowerInvariant()).Distinct().Count());
        foreach (var (alias, id) in AddCommand.Aliases)
            Assert.True(id.Contains('.') || id == alias, $"{alias} -> {id}");
    }

    private static async Task<(int Code, string Out, string Err)> Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = await CliApp.RunAsync(args, new CureConsole(o, e));
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task List_shows_every_short_name()
    {
        var (code, output, _) = await Run("add", "--list");
        Assert.Equal(ExitCodes.Ok, code);
        foreach (var (alias, id) in AddCommand.Aliases)
        {
            Assert.Contains(alias, output);
            Assert.Contains(id, output);
        }
    }

    [Fact]
    public async Task An_unknown_short_name_stops_before_the_sdk_runs()
    {
        var (code, output, err) = await Run("add", "Bogus");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.DoesNotContain("->", output);
        Assert.Contains("Bogus", err);
    }

    [Fact]
    public async Task A_folder_without_a_project_names_the_subfolder_that_has_one_before_the_sdk_runs()
    {
        var dir = Directory.CreateTempSubdirectory("cure-add-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "Tasks"));
            File.WriteAllText(Path.Combine(dir, "Tasks", "Tasks.csproj"), "<Project />");

            var (code, output, err) = await Run("add", "Sqlite", "--project", dir);

            Assert.Equal(ExitCodes.Usage, code);
            Assert.DoesNotContain("->", output);
            Assert.Contains("cd Tasks", err);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task No_package_or_two_packages_is_a_usage_error()
    {
        Assert.Equal(ExitCodes.Usage, (await Run("add")).Code);
        Assert.Equal(ExitCodes.Usage, (await Run("add", "Sqlite", "Dapper")).Code);
    }
}
