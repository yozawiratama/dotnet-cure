using Cure.Core;

namespace Cure.Cli;

/// <summary>
/// 'cure add': adds a NuGet package through 'dotnet add package'. A short name is looked up in a
/// list that ships with this CLI (it never comes from the network), so the same Cure version
/// translates it the same way on every machine. A name with a dot is a NuGet package id and is
/// passed on as written. A short name that is not on the list is refused rather than sent to
/// NuGet, where a package of that exact name may belong to someone else.
/// </summary>
public static class AddCommand
{
    /// <summary>Alias → NuGet package id. Kept small and unsurprising; a change ships as a Cure release.</summary>
    public static readonly IReadOnlyList<(string Alias, string PackageId)> Aliases = new[]
    {
        ("Sqlite", "Microsoft.Data.Sqlite"),
        ("SqlClient", "Microsoft.Data.SqlClient"),
        ("Npgsql", "Npgsql"),
        ("Dapper", "Dapper"),
        ("EfSqlite", "Microsoft.EntityFrameworkCore.Sqlite"),
        ("EfSqlServer", "Microsoft.EntityFrameworkCore.SqlServer"),
        ("EfPostgres", "Npgsql.EntityFrameworkCore.PostgreSQL"),
        ("EfDesign", "Microsoft.EntityFrameworkCore.Design"),
        ("Redis", "StackExchange.Redis"),
        ("OpenApi", "Microsoft.AspNetCore.OpenApi"),
        ("JwtBearer", "Microsoft.AspNetCore.Authentication.JwtBearer"),
        ("Resilience", "Microsoft.Extensions.Http.Resilience"),
        ("Polly", "Polly"),
        ("Serilog", "Serilog"),
        ("FluentValidation", "FluentValidation"),
        ("xunit", "xunit"),
        ("Avalonia", "Avalonia"),
    };

    public sealed record Resolution(string? PackageId, string? Version, string? Alias, string? Error, string? NextStep);

    /// <summary>Translates what the user typed into a package id and an optional version. Pure, no I/O.</summary>
    public static Resolution Resolve(string spec, bool exactId)
    {
        string name = spec;
        string? version = null;
        int at = spec.IndexOf('@');
        if (at >= 0)
        {
            name = spec[..at];
            version = spec[(at + 1)..];
            if (version.Length == 0)
                return Fail(L.T($"'{spec}' has an '@' but no version after it.", $"'{spec}' punya '@' tetapi tanpa versi sesudahnya."),
                    L.T($"write {name}@<version>, or leave the '@' out for the latest stable version.", $"tulis {name}@<versi>, atau buang '@' untuk versi stabil terbaru."));
        }
        if (name.Length == 0 || name.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '_' or '-')))
            return Fail(L.T($"'{name}' is not a package name.", $"'{name}' bukan nama paket."),
                L.T($"see the short names with '{ProductInfo.CommandName} add --list'.", $"lihat nama pendek dengan '{ProductInfo.CommandName} add --list'."));

        if (exactId || name.Contains('.'))
            return new Resolution(name, version, null, null, null);

        var matches = Aliases.Where(a => string.Equals(a.Alias, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1)
            return new Resolution(matches[0].PackageId, version, matches[0].Alias, null, null);

        // Not on the list: refuse. A suggestion is only text; nothing is chosen for the user.
        var near = Aliases.Where(a => Distance(a.Alias.ToLowerInvariant(), name.ToLowerInvariant()) <= 2).Select(a => a.Alias).ToList();
        string hint = near.Count > 0
            ? L.T($"did you mean {string.Join(" or ", near)}? ", $"maksudmu {string.Join(" atau ", near)}? ")
            : "";
        return Fail(L.T($"'{name}' is not a {ProductInfo.ProductName} short name.", $"'{name}' bukan nama pendek {ProductInfo.ProductName}."),
            hint + L.T($"for the NuGet package with exactly that id, run '{ProductInfo.CommandName} add --id {name}'; see the short names with '{ProductInfo.CommandName} add --list'.",
                       $"untuk paket NuGet dengan id persis itu, jalankan '{ProductInfo.CommandName} add --id {name}'; lihat nama pendek dengan '{ProductInfo.CommandName} add --list'."));

        static Resolution Fail(string error, string next) => new(null, null, null, error, next);
    }

    public static async Task<int> RunAsync(IReadOnlyList<string> args, CureConsole console, CancellationToken ct)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "project" }, new[] { "list", "id" }, forwardUnknown: true, console, "add");
        if (reader is null) return ExitCodes.Usage;

        if (reader.Flag("list"))
        {
            console.Plain(L.T($"Short names in {ProductInfo.CommandName} {ProductInfo.Version}:", $"Nama pendek di {ProductInfo.CommandName} {ProductInfo.Version}:"));
            int width = Aliases.Max(a => a.Alias.Length);
            foreach (var (alias, id) in Aliases) console.Plain($"  {alias.PadRight(width)}  {id}");
            return ExitCodes.Ok;
        }

        if (reader.Positionals.Count != 1)
        {
            console.Error(L.T("Give one package: a short name or a NuGet package id.", "Berikan satu paket: nama pendek atau id paket NuGet."),
                L.T($"for example '{ProductInfo.CommandName} add Sqlite' or '{ProductInfo.CommandName} add Microsoft.Data.Sqlite'.", $"misalnya '{ProductInfo.CommandName} add Sqlite' atau '{ProductInfo.CommandName} add Microsoft.Data.Sqlite'."));
            return ExitCodes.Usage;
        }

        var r = Resolve(reader.Positionals[0], reader.Flag("id"));
        if (r.Error is not null)
        {
            console.Error(r.Error, r.NextStep);
            return ExitCodes.Usage;
        }

        // Find the project first, so a wrong folder is reported as a wrong folder, not as a NuGet problem.
        var project = CliApp.FindProject(reader.Value("project"), console);
        if (project is null) return ExitCodes.Usage;

        if (r.Alias is not null && !string.Equals(r.Alias, r.PackageId, StringComparison.Ordinal))
            console.Plain($"{r.Alias} -> {r.PackageId}");

        var sdkArgs = new List<string> { "add", project, "package" };
        sdkArgs.Add(r.PackageId!);
        if (r.Version is not null) { sdkArgs.Add("--version"); sdkArgs.Add(r.Version); }
        sdkArgs.AddRange(reader.Passthrough);
        return await SdkCommands.RunAsync(sdkArgs, console, ct,
            L.T("The package was not added.", "Paket tidak ditambahkan."),
            L.T("read the NuGet message above; check the id and the version.", "baca pesan NuGet di atas; periksa id dan versinya.")).ConfigureAwait(false);
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
