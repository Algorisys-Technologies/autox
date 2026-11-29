using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rpa.Browser;

/// <summary>Minimal Chrome DevTools Protocol client over one WebSocket (one page target).</summary>
public sealed class CdpClient : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private int _nextId;
    private Task? _receiveLoop;

    public static async Task<CdpClient> ConnectAsync(Uri webSocketUrl, CancellationToken ct)
    {
        var c = new CdpClient();
        c._ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        await c._ws.ConnectAsync(webSocketUrl, connectTimeout.Token);
        c._receiveLoop = Task.Run(c.ReceiveLoop);
        return c;
    }

    /// <summary>Sends a command and returns its result; throws on a protocol error.</summary>
    public async Task<JsonNode?> SendAsync(string method, object? parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters ?? new { } });
        try
        {
            await _ws.SendAsync(payload, WebSocketMessageType.Text, true, ct);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task ReceiveLoop()
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var r = await _ws.ReceiveAsync(buffer, _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var node = JsonNode.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                message.SetLength(0);
                if (node?["id"]?.GetValue<int>() is int id && _pending.TryGetValue(id, out var tcs))
                {
                    if (node["error"] is { } err) tcs.TrySetException(new InvalidOperationException($"CDP: {err["message"]}"));
                    else tcs.TrySetResult(node["result"]);
                }
                // Events are not needed: page state is polled through Runtime.evaluate.
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        finally
        {
            foreach (var p in _pending.Values) p.TrySetException(new IOException("The browser connection closed."));
        }
    }

    /// <summary>Closes the connection. Every wait is bounded: a browser that does not answer must not hang the robot.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        _cts.Cancel();
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { /* the loop ends by cancellation or a closed socket; nothing to report */ }
        }
        _ws.Abort();
        _ws.Dispose();
        _cts.Dispose();
    }
}
