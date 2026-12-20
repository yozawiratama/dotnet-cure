using __NS__;
using Xunit;

public class GreeterTests
{
    [Fact]
    public void Greeting_carries_service_name_and_status()
    {
        var greeting = Greeter.For("svc");

        Assert.Equal("svc", greeting.Service);
        Assert.Equal("ok", greeting.Status);
    }
}
