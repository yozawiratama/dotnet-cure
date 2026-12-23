using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;

namespace Cure.Tests;

/// <summary>The shipped eng/build/CureLive.cs, compiled into this project and run without a network.</summary>
public class LiveTests
{
    private static Publication<string> NewPublication() =>
        new((JsonTypeInfo<string>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string)), () => ["snapshot"], new Lifetime(), development: false);

    private static DefaultHttpContext Request(Func<WebSocket> accept)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpWebSocketFeature>(new Handshake(accept));
        return context;
    }

    [Fact]
    public async Task An_item_sent_during_the_handshake_reaches_the_new_subscriber()
    {
        var publication = NewPublication();
        var socket = new RecordingSocket(expected: 2);
        // The browser already sees the connection as open while the server is still returning from accept.
        await publication.HandleAsync(Request(() => { publication.Send("during"); return socket; }));

        Assert.Equal(["\"snapshot\"", "\"during\""], socket.Sent);
        Assert.Equal(0, publication.Subscribers);
    }

    [Fact]
    public async Task A_failed_handshake_leaves_no_subscriber_behind()
    {
        var publication = NewPublication();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            publication.HandleAsync(Request(() => throw new InvalidOperationException("handshake"))));
        Assert.Equal(0, publication.Subscribers);
    }

    private sealed class Handshake(Func<WebSocket> accept) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => Task.FromResult(accept());
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() { }
    }

    /// <summary>Keeps what is sent, and closes once the expected messages came or after two seconds.</summary>
    private sealed class RecordingSocket(int expected) : WebSocket
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;

        public List<string> Sent { get; } = [];
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override WebSocketState State => _state;

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Sent.Add(Encoding.UTF8.GetString(buffer));
            if (Sent.Count == expected) _all.TrySetResult();
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.WhenAny(_all.Task, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() { }
    }
}
