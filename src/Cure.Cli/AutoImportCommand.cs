using Cure.AutoImport;
using Cure.Core;

namespace Cure.Cli;

public static class AutoImportCommand
{
    public static int Run(IReadOnlyList<string> args, CureConsole console)
    {
        if (args.Count == 0 || args[0] != "resolve")
        {
            console.Error(L.T("Usage: autoimport resolve --rsp <file>.", "Pemakaian: autoimport resolve --rsp <file>."));
            return ExitCodes.Usage;
        }
        var reader = CliApp.ParseOrReport(args.Skip(1).ToList(), new[] { "rsp" }, Array.Empty<string>(), forwardUnknown: false, console, "autoimport");
        if (reader is null) return ExitCodes.Usage;
        var rsp = reader.Value("rsp");
        if (rsp is null || !File.Exists(rsp))
        {
            console.Error(L.T("--rsp must point at the response file written by the build target.", "--rsp wajib menunjuk berkas respons yang dibuat target build."),
                L.T("this command is called by MSBuild; run 'cure build'.", "perintah ini dipanggil oleh MSBuild; jalankan 'cure build'."));
            return ExitCodes.Usage;
        }

        var request = ResponseFile.Read(rsp);

        // Cache: the same sources, references and configuration give the same imports. The stamp is
        // written only after a run with no error or warning, so a skipped run never hides one.
        string? stampPath = request.OutputPath is null || request.Mode == AutoImportMode.Diagnostic ? null : request.OutputPath + ".stamp";
        string? stamp = stampPath is null ? null : Fingerprint(rsp);
        if (stamp is not null && File.Exists(request.OutputPath) && File.Exists(stampPath) && File.ReadAllText(stampPath!) == stamp)
            return ExitCodes.Ok;
        if (stampPath is not null) File.Delete(stampPath);

        var result = AutoImportResolver.Resolve(request);

        // Format diagnostik MSBuild agar muncul sebagai error/warning build biasa (LAI-011).
        foreach (var d in result.Diagnostics)
        {
            if (d.Severity == LaiSeverity.Hidden && !console.Verbose) continue;
            Console.Out.WriteLine(d.ToMsBuildString());
        }

        bool hasErrors = result.Diagnostics.Any(d => d.Severity == LaiSeverity.Error);
        if (request.Mode == AutoImportMode.Diagnostic)
            return ExitCodes.Ok; // mode diagnostik hanya melapor, tidak menulis dan tidak menggagalkan build.

        if (hasErrors)
        {
            // No stale imports may survive a failed resolution.
            if (request.OutputPath is not null) File.Delete(request.OutputPath);
            return ExitCodes.Failure;
        }
        if (request.OutputPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);
            // Tulis hanya bila berubah, agar build inkremental tidak terpicu sia-sia.
            if (!File.Exists(request.OutputPath) || File.ReadAllText(request.OutputPath) != result.GeneratedSource)
                File.WriteAllText(request.OutputPath, result.GeneratedSource);
            if (stamp is not null && result.Diagnostics.All(d => d.Severity == LaiSeverity.Hidden)) File.WriteAllText(stampPath!, stamp);
        }
        return ExitCodes.Ok;
    }

    /// <summary>
    /// Everything the result depends on: this tool, the request, the text of every source and of the
    /// configuration, and the identity (path, size, time) of every reference. Null when something cannot be read.
    /// </summary>
    internal static string? Fingerprint(string rspPath)
    {
        try
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            void Add(string text) => hash.AppendData(System.Text.Encoding.UTF8.GetBytes(text + "\n"));
            Add(typeof(AutoImportCommand).Assembly.ManifestModule.ModuleVersionId.ToString());
            Add(typeof(AutoImportResolver).Assembly.ManifestModule.ModuleVersionId.ToString());
            foreach (var line in File.ReadAllLines(rspPath))
            {
                Add(line);
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string key = line[..eq], value = line[(eq + 1)..];
                if (key is "src" or "config")
                {
                    if (File.Exists(value)) hash.AppendData(File.ReadAllBytes(value));
                    else Add("missing");
                }
                else if (key == "ref")
                {
                    var info = new FileInfo(value);
                    Add(info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : "missing");
                }
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
