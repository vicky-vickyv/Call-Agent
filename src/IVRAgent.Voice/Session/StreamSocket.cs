using System.Net.WebSockets;
using System.Text;

namespace IVRAgent.Voice.Session;

// Twilio's side of a call: the WebSocket Twilio opened to us for <Connect><Stream>, as an interface so
// tests can play a call without a network.
public interface IStreamSocket
{
    // The next text message; null once Twilio has closed the connection
    ValueTask<string?> ReceiveTextAsync(CancellationToken ct);

    ValueTask SendTextAsync(string text, CancellationToken ct);

    // Closing our side of the WebSocket ends <Connect><Stream>, which ends the call
    Task CloseAsync(string reason);
}

public sealed class WebSocketStreamSocket : IStreamSocket
{
    private readonly WebSocket _socket;

    public WebSocketStreamSocket(WebSocket socket) => _socket = socket;

    public async ValueTask<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (_socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                var result = await _socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                    continue;
                if (result.MessageType == WebSocketMessageType.Text)
                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);

                message.SetLength(0);   // Twilio sends only text
            }
        }
        catch (WebSocketException)
        {
            // the peer vanished without a close handshake (a hung-up phone, a dropped tunnel)
        }
        return null;
    }

    public ValueTask SendTextAsync(string text, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);

    public async Task CloseAsync(string reason)
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(2000);
                // CloseOutput: sends our close frame without waiting for Twilio's, so a receive in progress is not disturbed
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason.Length <= 120 ? reason : reason[..120], cts.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // best effort: the peer is already gone
        }
    }
}

// How many calls run at once; more are refused before they cost anything
public sealed class CallLimiter
{
    private readonly int _max;
    private int _active;

    public CallLimiter(Microsoft.Extensions.Options.IOptions<AgentOptions> options) => _max = Math.Max(1, options.Value.MaxConcurrentCalls);

    public int Active => Volatile.Read(ref _active);

    public bool TryEnter()
    {
        while (true)
        {
            var current = Volatile.Read(ref _active);
            if (current >= _max)
                return false;
            if (Interlocked.CompareExchange(ref _active, current + 1, current) == current)
                return true;
        }
    }

    public void Exit() => Interlocked.Decrement(ref _active);
}
