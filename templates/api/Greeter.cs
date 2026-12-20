namespace __NS__;

public sealed record Greeting(string Service, string Status);

public static class Greeter
{
    public static Greeting For(string service) => new(service, "ok");
}
