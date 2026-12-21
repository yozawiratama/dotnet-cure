using Cure.Core;

namespace Cure.Cli;

/// <summary>
/// Questions asked at a terminal. Every question has an argument or option that answers it, and
/// nothing here runs unless <see cref="CureConsole.Interactive"/> is true. Answers are typed and
/// ended with Enter (a number or the name), which works the same in every terminal.
/// </summary>
internal static class Prompt
{
    private const int Attempts = 3;

    /// <summary>Returns the index of the chosen option, or -1 when no valid answer was given.</summary>
    public static int Choose(CureConsole console, string question, IReadOnlyList<(string Name, string Description)> options)
    {
        console.Plain(question);
        int width = options.Max(o => o.Name.Length);
        int digits = options.Count.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        for (int i = 0; i < options.Count; i++)
        {
            string number = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(digits);
            console.Plain($"  {number}) {options[i].Name.PadRight(width)}  {options[i].Description}".TrimEnd());
        }

        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            console.Ask(L.T($"Type a number (1-{options.Count}) or the name: ", $"Ketik nomor (1-{options.Count}) atau namanya: "));
            var answer = console.ReadLine()?.Trim();
            if (answer is null) return -1;
            if (int.TryParse(answer, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n)
                && n >= 1 && n <= options.Count)
                return n - 1;
            for (int i = 0; i < options.Count; i++)
                if (string.Equals(options[i].Name, answer, StringComparison.OrdinalIgnoreCase)) return i;
            console.Plain(L.T($"  '{answer}' is not one of the choices.", $"  '{answer}' bukan salah satu pilihan."));
        }
        return -1;
    }

    /// <summary>Asks for one line. <paramref name="problem"/> returns null when the answer is acceptable.</summary>
    public static string? Text(CureConsole console, string question, Func<string, string?> problem)
    {
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            console.Ask(question);
            var answer = console.ReadLine()?.Trim();
            if (answer is null) return null;
            var p = problem(answer);
            if (p is null) return answer;
            console.Plain("  " + p);
        }
        return null;
    }
}

internal static class Words
{
    /// <summary>Edit distance, used only to word a suggestion. Nothing is ever chosen from it.</summary>
    public static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    /// <summary>Lines of a plain table: a header, a rule, and the rows, with aligned columns.</summary>
    public static IEnumerable<string> Table(IReadOnlyList<string> header, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var widths = new int[header.Count];
        for (int c = 0; c < header.Count; c++)
            widths[c] = Math.Max(header[c].Length, rows.Count == 0 ? 0 : rows.Max(r => r[c].Length));
        string Line(IReadOnlyList<string> cells) =>
            ("  " + string.Join("  ", cells.Select((cell, c) => cell.PadRight(widths[c])))).TrimEnd();
        yield return Line(header);
        yield return Line(widths.Select(w => new string('-', w)).ToList());
        foreach (var row in rows) yield return Line(row);
    }
}
