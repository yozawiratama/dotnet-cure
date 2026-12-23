namespace Cure.Analyzers
{
    /// <summary>
    /// The page that explains a diagnostic. The documentation has no public address yet, so no link
    /// is given: none is better than one that does not open. Set <see cref="Base"/> once it has one.
    /// </summary>
    internal static class HelpLink
    {
        private const string Base = "";

        public static string? For(string id) => Base.Length == 0 ? null : Base + "#" + id;
    }
}
