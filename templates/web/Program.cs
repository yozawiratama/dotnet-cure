var app = CureApp.Build(args);

// Every browser that subscribed to /live/messages receives each message that is sent.
var messages = app.Publish<Message>("/live/messages");

app.MapGet("/api/greeting", () => Greeting.For("__NAME__"));

app.MapPost("/api/messages", (Message message) =>
{
    var kept = message with { Text = Message.Limit(message.Text) };
    messages.Send(kept);
    return kept;
});

await app.RunAsync();
