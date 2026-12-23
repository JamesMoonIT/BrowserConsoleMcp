namespace BrowserConsoleMcp.Cdp;

/// <summary>
/// A captured network request/response pair from the page. Fields fill in across
/// the request lifecycle: method/url/postData on send, status/mimeType on response,
/// and encodedDataLength/failure on completion.
/// </summary>
public sealed class NetworkEntry
{
    public required string RequestId { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public string Method { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? ResourceType { get; set; }

    /// <summary>Request POST body, when present (captured from the send event).</summary>
    public string? PostData { get; set; }

    /// <summary>Whether Chrome flagged that the POST body was truncated/not fully captured.</summary>
    public bool HasPostData { get; set; }

    public int? Status { get; set; }
    public string? StatusText { get; set; }
    public string? MimeType { get; set; }
    public long? EncodedDataLength { get; set; }

    /// <summary>Set when the request failed (e.g. a CORS block surfaces here).</summary>
    public string? FailureText { get; set; }
    public bool Finished { get; set; }
}
