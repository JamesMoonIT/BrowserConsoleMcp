using System.Text.Json.Serialization;

namespace BrowserConsoleMcp.Cdp;

/// <summary>A debuggable target as returned by the browser's /json HTTP endpoint.</summary>
public sealed class CdpTarget
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("webSocketDebuggerUrl")]
    public string? WebSocketDebuggerUrl { get; set; }

    /// <summary>The CDP HTTP endpoint that returned this target during multi-port discovery.</summary>
    [JsonIgnore]
    public string? HttpEndpoint { get; set; }
}
