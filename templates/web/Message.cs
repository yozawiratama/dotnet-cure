namespace __NS__;

public record Message(string Text)
{
    public const int MaxLength = 200;

    /// <summary>A message is shown to everybody, so its length has a limit.</summary>
    public static string Limit(string text) => text.Length <= MaxLength ? text : text[..MaxLength];
}
