using System.Text.Json;
using System.Text.Json.Serialization;
using Cure.AutoImport;
using Cure.Core;

namespace Cure.Cli;

/// <summary>
/// 'cure editor --project &lt;csproj&gt;': the editor's side of Cure, one long-lived process so that only the
/// first answer has to load the references. Each line on standard input asks for one refresh; the
/// answer is one line of JSON. It ends when standard input closes.
/// </summary>
public static class EditorCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <param name="Built">False when the project was never built here, so there is nothing to work from.</param>
    /// <param name="Changed">The generated files that got new content.</param>
    public sealed record Answer(string Id, bool Built, IReadOnlyList<string> Changed, IReadOnlyList<Finding> Diagnostics, ArchitectureMap? Map, string? Error = null);

    public sealed record Finding(string Id, string Severity, string Message, string File, int Line, int Column, IReadOnlyList<LaiFix> Fixes);

    public static int Run(IReadOnlyList<string> args, CureConsole console, TextReader input, TextWriter output)
    {
        var reader = CliApp.ParseOrReport(args, new[] { "project" }, Array.Empty<string>(), forwardUnknown: false, console, "editor");
        if (reader is null) return ExitCodes.Usage;
        var project = CliApp.FindProject(reader.Value("project"), console);
        if (project is null) return ExitCodes.Usage;

        var inputs = new ProjectInputs(project);
        while (input.ReadLine() is { } line)
        {
            string id = line.Trim();
            if (id.Length == 0) continue;
            Answer answer;
            // A file that is being saved at this moment, or a cure.json with a mistake in it: said once, and the next request tries again.
            try { answer = Refresh(inputs, id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or JsonException)
            {
                answer = new Answer(id, true, Array.Empty<string>(), Array.Empty<Finding>(), null, ex.Message);
            }
            output.WriteLine(JsonSerializer.Serialize(answer, Json));
            output.Flush();
        }
        return ExitCodes.Ok;
    }

    /// <summary>
    /// The build's three steps, for the editor. The difference is what happens when a check fails: a build
    /// deletes the result and stops, here the last good result stays so that the rest of the file keeps its
    /// IntelliSense. A result written here is never taken for a build's: its stamp is removed, so the next
    /// build checks everything again.
    /// </summary>
    public static Answer Refresh(ProjectInputs inputs, string id)
    {
        var changed = new List<string>();
        var found = new List<LaiDiagnostic>();
        bool built = false;

        if (inputs.ResponseFileFor("cure-autoimport.rsp", debugOnly: true) is { } autoimport)
        {
            built = true;
            var request = inputs.Read(autoimport);
            var result = AutoImportResolver.Resolve(request);
            found.AddRange(result.Diagnostics.Where(d => d.Severity != LaiSeverity.Hidden));
            // An ambiguous name does not hold back the others. A changed meaning does: nothing is written then.
            if (request.Mode != AutoImportMode.Diagnostic && !result.Diagnostics.Any(d => d.Id == LaiIds.WouldChangeBinding))
                Write(request.OutputPath, result.GeneratedSource, request.OutputPath + ".stamp", changed);
        }
        if (inputs.ResponseFileFor("cure-json.rsp", debugOnly: true) is { } json)
        {
            built = true;
            var request = inputs.Read(json);
            Write(request.OutputPath, JsonContextWriter.Write(request.Sources, request.Defines, web: request.Kind == "web").GeneratedSource, null, changed);
        }
        ArchitectureMap? map = null;
        if (inputs.ResponseFileFor("cure-wire.rsp", debugOnly: true) is { } wire)
        {
            built = true;
            var request = inputs.Read(wire);
            var (wiring, drawn) = WiringWriter.WriteWithMap(request);
            map = drawn;
            found.AddRange(wiring.Diagnostics);
            if (!wiring.HasErrors) Write(request.OutputPath, wiring.GeneratedSource, wire + ".stamp", changed);
        }
        else map = MapCommand.Draw(inputs);

        return new Answer(id, built, changed, found.Select(d => new Finding(d.Id, d.Severity.ToString().ToLowerInvariant(), d.Message,
            d.File ?? inputs.Project, Math.Max(1, d.Line), Math.Max(1, d.Column), d.Fixes)).ToList(), map);
    }

    private static void Write(string? path, string text, string? stamp, List<string> changed)
    {
        if (path is null || File.Exists(path) && File.ReadAllText(path) == text) return;
        // The stamp first: if writing fails halfway, no build may believe the file.
        if (stamp is not null) File.Delete(stamp);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, text);
        changed.Add(path);
    }
}
