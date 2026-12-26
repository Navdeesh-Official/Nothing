# Local OpenAI-Compatible API & MCP Server

Nothing runs an optional loopback-only server on `http://127.0.0.1:17870` (Open **Settings → Local API & MCP** to enable endpoints, copy keys, or rotate tokens). All services stay strictly bound to `127.0.0.1` and require separate DPAPI-encrypted bearer tokens.

## Endpoints

| Endpoint | Purpose | Auth key |
| --- | --- | --- |
| `GET /v1/models` | Lists available local/remote chat models and image checkpoints | API key |
| `POST /v1/chat/completions` | OpenAI-compatible JSON and streaming SSE replies (supports PNG/JPEG vision data URLs) | API key |
| `GET /v1/images/options` | Lists image checkpoints, LoRAs, presets, and defaults | API key |
| `POST /v1/images/generations` | Generates local images returned as `b64_json` | API key |
| `POST /mcp` | Streamable HTTP Image MCP (`list_image_options`, `generate_image`) | Image MCP key |
| `POST /mcp/computer-use` | Opt-in Streamable HTTP Computer Use MCP (disabled by default) | Computer Use MCP key |

## Image MCP Tools (`/mcp`)

- `list_image_options` — Lists installed Stable Diffusion checkpoints, LoRAs, and current defaults.
- `generate_image` — Generates images (including image-to-image and mask inpainting via base64 PNG/JPEG data URLs). Outputs are saved in **Nothing Workspace → MCP Images** and returned with previews and file paths.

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

Disabled by default. Enable under **Settings → Computer Use → Advanced** (or **Local API & MCP**), which also prints one-click configs for Claude Code, Codex, Cursor, Gemini CLI, and `opencode`.

- **Exposed tools:** `capture_screen` (blackout-filtered), `list_apps`, `get_app_state`, `annotate`, `click_ref`, `type_text`, `press_key`, `scroll`, `wait`, and `undo_last`.
- **Security boundary:** Strict Origin/Host checks, separate DPAPI-encrypted bearer key, pixel-level sensitive-window blackout before returning captures, and an unbypassable human-only local **Allow Once** confirmation gate on mutating actions (even if local Computer Use is set to **Turbo**).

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
