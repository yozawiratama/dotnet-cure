// Ownership rules checked at compile time (experimental, opt-in).
// Copy this file and .editorconfig into a new console project (cure new console Own) and run
// `cure build`: it must FAIL with the five errors marked below.

var buffer = new Buffer();
Channel.Send(buffer);
Console.WriteLine(buffer.Length);        // CURE4001: 'buffer' was moved into 'Send'

var second = new Buffer();
Relay.Forward(second);                   // Forward has no attribute, but it hands the value to Send
Console.WriteLine(second.Length);        // CURE4001: moved into 'Forward', which passes it on to 'Send'

var third = new Buffer();
var sameThing = third;                   // another name for the same value
Channel.Send(third);
Console.WriteLine(sameThing.Length);     // CURE4001: 'sameThing' is another name for 'third'

int count = 0;
var task = Task.Run(() => count++);      // CURE4002: the task writes to 'count', which is shared
await task;
Console.WriteLine(count);

var file = new MemoryStream();
file.Dispose();
Console.WriteLine(file.Length);          // CURE4003: 'file' was disposed
return 0;

[AttributeUsage(AttributeTargets.Parameter)]
sealed class ConsumesAttribute : Attribute;

sealed class Buffer { public int Length => 0; }

static class Channel
{
    public static void Send([Consumes] Buffer buffer) { }
}

static class Relay
{
    public static void Forward(Buffer buffer) => Channel.Send(buffer);
}
