# MCP for agents

Strim exposes one MCP server so an AI agent can read the connected account's playlists and watchlist. The first
increment is **read-only**: it searches titles and reports the caller's own marks, and it changes nothing. Hermes is
the first trial client; any other MCP agent, such as Zana, uses the same interface.

## What is published

Transport: JSON-RPC 2.0 over HTTP, `POST /api/mcp`, `Accept: application/json`. Methods: `initialize`, `ping`,
`notifications/initialized`, `tools/list` and `tools/call`. Errors use the standard codes (-32700 parse, -32600 invalid
request, -32601 unknown method, -32602 invalid params); a tool that fails answers `isError: true` with a plain
sentence, never a provider message. Every tool also returns `structuredContent` for clients without UI support.
Every non-GET API route validates Strim's antiforgery token, so every call sends `X-CSRF-TOKEN` beside the session
cookie; the token comes from `GET /api/auth/csrf-token` with the same cookie jar.

| Tool | Answers |
|---|---|
| `playlists_list` | The playlists the account owns (`role: owner`) and those shared with it (`role: viewer`, with `ownerName`), by `playlistId`, so alike names are told apart. |
| `titles_search` | Films, series and channels of one accessible playlist: display title, `year` when known, `kind`, `group`, `groupId`, `enabled`, the caller's `seen`/`rating`/`watchlist`, and a reusable `titleKey`. Film variants and series episodes collapse into one title, as the Library's titles path does; `total` and paging count titles, not entries. Paged by `offset`/`limit` (20 at most). |
| `watchlist_search` | The caller's own watchlisted films and series, whether or not a playlist holds them; filter by title text with `query`. With `playlistId`, each title reads `availability: available \| switched-off \| absent` and its group. Availability resolves the exact title key, however many matches a title has. |

The agent resolves its identity from the Strim session: every call runs with that account's existing permissions. An
owner reaches their switched-off groups with `includeDisabledGroups: true`; a viewer can never reveal the groups the
owner switched off, and a playlist the caller may not read answers like a missing one. When a title is in both an
enabled and a switched-off group, the enabled version supplies the answer.

Never in an answer or a log: provider addresses, stream addresses, share codes, Library keys, cache paths or another
person's marks. When a read fails, only the exception type and the playlist id reach the log from the MCP layer,
never the exception message.

## Registration

`api/Program.cs` maps the route beside the other endpoint registrations with `app.MapMcpEndpoints();`, after
`app.UseRouting()` and the authentication middleware, so `POST /api/mcp` uses the normal Strim session, antiforgery
token, rate limit and security headers. No hosted service and no separate listener are involved.

**Cloudflare Access:** on the protected deployment (strim.plis.dev), Cloudflare Access guards `/api/*`. The MCP
client must finish the Access sign-in first and send the Access session cookie together with the Strim session
cookie; without it the edge rejects the request before it reaches Strim.

## Connect Hermes

Hermes reads MCP servers from `mcp_servers` in its agent configuration at `~/.hermes/config.yaml`. Add one entry per
server; the same server works for Zana and other streamable-HTTP clients with their own configuration shape.

The client needs the account's session cookies and an antiforgery token. Sign in once, then fetch the token. Every
request below both sends (`-b jar.txt`) and saves (`-c jar.txt`) the jar, so the Cloudflare Access cookie obtained
first is sent along on every later request, including the CSRF token requests:

```bash
base=https://strim.example
# On the protected deployment, finish the Cloudflare Access sign-in in a browser first and
# export its CF_Authorization cookie into jar.txt before continuing.
csrf=$(curl -sS -b jar.txt -c jar.txt "$base/api/auth/csrf-token" | sed -E 's/.*"token":"([^"]+)".*/\1/')
curl -sS -b jar.txt -c jar.txt -H "X-CSRF-TOKEN: $csrf" -H 'Content-Type: application/json' -d '{"userName":"you@example.com","password":"..."}' "$base/api/auth/login"
token=$(curl -sS -b jar.txt -c jar.txt "$base/api/auth/csrf-token" | sed -E 's/.*"token":"([^"]+)".*/\1/')
printf '%s\n' "$token"
```

`jar.txt` then holds `__Host-strim.auth`, `__Host-strim.csrf` and `CF_Authorization`; in local development the Strim
cookies are `strim.auth` and `strim.csrf`. The token printed last is the `X-CSRF-TOKEN` header below. Store the jar in
a private directory (`chmod 600 jar.txt`); the cookies and the token are live credentials.

Add the server to `~/.hermes/config.yaml`:

```yaml
mcp_servers:
  strim:
    type: http
    url: https://strim.example/api/mcp
    headers:
      Cookie: "__Host-strim.auth=<value from jar.txt>; __Host-strim.csrf=<value from jar.txt>; CF_Authorization=<value from jar.txt>"
      X-CSRF-TOKEN: "<token printed above>"
```

Use the same base URL in the `url` field as in the sign-in commands above. The session cookie renews as it is used;
when it expires, sign in again, fetch a fresh token and update both headers. Agents that cannot send a cookie and a
header cannot connect yet; no other credential exists.

## Trial run

```bash
token=$(curl -sS -b jar.txt -c jar.txt https://strim.example/api/auth/csrf-token | sed -E 's/.*"token":"([^"]+)".*/\1/')
mcp() { curl -sS -b jar.txt -c jar.txt -H "X-CSRF-TOKEN: $token" -H 'Content-Type: application/json' -H 'Accept: application/json' -d "$1" https://strim.example/api/mcp; }
mcp '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"hermes","version":"1"}}}'
mcp '{"jsonrpc":"2.0","method":"notifications/initialized"}'
mcp '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
mcp '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"playlists_list","arguments":{}}}'
mcp '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"titles_search","arguments":{"playlistId":"<id>","query":"harbour"}}}'
mcp '{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"watchlist_search","arguments":{"playlistId":"<id>"}}}'
```

Then ask Hermes in words: "Which of my playlists is called Home?", "Is Harbour Lights in it?", "What is on my
watchlist that Home does not have?". The general rate limit applies (100 requests a minute per address).

## Verification notes

- The criterion that named `LibrarySearchBrowserTests.cs` is checked with the `ApiClient` tests in
  `api.Tests/McpServerTests.cs`: those browser tests need Chromium (`STRIM_BROWSER_TESTS`) and cannot assert
  structured MCP JSON, while the same rules are asserted directly against the MCP answers, and the route itself is
  exercised over HTTP.
- Playlist work runs through `PlaylistPipeline` and the `PlaylistJobGate`, and a read that fails answers a neutral
  sentence while only the exception type and the playlist id go to the log from the MCP layer.

## Rollback

Remove `app.MapMcpEndpoints();` from `api/Program.cs` and delete `McpEndpoints.cs` and `McpServer.cs`; playlists, marks
and player links are untouched. Remove the `strim` entry from `~/.hermes/config.yaml` on the agent side. Run
`dotnet test` to confirm the dependent tests in `api.Tests/McpServerTests.cs` are gone with the implementation.
There is no schema migration or persistent data conversion and no special backup procedure. Later preference and
group operations are reversed through Strim's own controls.
