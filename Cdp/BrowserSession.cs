using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace BrowserConsoleMcp.Cdp;

/// <summary>
/// Owns the live CDP connection to one page target: enables the Runtime/DOM/CSS
/// domains, captures console output and exceptions into a bounded ring buffer,
/// and exposes read-only DOM/style inspection helpers.
///
/// A single session is attached at a time. Re-attaching tears down the previous
/// connection. All members are safe to call from the MCP tool threads.
/// </summary>
public sealed class BrowserSession : IAsyncDisposable
{
    private const int MaxEntries = 2000;

    private readonly string _configuredEndpoint;
    private readonly bool _autoDiscover;
    private readonly ConcurrentQueue<ConsoleEntry> _entries = new();
    private readonly ConcurrentDictionary<string, NetworkEntry> _network = new();
    private readonly ConcurrentQueue<string> _networkOrder = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    private CdpConnection? _cdp;
    private CdpTarget? _attached;
    private string? _resolvedEndpoint;

    /// <param name="httpEndpoint">The preferred CDP HTTP endpoint (e.g. http://127.0.0.1:9222).</param>
    /// <param name="autoDiscover">
    /// When true, if the preferred endpoint is not reachable the session discovers a
    /// running Chrome's remote-debugging port automatically (e.g. the random port
    /// Visual Studio uses). Defaults to true.
    /// </param>
    public BrowserSession(string httpEndpoint, bool autoDiscover = true)
    {
        _configuredEndpoint = httpEndpoint;
        _autoDiscover = autoDiscover;
    }

    public bool IsAttached => _cdp is not null;
    public CdpTarget? AttachedTarget => _attached;

    /// <summary>The endpoint currently in use (last resolved), or the configured preference.</summary>
    public string HttpEndpoint => _resolvedEndpoint ?? _configuredEndpoint;

    /// <summary>
    /// Resolves every reachable CDP endpoint. The configured endpoint remains first, while
    /// auto-discovery adds other live Chrome/WebView2 ports, including Visual Studio's
    /// ephemeral port. This lets one MCP session see tabs across multiple browser processes.
    /// </summary>
    private async Task<IReadOnlyList<string>> ResolveEndpointsAsync(CancellationToken ct)
    {
        var endpoints = new List<string>();

        if (await IsEndpointLiveAsync(_configuredEndpoint, ct).ConfigureAwait(false))
            endpoints.Add(_configuredEndpoint.TrimEnd('/'));

        if (_autoDiscover)
        {
            var discovered = await ChromeDiscovery.DiscoverEndpointsAsync(ct).ConfigureAwait(false);
            foreach (var endpoint in discovered)
            {
                if (!endpoints.Contains(endpoint, StringComparer.OrdinalIgnoreCase))
                    endpoints.Add(endpoint);
            }
        }

        if (endpoints.Count == 0)
            endpoints.Add(_configuredEndpoint.TrimEnd('/'));

        _resolvedEndpoint = endpoints[0];
        return endpoints;
    }

    private static async Task<bool> IsEndpointLiveAsync(string endpoint, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(600) };
            var resp = await http.GetAsync(endpoint.TrimEnd('/') + "/json/version", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<IReadOnlyList<CdpTarget>> ListTargetsAcrossEndpointsAsync(
        IReadOnlyList<string> endpoints,
        CancellationToken ct)
    {
        var targets = new List<CdpTarget>();
        Exception? lastError = null;

        foreach (var endpoint in endpoints)
        {
            try
            {
                var endpointTargets = await CdpConnection.ListTargetsAsync(endpoint, ct).ConfigureAwait(false);
                foreach (var target in endpointTargets)
                {
                    target.HttpEndpoint = endpoint;
                    targets.Add(target);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastError = ex;
            }
        }

        if (targets.Count == 0 && lastError is not null)
            throw lastError;

        return targets;
    }

    public async Task<IReadOnlyList<CdpTarget>> ListTargetsAsync(CancellationToken ct)
    {
        var endpoints = await ResolveEndpointsAsync(ct).ConfigureAwait(false);
        return await ListTargetsAcrossEndpointsAsync(endpoints, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Attaches to a page target. If <paramref name="targetId"/> is null, the first
    /// "page" target is used, preferring one whose URL contains <paramref name="urlContains"/>.
    /// </summary>
    public async Task<CdpTarget> AttachAsync(string? targetId, string? urlContains, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var endpoints = await ResolveEndpointsAsync(ct).ConfigureAwait(false);
            var targets = await ListTargetsAcrossEndpointsAsync(endpoints, ct).ConfigureAwait(false);
            var pages = targets.Where(t =>
                string.Equals(t.Type, "page", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(t.WebSocketDebuggerUrl)).ToList();

            if (pages.Count == 0)
                throw new InvalidOperationException(
                    "No debuggable page targets found. Is Chrome running with --remote-debugging-port, " +
                    "and is at least one normal tab open?");

            CdpTarget? chosen =
                targetId is not null
                    ? pages.FirstOrDefault(t => t.Id == targetId)
                    : (urlContains is not null
                        ? pages.FirstOrDefault(t => t.Url.Contains(urlContains, StringComparison.OrdinalIgnoreCase))
                        : null)
                      ?? pages[0];

            if (chosen is null)
                throw new InvalidOperationException(
                    targetId is not null
                        ? $"No page target with id '{targetId}'."
                        : $"No page target whose URL contains '{urlContains}'.");

            await TearDownNoLockAsync();

            var cdp = new CdpConnection();
            cdp.OnEvent += HandleEvent;
            await cdp.ConnectAsync(chosen.WebSocketDebuggerUrl!, ct);

            // Enable the domains we read from. Runtime.enable replays buffered
            // console API calls so recent output is captured on attach.
            await cdp.SendAsync("Runtime.enable", null, ct);
            await cdp.SendAsync("Log.enable", null, ct);
            await cdp.SendAsync("DOM.enable", null, ct);
            await cdp.SendAsync("CSS.enable", null, ct);
            await cdp.SendAsync("Network.enable", null, ct);

            _cdp = cdp;
            _attached = chosen;
            return chosen;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void HandleEvent(string method, JsonElement p)
    {
        switch (method)
        {
            case "Runtime.consoleAPICalled":
                CaptureConsoleApi(p);
                break;
            case "Runtime.exceptionThrown":
                CaptureException(p);
                break;
            case "Log.entryAdded":
                CaptureLogEntry(p);
                break;
            case "Network.requestWillBeSent":
                CaptureRequest(p);
                break;
            case "Network.responseReceived":
                CaptureResponse(p);
                break;
            case "Network.loadingFinished":
                CaptureLoadingFinished(p);
                break;
            case "Network.loadingFailed":
                CaptureLoadingFailed(p);
                break;
        }
    }

    private void CaptureRequest(JsonElement p)
    {
        if (!p.TryGetProperty("requestId", out var ridEl)) return;
        var requestId = ridEl.GetString();
        if (string.IsNullOrEmpty(requestId)) return;

        if (!p.TryGetProperty("request", out var req)) return;

        var entry = new NetworkEntry
        {
            RequestId = requestId,
            Timestamp = DateTimeOffset.UtcNow,
            Method = req.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "",
            Url = req.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
            PostData = req.TryGetProperty("postData", out var pd) ? pd.GetString() : null,
            HasPostData = req.TryGetProperty("hasPostData", out var hpd) && hpd.ValueKind == JsonValueKind.True,
            ResourceType = p.TryGetProperty("type", out var rt) ? rt.GetString() : null,
        };

        _network[requestId] = entry;
        _networkOrder.Enqueue(requestId);
        TrimNetwork();
    }

    private void CaptureResponse(JsonElement p)
    {
        if (!TryGetEntry(p, out var entry) || entry is null) return;
        if (!p.TryGetProperty("response", out var resp)) return;

        if (resp.TryGetProperty("status", out var st) && st.TryGetInt32(out var sv)) entry.Status = sv;
        entry.StatusText = resp.TryGetProperty("statusText", out var stt) ? stt.GetString() : null;
        entry.MimeType = resp.TryGetProperty("mimeType", out var mt) ? mt.GetString() : null;
    }

    private void CaptureLoadingFinished(JsonElement p)
    {
        if (!TryGetEntry(p, out var entry) || entry is null) return;
        entry.Finished = true;
        if (p.TryGetProperty("encodedDataLength", out var len) && len.TryGetDouble(out var lv))
            entry.EncodedDataLength = (long)lv;
    }

    private void CaptureLoadingFailed(JsonElement p)
    {
        if (!TryGetEntry(p, out var entry) || entry is null) return;
        entry.Finished = true;
        entry.FailureText = p.TryGetProperty("errorText", out var et) ? et.GetString() : "failed";
        if (p.TryGetProperty("blockedReason", out var br) && br.ValueKind == JsonValueKind.String)
            entry.FailureText += $" (blocked: {br.GetString()})";
    }

    private bool TryGetEntry(JsonElement p, out NetworkEntry? entry)
    {
        entry = null;
        if (!p.TryGetProperty("requestId", out var ridEl)) return false;
        var requestId = ridEl.GetString();
        return !string.IsNullOrEmpty(requestId) && _network.TryGetValue(requestId, out entry);
    }

    private void TrimNetwork()
    {
        while (_networkOrder.Count > MaxEntries && _networkOrder.TryDequeue(out var oldId))
            _network.TryRemove(oldId, out _);
    }

    private void CaptureConsoleApi(JsonElement p)
    {
        var level = p.TryGetProperty("type", out var t) ? t.GetString() ?? "log" : "log";
        var text = new StringBuilder();
        if (p.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array)
        {
            foreach (var arg in args.EnumerateArray())
            {
                if (text.Length > 0) text.Append(' ');
                text.Append(StringifyRemoteObject(arg));
            }
        }

        string? url = null;
        int? line = null;
        if (p.TryGetProperty("stackTrace", out var st) &&
            st.TryGetProperty("callFrames", out var frames) &&
            frames.ValueKind == JsonValueKind.Array &&
            frames.GetArrayLength() > 0)
        {
            var top = frames[0];
            url = top.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (top.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out var lv))
                line = lv;
        }

        Add(new ConsoleEntry(DateTimeOffset.UtcNow, level, text.ToString(), "console-api", url, line));
    }

    private void CaptureException(JsonElement p)
    {
        if (!p.TryGetProperty("exceptionDetails", out var d))
            return;

        var text = d.TryGetProperty("exception", out var ex)
            ? StringifyRemoteObject(ex)
            : (d.TryGetProperty("text", out var tx) ? tx.GetString() ?? "exception" : "exception");

        var url = d.TryGetProperty("url", out var u) ? u.GetString() : null;
        int? line = d.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out var lv) ? lv : null;

        Add(new ConsoleEntry(DateTimeOffset.UtcNow, "exception", text, "exception", url, line));
    }

    private void CaptureLogEntry(JsonElement p)
    {
        if (!p.TryGetProperty("entry", out var e))
            return;

        var level = e.TryGetProperty("level", out var l) ? l.GetString() ?? "info" : "info";
        var text = e.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
        var url = e.TryGetProperty("url", out var u) ? u.GetString() : null;
        int? line = e.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out var lv) ? lv : null;
        var source = e.TryGetProperty("source", out var s) ? s.GetString() : "log";

        Add(new ConsoleEntry(DateTimeOffset.UtcNow, level, text, source, url, line));
    }

    /// <summary>Best-effort human-readable rendering of a CDP RemoteObject.</summary>
    private static string StringifyRemoteObject(JsonElement obj)
    {
        if (obj.TryGetProperty("value", out var val))
        {
            return val.ValueKind switch
            {
                JsonValueKind.String => val.GetString() ?? string.Empty,
                JsonValueKind.Null => "null",
                _ => val.GetRawText(),
            };
        }

        // Prefer the engine's own preview/description when there's no primitive value.
        if (obj.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String)
            return desc.GetString() ?? string.Empty;

        if (obj.TryGetProperty("unserializableValue", out var uns) && uns.ValueKind == JsonValueKind.String)
            return uns.GetString() ?? string.Empty;

        if (obj.TryGetProperty("type", out var ty))
            return ty.GetString() ?? "object";

        return "object";
    }

    private void Add(ConsoleEntry entry)
    {
        _entries.Enqueue(entry);
        while (_entries.Count > MaxEntries && _entries.TryDequeue(out _)) { }
    }

    public IReadOnlyList<ConsoleEntry> Snapshot() => _entries.ToArray();

    public void Clear()
    {
        while (_entries.TryDequeue(out _)) { }
    }

    // ---- Network ----

    /// <summary>Snapshot of captured network entries, oldest first.</summary>
    public IReadOnlyList<NetworkEntry> NetworkSnapshot()
    {
        var list = new List<NetworkEntry>(_networkOrder.Count);
        foreach (var id in _networkOrder.ToArray())
            if (_network.TryGetValue(id, out var e))
                list.Add(e);
        return list;
    }

    public NetworkEntry? GetNetworkEntry(string requestId) =>
        _network.TryGetValue(requestId, out var e) ? e : null;

    public void ClearNetwork()
    {
        _network.Clear();
        while (_networkOrder.TryDequeue(out _)) { }
    }

    /// <summary>
    /// Fetches the response body for a captured request. Only works while Chrome
    /// still holds the body (shortly after completion); returns null otherwise.
    /// </summary>
    public async Task<string?> GetResponseBodyAsync(string requestId, CancellationToken ct)
    {
        var cdp = RequireCdp();
        try
        {
            var res = await cdp.SendAsync("Network.getResponseBody", new { requestId }, ct);
            if (!res.TryGetProperty("body", out var body)) return null;
            var text = body.GetString() ?? string.Empty;
            if (res.TryGetProperty("base64Encoded", out var b64) && b64.ValueKind == JsonValueKind.True)
            {
                try { return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(text)); }
                catch { return "[binary body, " + text.Length + " base64 chars]"; }
            }
            return text;
        }
        catch (CdpException)
        {
            return null; // body no longer available
        }
    }

    private CdpConnection RequireCdp() =>
        _cdp ?? throw new InvalidOperationException(
            "Not attached to any page. Call attach_target first.");

    // ---- DOM / CSS inspection (read-only) ----

    /// <summary>Returns the document DOM tree to the given depth (-1 = full tree).</summary>
    public async Task<JsonElement> GetDocumentAsync(int depth, CancellationToken ct)
    {
        var cdp = RequireCdp();
        return await cdp.SendAsync("DOM.getDocument", new { depth, pierce = false }, ct);
    }

    /// <summary>Resolves a CSS selector against the document root, returning the matched nodeId (0 if none).</summary>
    public async Task<int> QuerySelectorAsync(string selector, CancellationToken ct)
    {
        var cdp = RequireCdp();
        var doc = await cdp.SendAsync("DOM.getDocument", new { depth = 0 }, ct);
        var rootNodeId = doc.GetProperty("root").GetProperty("nodeId").GetInt32();
        var res = await cdp.SendAsync("DOM.querySelector", new { nodeId = rootNodeId, selector }, ct);
        return res.TryGetProperty("nodeId", out var n) && n.TryGetInt32(out var id) ? id : 0;
    }

    /// <summary>Resolves a CSS selector to all matching nodeIds.</summary>
    public async Task<IReadOnlyList<int>> QuerySelectorAllAsync(string selector, CancellationToken ct)
    {
        var cdp = RequireCdp();
        var doc = await cdp.SendAsync("DOM.getDocument", new { depth = 0 }, ct);
        var rootNodeId = doc.GetProperty("root").GetProperty("nodeId").GetInt32();
        var res = await cdp.SendAsync("DOM.querySelectorAll", new { nodeId = rootNodeId, selector }, ct);
        var ids = new List<int>();
        if (res.TryGetProperty("nodeIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
                if (el.TryGetInt32(out var id)) ids.Add(id);
        return ids;
    }

    public async Task<string> GetOuterHtmlAsync(int nodeId, CancellationToken ct)
    {
        var cdp = RequireCdp();
        var res = await cdp.SendAsync("DOM.getOuterHTML", new { nodeId }, ct);
        return res.TryGetProperty("outerHTML", out var h) ? h.GetString() ?? string.Empty : string.Empty;
    }

    public async Task<JsonElement> DescribeNodeAsync(int nodeId, int depth, CancellationToken ct)
    {
        var cdp = RequireCdp();
        return await cdp.SendAsync("DOM.describeNode", new { nodeId, depth }, ct);
    }

    public async Task<JsonElement> GetComputedStylesAsync(int nodeId, CancellationToken ct)
    {
        var cdp = RequireCdp();
        return await cdp.SendAsync("CSS.getComputedStyleForNode", new { nodeId }, ct);
    }

    public async Task<JsonElement> GetBoxModelAsync(int nodeId, CancellationToken ct)
    {
        var cdp = RequireCdp();
        return await cdp.SendAsync("DOM.getBoxModel", new { nodeId }, ct);
    }

    private async Task TearDownNoLockAsync()
    {
        if (_cdp is not null)
        {
            await _cdp.DisposeAsync();
            _cdp = null;
            _attached = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try { await TearDownNoLockAsync(); }
        finally { _gate.Release(); _gate.Dispose(); }
    }
}
