using System.ComponentModel;
using System.Text;
using System.Text.Json;
using BrowserConsoleMcp.Cdp;
using ModelContextProtocol.Server;

namespace BrowserConsoleMcp.Tools;

/// <summary>
/// MCP tools exposing Chrome tabs' console output and DOM to the agent via the
/// Chrome DevTools Protocol. The session can discover and list tabs across
/// multiple Chrome/WebView2 debugging ports.
/// </summary>
[McpServerToolType]
public sealed class BrowserTools(BrowserSession session)
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    [McpServerTool(Name = "list_targets")]
    [Description("List the open Chrome tabs/targets available for debugging. Use this to find the tab (e.g. the localhost:5555 page) you want to inspect, then pass its id to attach_target.")]
    public async Task<string> ListTargets(CancellationToken ct)
    {
        try
        {
            var targets = await session.ListTargetsAsync(ct);
            var pages = targets.Where(t => string.Equals(t.Type, "page", StringComparison.OrdinalIgnoreCase)).ToList();
            if (pages.Count == 0)
                return "No page targets found. Make sure Chrome is running with --remote-debugging-port and at least one tab is open.";

            var sb = new StringBuilder();
            foreach (var t in pages)
            {
                var mark = t.Id == session.AttachedTarget?.Id ? " [ATTACHED]" : "";
                sb.AppendLine($"id={t.Id}{mark}");
                sb.AppendLine($"  endpoint: {t.HttpEndpoint ?? session.HttpEndpoint}");
                sb.AppendLine($"  title: {t.Title}");
                sb.AppendLine($"  url:   {t.Url}");
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return CdpHint(ex);
        }
    }

    [McpServerTool(Name = "attach_target")]
    [Description("Attach to a Chrome tab so its console output and DOM can be read. Provide either targetId (from list_targets) or urlContains (a substring of the tab URL, e.g. 'localhost:5555'). With neither, the first tab is used. Attaching starts capturing console messages from that point on.")]
    public async Task<string> AttachTarget(
        CancellationToken ct,
        [Description("Exact target id from list_targets. Optional.")] string? targetId = null,
        [Description("Substring of the tab URL to match, e.g. 'localhost:5555'. Optional.")] string? urlContains = null)
    {
        try
        {
            var chosen = await session.AttachAsync(targetId, urlContains, ct);
            return $"Attached to: {chosen.Title}\nurl: {chosen.Url}\nid: {chosen.Id}\nConsole capture is now active for this tab.";
        }
        catch (Exception ex)
        {
            return CdpHint(ex);
        }
    }

    [McpServerTool(Name = "console_status")]
    [Description("Report whether the server is attached to a tab, which tab, and how many console entries are buffered.")]
    public string ConsoleStatus()
    {
        if (!session.IsAttached)
            return $"Not attached. CDP endpoint: {session.HttpEndpoint}. Call attach_target to begin.";

        var t = session.AttachedTarget!;
        return $"Attached to '{t.Title}' ({t.Url}).\nBuffered entries: {session.Snapshot().Count}.\nCDP endpoint: {session.HttpEndpoint}.";
    }

    [McpServerTool(Name = "read_console")]
    [Description("Return recent browser console entries (log/info/warn/error/debug) and uncaught exceptions captured from the attached tab, newest last. Filter by level and/or text, and cap how many are returned.")]
    public string ReadConsole(
        [Description("Only entries at this level: log, info, warning, error, debug, exception. Omit for all.")] string? level = null,
        [Description("Only entries whose text contains this substring (case-insensitive). Omit for all.")] string? contains = null,
        [Description("Maximum number of entries to return (newest). Default 100.")] int? limit = null)
    {
        if (!session.IsAttached)
            return "Not attached. Call attach_target first (e.g. urlContains='localhost:5555').";

        IEnumerable<ConsoleEntry> entries = session.Snapshot();

        if (!string.IsNullOrWhiteSpace(level))
            entries = entries.Where(e => string.Equals(e.Level, level, StringComparison.OrdinalIgnoreCase)
                                      || (level.Equals("warn", StringComparison.OrdinalIgnoreCase) && e.Level.Equals("warning", StringComparison.OrdinalIgnoreCase)));

        if (!string.IsNullOrWhiteSpace(contains))
            entries = entries.Where(e => e.Text.Contains(contains, StringComparison.OrdinalIgnoreCase));

        var list = entries.ToList();
        var take = limit is > 0 ? limit.Value : 100;
        if (list.Count > take)
            list = list.Skip(list.Count - take).ToList();

        if (list.Count == 0)
            return "No matching console entries.";

        var sb = new StringBuilder();
        foreach (var e in list)
        {
            sb.Append('[').Append(e.Timestamp.ToString("HH:mm:ss")).Append("] ");
            sb.Append(e.Level.ToUpperInvariant()).Append(": ");
            sb.Append(e.Text);
            if (!string.IsNullOrEmpty(e.Url))
            {
                sb.Append("  (").Append(e.Url);
                if (e.LineNumber is int ln) sb.Append(':').Append(ln);
                sb.Append(')');
            }
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "clear_console")]
    [Description("Clear the server-side buffer of captured console entries. Does not clear the browser's own console.")]
    public string ClearConsole()
    {
        session.Clear();
        return "Console buffer cleared.";
    }

    [McpServerTool(Name = "get_dom")]
    [Description("Return the live DOM tree of the attached tab as JSON, to a given depth. Use a small depth (e.g. 2-3) for an overview; -1 returns the entire tree (can be large).")]
    public async Task<string> GetDom(
        CancellationToken ct,
        [Description("Tree depth to return. Default 3. Use -1 for the full tree.")] int? depth = null)
    {
        if (!session.IsAttached) return "Not attached. Call attach_target first.";
        try
        {
            var doc = await session.GetDocumentAsync(depth ?? 3, ct);
            return JsonSerializer.Serialize(doc, Pretty);
        }
        catch (Exception ex) { return CdpHint(ex); }
    }

    [McpServerTool(Name = "query_selector")]
    [Description("Find element(s) in the attached tab by CSS selector and return their outerHTML. Set all=true to return every match; otherwise just the first.")]
    public async Task<string> QuerySelector(
        [Description("A CSS selector, e.g. '#app .k-grid' or 'button.save'.")] string selector,
        CancellationToken ct,
        [Description("Return all matches instead of only the first. Default false.")] bool? all = null)
    {
        if (!session.IsAttached) return "Not attached. Call attach_target first.";
        try
        {
            if (all == true)
            {
                var ids = await session.QuerySelectorAllAsync(selector, ct);
                if (ids.Count == 0) return $"No elements match '{selector}'.";
                var sb = new StringBuilder();
                sb.AppendLine($"{ids.Count} match(es) for '{selector}':");
                for (var i = 0; i < ids.Count; i++)
                {
                    var html = await session.GetOuterHtmlAsync(ids[i], ct);
                    sb.AppendLine($"--- [{i}] nodeId={ids[i]} ---");
                    sb.AppendLine(Truncate(html, 4000));
                }
                return sb.ToString().TrimEnd();
            }

            var nodeId = await session.QuerySelectorAsync(selector, ct);
            if (nodeId == 0) return $"No element matches '{selector}'.";
            var outer = await session.GetOuterHtmlAsync(nodeId, ct);
            return $"nodeId={nodeId}\n{Truncate(outer, 8000)}";
        }
        catch (Exception ex) { return CdpHint(ex); }
    }

    [McpServerTool(Name = "get_computed_styles")]
    [Description("Return the computed CSS styles for the first element matching a CSS selector in the attached tab.")]
    public async Task<string> GetComputedStyles(
        [Description("A CSS selector identifying the element.")] string selector,
        CancellationToken ct)
    {
        if (!session.IsAttached) return "Not attached. Call attach_target first.";
        try
        {
            var nodeId = await session.QuerySelectorAsync(selector, ct);
            if (nodeId == 0) return $"No element matches '{selector}'.";
            var styles = await session.GetComputedStylesAsync(nodeId, ct);
            return JsonSerializer.Serialize(styles, Pretty);
        }
        catch (Exception ex) { return CdpHint(ex); }
    }

    [McpServerTool(Name = "get_box_model")]
    [Description("Return the layout box model (content/padding/border/margin quads and width/height) for the first element matching a CSS selector.")]
    public async Task<string> GetBoxModel(
        [Description("A CSS selector identifying the element.")] string selector,
        CancellationToken ct)
    {
        if (!session.IsAttached) return "Not attached. Call attach_target first.";
        try
        {
            var nodeId = await session.QuerySelectorAsync(selector, ct);
            if (nodeId == 0) return $"No element matches '{selector}'.";
            var box = await session.GetBoxModelAsync(nodeId, ct);
            return JsonSerializer.Serialize(box, Pretty);
        }
        catch (Exception ex) { return CdpHint(ex); }
    }

    [McpServerTool(Name = "read_network")]
    [Description("List network requests captured from the attached tab (newest last), like the DevTools Network tab. Shows method, status, URL and size. Filter by HTTP method, URL substring, failed-only, or a specific status. Request POST bodies are included inline when present. Use get_request_detail for full headers/response body.")]
    public string ReadNetwork(
        [Description("Only this HTTP method, e.g. 'POST', 'GET'. Omit for all.")] string? method = null,
        [Description("Only requests whose URL contains this substring (case-insensitive). Omit for all.")] string? urlContains = null,
        [Description("Only requests that failed (network error or blocked, e.g. CORS). Default false.")] bool? failedOnly = null,
        [Description("Only requests with this HTTP status code, e.g. 500. Omit for all.")] int? status = null,
        [Description("Maximum number of requests to return (newest). Default 100.")] int? limit = null,
        [Description("Include the request POST body inline. Default true.")] bool? includeBody = null)
    {
        if (!session.IsAttached) return "Not attached. Call attach_target first.";

        IEnumerable<NetworkEntry> items = session.NetworkSnapshot();

        if (!string.IsNullOrWhiteSpace(method))
            items = items.Where(e => string.Equals(e.Method, method, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(urlContains))
            items = items.Where(e => e.Url.Contains(urlContains, StringComparison.OrdinalIgnoreCase));
        if (failedOnly == true)
            items = items.Where(e => e.FailureText is not null);
        if (status is int s)
            items = items.Where(e => e.Status == s);

        var list = items.ToList();
        var take = limit is > 0 ? limit.Value : 100;
        if (list.Count > take)
            list = list.Skip(list.Count - take).ToList();

        if (list.Count == 0)
            return "No matching network requests.";

        var showBody = includeBody ?? true;
        var sb = new StringBuilder();
        foreach (var e in list)
        {
            sb.Append('[').Append(e.Timestamp.ToString("HH:mm:ss")).Append("] ");
            sb.Append(e.Method).Append(' ');
            sb.Append(e.FailureText is not null ? "FAILED" : (e.Status?.ToString() ?? (e.Finished ? "?" : "pending")));
            sb.Append(' ').Append(e.Url);
            if (e.EncodedDataLength is long len) sb.Append("  ").Append(len).Append('B');
            sb.Append("  id=").Append(e.RequestId);
            sb.AppendLine();
            if (e.FailureText is not null)
                sb.Append("    failure: ").AppendLine(e.FailureText);
            if (showBody && !string.IsNullOrEmpty(e.PostData))
                sb.Append("    body: ").AppendLine(Truncate(e.PostData, 2000));
            else if (showBody && e.HasPostData)
                sb.AppendLine("    body: [present but not captured inline; use get_request_detail]");
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "get_request_detail")]
    [Description("Return full detail for one captured network request by its id (from read_network): method, URL, status, the request POST body, and the response body if Chrome still has it (works best for recent requests).")]
    public async Task<string> GetRequestDetail(
        [Description("The request id shown by read_network (id=...).")] string requestId,
        CancellationToken ct)
    {
        if (!session.IsAttached) return "Not attached. Call attach_target first.";

        var e = session.GetNetworkEntry(requestId);
        if (e is null) return $"No captured request with id '{requestId}'.";

        var sb = new StringBuilder();
        sb.Append(e.Method).Append(' ').AppendLine(e.Url);
        sb.Append("status: ").AppendLine(e.FailureText is not null
            ? $"FAILED - {e.FailureText}"
            : $"{e.Status} {e.StatusText}".Trim());
        if (e.MimeType is not null) sb.Append("mime: ").AppendLine(e.MimeType);
        if (e.ResourceType is not null) sb.Append("type: ").AppendLine(e.ResourceType);
        if (e.EncodedDataLength is long len) sb.Append("size: ").Append(len).AppendLine(" bytes");

        if (!string.IsNullOrEmpty(e.PostData))
        {
            sb.AppendLine("--- request body ---");
            sb.AppendLine(Truncate(e.PostData, 8000));
        }
        else if (e.HasPostData)
        {
            sb.AppendLine("--- request body: present but not captured inline ---");
        }

        try
        {
            var body = await session.GetResponseBodyAsync(requestId, ct);
            if (body is not null)
            {
                sb.AppendLine("--- response body ---");
                sb.AppendLine(Truncate(body, 8000));
            }
            else
            {
                sb.AppendLine("--- response body: no longer available ---");
            }
        }
        catch (Exception ex)
        {
            sb.Append("--- response body error: ").Append(ex.Message).AppendLine(" ---");
        }

        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "clear_network")]
    [Description("Clear the server-side buffer of captured network requests.")]
    public string ClearNetwork()
    {
        session.ClearNetwork();
        return "Network buffer cleared.";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + $"\n...[truncated {s.Length - max} chars]";

    private static string CdpHint(Exception ex) =>
        $"Browser debugging error: {ex.Message}\n\n" +
        "No debuggable Chrome was found. Checklist:\n" +
        " - Press play in Visual Studio (it launches Chrome with a remote-debugging\n" +
        "   port, which this server discovers automatically), or launch Chrome with\n" +
        "   --remote-debugging-port.\n" +
        " - At least one normal tab must be open.\n" +
        " - Auto-discovery reads chrome.exe command lines via WMI; if that is blocked,\n" +
        "   set BROWSER_CDP_ENDPOINT to the exact http://127.0.0.1:<port>.";
}
