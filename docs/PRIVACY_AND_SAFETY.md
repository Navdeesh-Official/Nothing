# Privacy & Safety

Nothing is designed to keep your credentials, screen content, voice audio, and local files under your control.

## Data Handling

- **RAM-only live perception:** Live Call microphone audio, Computer Use screenshots, Set-of-Mark frames, and webcam game frames stay in memory and are never written to disk by default.
- **Encrypted secrets at rest:** Cloud API keys and ChatGPT OAuth access/refresh tokens are encrypted using **Windows DPAPI** (`DataProtectionScope.CurrentUser`). Nobody else (and no other Windows user account) can decrypt them.
- **No third-party auth relays:** ChatGPT sign-in uses direct OAuth 2.0 PKCE (`S256`) with `auth.openai.com`.
- **No telemetry:** Nothing sends zero analytics, crash reports, or usage tracking.
- **Screen-share privacy:** Enable **Hide capsule from screenshots and screen shares** to apply Windows `WDA_EXCLUDEFROMCAPTURE` to overlay windows.

## Computer Use Safety Guardrails

- **Ask before risky actions:** Enabled by default for payments, destructive deletions, credential screens, and shell commands.
- **Scoped approvals:** Approve actions for one specific app or task without turning off safety globally.
- **Undo stack:** Tracks reversible actions so you can roll back cleanly when supported.
- **Instant human override:** Double-tap `Esc` (or press Stop on the HUD) to halt immediately. Real hardware mouse/keyboard movement interrupts automated input cleanly without fighting your cursor.
- **Password & secret redaction:** Password fields are redacted from grounding snapshots before reaching any LLM, and `AppMemoryStore` refuses to remember passwords or API keys.

## Local Server & MCP Security

- The built-in OpenAI-compatible API and MCP server bind strictly to loopback (`http://127.0.0.1:17870`) and require a bearer API key.
- External MCP servers are explicitly configured by you in `Data\mcp-clients.json`.

## Reporting Issues

See [SECURITY.md](../SECURITY.md) for responsible disclosure instructions.
