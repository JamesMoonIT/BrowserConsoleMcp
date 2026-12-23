using System.Diagnostics;
using System.Management;
using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace BrowserConsoleMcp.Cdp;

/// <summary>
/// Discovers the CDP (remote-debugging) HTTP endpoints of running Chrome/WebView2
/// processes without the caller needing to know their ports.
/// </summary>
public static partial class ChromeDiscovery
{
    [GeneratedRegex(@"--remote-debugging-port=(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex PortRegex();

    [GeneratedRegex(@"--user-data-dir=(?:""(?<quoted>[^""]+)""|(?<unquoted>\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex UserDataDirRegex();

    /// <summary>
    /// Finds one live CDP HTTP endpoint, preferring an instance serving a localhost page.
    /// </summary>
    public static async Task<string?> DiscoverAsync(CancellationToken ct)
    {
        var endpoints = await DiscoverEndpointsAsync(ct).ConfigureAwait(false);
        return endpoints.FirstOrDefault();
    }

    /// <summary>
    /// Finds all live CDP HTTP endpoints advertised by running Chrome/WebView2
    /// processes. Localhost-serving endpoints are returned first.
    /// </summary>
    public static async Task<IReadOnlyList<string>> DiscoverEndpointsAsync(CancellationToken ct)
    {
        var ports = ReadDebugPortsFromProcesses();
        if (ports.Count == 0)
            return [];

        var live = new List<(string Endpoint, bool HasLocalPage)>();
        foreach (var port in ports)
        {
            var endpoint = $"http://127.0.0.1:{port}";
            var targets = await TryListPagesAsync(endpoint, ct).ConfigureAwait(false);
            if (targets is null)
                continue;

            var hasLocalPage = targets.Any(t =>
                t.Url.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                t.Url.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase));
            live.Add((endpoint, hasLocalPage));
        }

        return live
            .OrderByDescending(x => x.HasLocalPage)
            .Select(x => x.Endpoint)
            .ToList();
    }

    // Both a standalone Chrome (the web head, launched by Visual Studio) and the
    // Chromium that backs a MAUI/WinUI WebView2 host (the hybrid head) speak CDP.
    private static readonly string[] BrowserProcessNames =
        ["chrome.exe", "msedgewebview2.exe"];

    /// <summary>
    /// Distinct remote-debugging ports found across all CDP-capable browser
    /// processes (Chrome and WebView2 hosts).
    /// </summary>
    private static HashSet<int> ReadDebugPortsFromProcesses()
    {
        var ports = new HashSet<int>();

        // WMI exposes the full command line, which is where the port lives.
        // (Process.GetProcessesByName does not give us the arguments.)
        foreach (var name in BrowserProcessNames)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    $"SELECT CommandLine FROM Win32_Process WHERE Name = '{name}'");
                foreach (var mo in searcher.Get())
                {
                    var cmd = mo["CommandLine"] as string;
                    if (string.IsNullOrEmpty(cmd))
                        continue;

                    var m = PortRegex().Match(cmd);
                    if (m.Success && int.TryParse(m.Groups[1].Value, out var port) && port > 0)
                        ports.Add(port);

                    var userData = UserDataDirRegex().Match(cmd);
                    if (userData.Success)
                    {
                        var userDataDir = userData.Groups["quoted"].Success
                            ? userData.Groups["quoted"].Value
                            : userData.Groups["unquoted"].Value;
                        AddActivePortFile(userDataDir, ports);
                    }
                }
            }
            catch
            {
                // WMI can be unavailable/denied in some environments; discovery just
                // skips this process name and the caller falls back as needed.
            }
        }

        return ports;
    }

    private static void AddActivePortFile(string userDataDir, HashSet<int> ports)
    {
        try
        {
            var activePortPath = Path.Combine(userDataDir, "DevToolsActivePort");
            var firstLine = File.ReadLines(activePortPath).FirstOrDefault();
            if (int.TryParse(firstLine, out var activePort) && activePort > 0)
                ports.Add(activePort);
        }
        catch
        {
            // The process may exit or the profile may be inaccessible while discovery runs.
        }
    }

    private static async Task<IReadOnlyList<CdpTarget>?> TryListPagesAsync(
        string endpoint, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
            var targets = await http.GetFromJsonAsync<List<CdpTarget>>(
                endpoint.TrimEnd('/') + "/json", ct).ConfigureAwait(false);
            return targets is null
                ? Array.Empty<CdpTarget>()
                : targets.Where(t => string.Equals(t.Type, "page", StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch
        {
            return null;
        }
    }
}
