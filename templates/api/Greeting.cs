namespace __NS__;

public record Greeting(string Service, string Status)
{
    public static Greeting For(string service) => new(service, "ok");
}
