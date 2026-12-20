// Spike: ownership rules checked at compile time. Copy this file and .editorconfig into a new
// console project (cure new console Own) and run `cure build`: it must FAIL with two errors.

var buffer = new Buffer();
Channel.Send(buffer);
Console.WriteLine(buffer.Length);        // CURE4001: 'buffer' was moved into 'Send'

int count = 0;
var task = Task.Run(() => count++);      // CURE4002: the task writes to 'count', which is shared
await task;
Console.WriteLine(count);
return 0;

[AttributeUsage(AttributeTargets.Parameter)]
sealed class ConsumesAttribute : Attribute;

sealed class Buffer { public int Length => 0; }

static class Channel
{
    public static void Send([Consumes] Buffer buffer) { }
}
