# Local OpenAI-Compatible API & MCP Server

Nothing runs an optional loopback-only server on `http://127.0.0.1:17870` (open **Settings → Local API & MCP** to enable endpoints, rotate keys, or copy ready-to-paste client configs). All authenticated services stay strictly bound to `127.0.0.1`, enforce strict `Host`/`Origin` anti-DNS-rebinding checks with loopback-only CORS preflight, and require separate DPAPI-encrypted bearer tokens.

## Endpoints

| Endpoint | Purpose | Auth key |
| --- | --- | --- |
| `GET /health` | Minimal loopback liveness probe (`{"status":"ok","service":"nothing","version":"..."}`; no keys or config exposed) | Loopback only |
| `GET /v1/health` | Authenticated status summary (endpoint state, busy state, model counts) | API key |
| `GET /v1/models` | Lists available local, remote, ChatGPT subscription, and image models (disambiguates duplicate aliases with `@providerId`) | API key |
| `GET /v1/models/{id}` | Looks up a single model (supports IDs containing `/`, e.g. `openai%2Fgpt-4.1-mini`) | API key |
| `POST /v1/chat/completions` | OpenAI-compatible JSON and streaming SSE replies (supports local `llama.cpp`, InferSSD, remote APIs, ChatGPT subscription, PNG/JPEG vision data URLs, tools, `developer` role normalization, and `stream_options.include_usage`) | API key |
| `GET /v1/images/options` | Lists image checkpoints, LoRAs, presets, and defaults | API key |
| `POST /v1/images/generations` | Generates local images returned as `b64_json` with `seed`, `model`, `device`, `width`, `height`, and `mime_type` | API key |
| `POST /mcp` | Streamable HTTP Image MCP (`list_image_options`, `generate_image`) with `outputSchema` and `structuredContent` | Image MCP key |
| `POST /mcp/computer-use` | Opt-in Streamable HTTP Computer Use MCP (disabled by default; JSON-RPC 2.0, camelCase wire keys, protocol negotiation `2024-11-05`–`2025-11-25`, `202 Accepted` notifications) | Computer Use MCP key |

Remote and ChatGPT subscription chat requests use a separate concurrency pool so cloud calls never stall local GPU model loading.

## Image MCP Tools (`/mcp`)

- `list_image_options` — Lists installed Stable Diffusion checkpoints, LoRAs, sampler/scheduler choices, presets, and current defaults (returns both JSON text and `structuredContent`).
- `generate_image` — Generates images (including image-to-image and mask inpainting via base64 PNG/JPEG data URLs). Outputs are saved in **Nothing Workspace → MCP Images** and returned with file paths, `structuredContent`, and image previews.

### Hermes Agent Example

```yaml
mcp_servers:
  nothing_images:
    url: http://127.0.0.1:17870/mcp
    headers:
      Authorization: "Bearer ${NOTHING_IMAGE_MCP_KEY}"
    tool_timeout: 600
```

## Computer Use MCP Tools (`/mcp/computer-use`)

Disabled by default. Enable under **Settings → Computer Use → Advanced** or **Settings → Local API & MCP**, which both provide one-click **Copy config** menus for Claude Code, Codex, Cursor, Gemini CLI, and `opencode`.

- **Exposed tools:** `capture_screen` (blackout-filtered), `list_apps`, `get_app_state`, `annotate`, `click_ref`, `type_text`, `press_key`, `scroll`, `wait`, and `undo_last`.
- **Protocol compliance:** Exact MCP camelCase wire schema (`protocolVersion`, `serverInfo`, `inputSchema`, `isError`, `mimeType`, `additionalProperties`, `readOnlyHint`, `destructiveHint`, `idempotentHint`, `openWorldHint`), `MCP-Protocol-Version` negotiation, `202 Accepted` notifications, proper JSON-RPC error codes (`-32700`, `-32600`, `-32601`, `-32602`), and `405 Method Not Allowed` for unsupported stateless SSE `GET` / `DELETE` probes.
- **Security boundary:** Strict Origin/Host checks, separate DPAPI-encrypted bearer key, serialized screen/input execution, pixel-level sensitive-window blackout before returning captures, `<untrusted_data>` framing on screen/window text, full `SafetyGuard` evaluation on clicks/typing/keys/scrolls (including `Ctrl+Enter`, `Delete`, `Shift+Delete`, `Alt+F4`, `Win+R`, `Win+X`, `Win+L`, `Ctrl+Shift+Esc`), and an unbypassable human-only local **Allow Once** confirmation gate on mutating/high-risk actions (even if local Computer Use is set to **Turbo**).

### Claude Code Example (`.mcp.json`)

```json
{
  "mcpServers": {
    "nothing-computer-use": {
      "type": "http",
      "url": "http://127.0.0.1:17870/mcp/computer-use",
      "headers": {
        "Authorization": "Bearer <YOUR_CU_MCP_KEY>"
      }
    }
  }
}
```

### Codex CLI Example (`config.toml`)

```toml
[mcp_servers.nothing_cu]
url = "http://127.0.0.1:17870/mcp/computer-use"
bearer_token_env_var = "NOTHING_CU_MCP_KEY"
```

(The one-click **Copy config → Codex TOML** button emits `http_headers = { Authorization = "Bearer <key>" }` for immediate paste without setting an environment variable.)

## External MCP Servers (`Data\mcp-clients.json`)

Connect Nothing Computer Use to your own stdio or HTTP MCP servers under **Settings → Computer Use → Advanced → External MCP servers**, including a **Test & list tools** button to validate config and inspect discovered tools and errors.

```json
[
  {
    "name": "notes",
    "transport": "stdio",
    "command": "node",
    "args": ["server.js"],
    "env": { "NOTES_API_KEY": "..." },
    "enabled": true
  },
  {
    "name": "internal",
    "transport": "http",
    "endpoint": "http://127.0.0.1:8088/mcp",
    "headers": { "Authorization": "Bearer ..." },
    "enabled": true
  }
]
```

Saving updates immediately evicts stale or removed client connections, validates duplicate names, restricts transports to `stdio`/`http`, blocks non-`http`/`https` schemes, applies backoff for unreachable servers, reconnects automatically after transport drops, and wraps returned payloads in `<untrusted_data>`.

### OpenAI-Compatible `cURL` Test

```bash
curl http://127.0.0.1:17870/v1/chat/completions \
  -H "Authorization: Bearer $NOTHING_API_KEY" \
  -H "Content-Type: application/json" \
  -d '{
    "model": "nothing-0",
    "messages": [{"role": "user", "content": "Hello from local API"}]
  }'
```
