using System.Net.WebSockets;
using System.Text;

namespace Velo.Voice;

/// <summary>Text-message transport for a ConversationRelay session (abstracted for tests).</summary>
public interface IRelayTransport
{
    /// <summary>Returns the next text message, or null when the peer closed the connection.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
    Task SendAsync(string message, CancellationToken ct);
    Task CloseAsync(CancellationToken ct);
}

internal sealed class WebSocketRelayTransport(WebSocket socket) : IRelayTransport
{
    private const int MaxMessageBytes = 64 * 1024;

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;

            ms.Write(buffer, 0, result.Count);
            if (ms.Length > MaxMessageBytes)
                throw new InvalidOperationException("ConversationRelay message exceeded the size limit.");

            if (result.EndOfMessage)
            {
                if (result.MessageType != WebSocketMessageType.Text) { ms.SetLength(0); continue; }
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }
    }

    public Task SendAsync(string message, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage: true, ct);

    public async Task CloseAsync(CancellationToken ct)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
    }
}
