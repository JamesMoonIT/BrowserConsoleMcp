namespace BrowserConsoleMcp.Cdp;

/// <summary>A single captured console message or thrown exception from the page.</summary>
public sealed record ConsoleEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Text,
    string? Source,
    string? Url,
    int? LineNumber);
