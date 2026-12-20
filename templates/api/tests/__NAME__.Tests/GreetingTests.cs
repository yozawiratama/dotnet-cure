using __NS__;
using Xunit;

public class GreetingTests
{
    [Fact]
    public void Greeting_carries_service_name_and_status()
    {
        var greeting = Greeting.For("svc");

        Assert.Equal("svc", greeting.Service);
        Assert.Equal("ok", greeting.Status);
    }
}
