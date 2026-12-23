# BrowserConsoleMcp

An MCP (Model Context Protocol) server that lets an AI agent read a live Chrome
tab's **console output**, **uncaught exceptions**, and **DOM / computed styles**
over the Chrome DevTools Protocol (CDP). Built for debugging the RosterMe web head
(and any other local web app) at e.g. `localhost:5555` without copy-pasting the
console by hand.

It is a stdio MCP server written in C# (.NET 10) using the official
`ModelContextProtocol` SDK. It talks raw CDP over a WebSocket, so it has no
third-party browser-automation dependency.

## How it works

```
Agent (Kiro)  --stdio MCP-->  BrowserConsoleMcp  --CDP WebSocket-->  Chrome tab
```

Chrome must be running with remote debugging enabled. The server probes the configured debugging HTTP
endpoint and also discovers live Chrome/WebView2 ports advertised by running processes. It lists page
targets across all reachable endpoints, lets you pick a tab, opens that tab's DevTools WebSocket, and
captures console/exception events into a ring buffer (last 2000 entries) that the agent can read on demand.
Each listed target includes its endpoint, so Visual Studio's ephemeral debugging port can be used without
replacing a fixed endpoint configuration.

## Tools

| Tool | Purpose |
|------|---------|
| `list_targets` | List open Chrome tabs so you can pick one |
| `attach_target` | Attach to a tab by `targetId` or `urlContains` (e.g. `localhost:5555`) |
| `console_status` | Show attach state and buffered entry count |
| `read_console` | Read captured console entries + exceptions (filter by level/text/limit) |
| `clear_console` | Clear the server-side buffer |
| `get_dom` | Dump the live DOM tree (depth-limited) |
| `query_selector` | Resolve a CSS selector to element outerHTML (first or all) |
| `get_computed_styles` | Computed CSS for the first match of a selector |
| `get_box_model` | Layout box model for the first match of a selector |

Console capture starts when you `attach_target`. `Runtime.enable` replays recently
buffered console output on attach, so messages logged just before attaching are
usually still captured.

## Prerequisites

1. **.NET 10 SDK** (already present on this machine).
2. **Chrome started with remote debugging.** Chrome will not enable the debugging
   port on an already-running default profile, so use a dedicated profile:

   ```powershell
   ./start-chrome-debug.ps1 -Port 9222 -Url http://localhost:5555
   ```

   or manually:

   ```powershell
   & "C:\Program Files\Google\Chrome\Application\chrome.exe" `
       --remote-debugging-port=9222 `
       --user-data-dir="$env:LOCALAPPDATA\BrowserConsoleMcp\chrome-debug-profile" `
       http://localhost:5555
   ```

## Build

```powershell
dotnet build -c Release
```

## Configure in Kiro

Add this to your MCP config (workspace `.kiro/settings/mcp.json` or user
`~/.kiro/settings/mcp.json`). Adjust the DLL path if you cloned elsewhere.

```json
{
  "mcpServers": {
    "browser-console": {
      "command": "dotnet",
      "args": [
        "C:\\Repos\\BrowserConsoleMcp\\bin\\Release\\net10.0\\BrowserConsoleMcp.dll"
      ],
      "env": {
        "BROWSER_CDP_ENDPOINT": "http://127.0.0.1:9222"
      },
      "disabled": false,
      "autoApprove": [
        "list_targets",
        "console_status",
        "read_console"
      ]
    }
  }
}
```

- `BROWSER_CDP_ENDPOINT` is optional; it defaults to `http://127.0.0.1:9222`.
  Set it if you run Chrome on a different port.
- `autoApprove` is optional and lists read-only tools that are safe to run
  without a prompt.

## Typical session

1. `./start-chrome-debug.ps1 -Url http://localhost:5555`
2. Ask the agent to attach: it calls `attach_target` with `urlContains="localhost:5555"`.
3. Reproduce the issue in the browser.
4. Ask the agent to `read_console` (optionally `level="error"`), or inspect an
   element with `query_selector` / `get_computed_styles`.

## Notes & limits

- Read-only. The server does not evaluate script or modify the page.
- One tab attached at a time; attaching again switches tabs.
- Buffer holds the most recent 2000 entries.
- CDP RemoteObjects are rendered best-effort (primitive value, else the engine's
  `description`/preview). Deeply nested object logs show the engine description
  rather than a full recursive expansion.
