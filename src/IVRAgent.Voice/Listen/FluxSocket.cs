using System.Net.WebSockets;
using System.Text;

namespace IVRAgent.Voice.Listen;

// The WebSocket to Deepgram Flux, as an interface so tests can play a scripted Flux conversation offline.
// One task sends and one task receives at a time (what ClientWebSocket allows).
public interface IFluxSocket : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, string apiKey, CancellationToken ct);
    ValueTask SendAudioAsync(ReadOnlyMemory<byte> audio, CancellationToken ct);
    ValueTask SendTextAsync(string text, CancellationToken ct);

    // The next complete text message, or null once the connection has closed
    ValueTask<string?> ReceiveTextAsync(CancellationToken ct);

    Task CloseAsync(CancellationToken ct);
}

public interface IFluxSocketFactory
{
    IFluxSocket Create();
}

public sealed class ClientWebSocketFluxSocketFactory : IFluxSocketFactory
{
    public IFluxSocket Create() => new ClientWebSocketFluxSocket();
}

public sealed class ClientWebSocketFluxSocket : IFluxSocket
{
    private readonly ClientWebSocket _socket = new();

    public async Task ConnectAsync(Uri uri, string apiKey, CancellationToken ct)
    {
        _socket.Options.SetRequestHeader("Authorization", $"Token {apiKey}");
        await _socket.ConnectAsync(uri, ct);
    }

    public ValueTask SendAudioAsync(ReadOnlyMemory<byte> audio, CancellationToken ct) =>
        _socket.SendAsync(audio, WebSocketMessageType.Binary, endOfMessage: true, ct);

    public ValueTask SendTextAsync(string text, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);

    public async ValueTask<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        while (_socket.State is WebSocketState.Open or WebSocketState.CloseSent)
        {
            var result = await _socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await CloseAsync(CancellationToken.None);
                return null;
            }

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
                continue;
            if (result.MessageType == WebSocketMessageType.Text)
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);

            message.SetLength(0);   // Flux sends only text; ignore anything else
        }

        return null;
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // best effort: the peer is already gone
        }
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
