namespace Cure.Core;

/// <summary>
/// Message language for the CLI. English is the default; Indonesian is opt-in through the
/// <c>CURE_LANG=id</c> environment variable. Only text meant for a person at the terminal goes
/// through here: anything persisted (manifest, generated files) and compiler diagnostics stay
/// English so that artifacts do not depend on who built them.
/// </summary>
public static class L
{
    public const string EnvironmentVariable = "CURE_LANG";

    private static bool? _indonesian;

    public static bool Indonesian
    {
        get => _indonesian ??= Detect(Environment.GetEnvironmentVariable(EnvironmentVariable));
        set => _indonesian = value;
    }

    /// <summary>"id", "id-ID", "id_ID.UTF-8" select Indonesian; anything else is English.</summary>
    public static bool Detect(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();
        return v.Equals("id", StringComparison.OrdinalIgnoreCase)
            || v.StartsWith("id-", StringComparison.OrdinalIgnoreCase)
            || v.StartsWith("id_", StringComparison.OrdinalIgnoreCase);
    }

    public static string T(string english, string indonesian) => Indonesian ? indonesian : english;
}
