using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BrowserConsoleMcp.Cdp;

/// <summary>
/// A minimal Chrome DevTools Protocol (CDP) client over the per-target DevTools
/// WebSocket. Handles the JSON-RPC request/response correlation and surfaces
/// CDP events to a single handler. Only the subset of CDP used by this tool
/// (Target/Runtime/DOM/CSS) is exercised, but any method/event flows through.
/// </summary>
public sealed class CdpConnection : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _receiveLoop;
    private int _nextId;

    /// <summary>Raised for every CDP event (method + params). Never throws to the socket loop.</summary>
    public event Action<string, JsonElement>? OnEvent;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Lists the debuggable targets exposed by the browser's HTTP endpoint
    /// (e.g. http://127.0.0.1:9222/json). Pages are the browser tabs.
    /// </summary>
    public static async Task<IReadOnlyList<CdpTarget>> ListTargetsAsync(
        string httpEndpoint, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var url = httpEndpoint.TrimEnd('/') + "/json";
        var targets = await http.GetFromJsonAsync<List<CdpTarget>>(url, ct);
        return targets ?? new List<CdpTarget>();
    }

    /// <summary>Opens the DevTools WebSocket for a specific target and starts the receive loop.</summary>
    public async Task ConnectAsync(string webSocketDebuggerUrl, CancellationToken ct)
    {
        await _socket.ConnectAsync(new Uri(webSocketDebuggerUrl), ct);
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    /// <summary>Sends a CDP command and awaits its result object. Throws on a CDP error reply.</summary>
    public async Task<JsonElement> SendAsync(
        string method, object? parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var payload = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters is not null)
            payload["params"] = parameters;

        var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        await _socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, ct);

        using (ct.Register(() => tcs.TrySetCanceled(ct)))
        {
            return await tcs.Task;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var builder = new StringBuilder();
        try
        {
            while (!ct.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                builder.Clear();
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    builder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                }
                while (!result.EndOfMessage);

                Dispatch(builder.ToString());
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (WebSocketException) { /* socket died; disposal handles cleanup */ }
    }

    private void Dispatch(string message)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(message); }
        catch (JsonException) { return; }

        var root = doc.RootElement;

        // Response to a command (has "id").
        if (root.TryGetProperty("id", out var idElement) && idElement.TryGetInt32(out var id))
        {
            if (_pending.TryRemove(id, out var tcs))
            {
                if (root.TryGetProperty("error", out var error))
                {
                    var msg = error.TryGetProperty("message", out var m) ? m.GetString() : "CDP error";
                    tcs.TrySetException(new CdpException(msg ?? "CDP error"));
                }
                else
                {
                    var resultEl = root.TryGetProperty("result", out var r) ? r : default;
                    tcs.TrySetResult(resultEl.Clone());
                }
            }
            doc.Dispose();
            return;
        }

        // Event (has "method").
        if (root.TryGetProperty("method", out var methodElement))
        {
            var method = methodElement.GetString() ?? string.Empty;
            var p = root.TryGetProperty("params", out var pr) ? pr.Clone() : default;
            try { OnEvent?.Invoke(method, p); }
            catch { /* never let a handler kill the receive loop */ }
        }

        doc.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }

        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                await _socket.CloseAsync(
                    WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
            }
            catch { }
        }

        if (_receiveLoop is not null)
        {
            try { await _receiveLoop; } catch { }
        }

        _socket.Dispose();
        _cts.Dispose();
    }
}

public sealed class CdpException(string message) : Exception(message);
