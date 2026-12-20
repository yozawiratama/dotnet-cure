using Cure.Core;

namespace Cure.Cli;

/// <summary>Pengurai argumen kecil tanpa dependensi. Opsi tak dikenal adalah kesalahan pakai.</summary>
public sealed class ArgReader
{
    public List<string> Positionals { get; } = new();
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);
    public List<string> Passthrough { get; } = new();

    public string? Value(string name) => Values.TryGetValue(name, out var v) ? v : null;
    public bool Flag(string name) => Flags.Contains(name);

    /// <param name="forwardUnknown">Bila true, opsi tak dikenal diteruskan ke SDK (untuk dev/build/test).</param>
    public static ArgReader? Parse(
        IReadOnlyList<string> args,
        IReadOnlyCollection<string> valueOptions,
        IReadOnlyCollection<string> flagOptions,
        bool forwardUnknown,
        out string? error)
    {
        error = null;
        var reader = new ArgReader();
        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                for (int j = i + 1; j < args.Count; j++) reader.Passthrough.Add(args[j]);
                break;
            }
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (forwardUnknown && arg.StartsWith('-')) reader.Passthrough.Add(arg);
                else reader.Positionals.Add(arg);
                continue;
            }

            string name = arg[2..];
            string? inline = null;
            int eq = name.IndexOf('=');
            if (eq >= 0)
            {
                inline = name[(eq + 1)..];
                name = name[..eq];
            }

            if (valueOptions.Contains(name))
            {
                if (inline is null)
                {
                    if (i + 1 >= args.Count)
                    {
                        error = L.T($"Option --{name} needs a value.", $"Opsi --{name} membutuhkan nilai.");
                        return null;
                    }
                    inline = args[++i];
                }
                reader.Values[name] = inline;
            }
            else if (flagOptions.Contains(name))
            {
                if (inline is not null)
                {
                    error = L.T($"Option --{name} does not take a value.", $"Opsi --{name} tidak menerima nilai.");
                    return null;
                }
                reader.Flags.Add(name);
            }
            else if (forwardUnknown)
            {
                reader.Passthrough.Add(arg);
            }
            else
            {
                error = L.T($"Unknown option: --{name}.", $"Opsi tidak dikenal: --{name}.");
                return null;
            }
        }
        return reader;
    }
}
