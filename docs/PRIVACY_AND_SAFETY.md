# Privacy & Safety

Nothing is designed to keep your credentials, screen content, voice audio, and local files under your control.

## Data Handling

- **RAM-only live perception:** Live Call microphone audio, Computer Use screenshots, Set-of-Mark frames, and webcam game frames stay in memory and are never written to disk by default.
- **Encrypted secrets at rest:** Cloud API keys and ChatGPT OAuth access/refresh tokens are encrypted using **Windows DPAPI** (`DataProtectionScope.CurrentUser`). Nobody else (and no other Windows user account) can decrypt them.
- **No third-party auth relays:** ChatGPT sign-in uses direct OAuth 2.0 PKCE (`S256`) with `auth.openai.com`.
- **No telemetry:** Nothing sends zero analytics, crash reports, or usage tracking.
- **Screen-share privacy:** Enable **Hide capsule from screenshots and screen shares** to request Windows `WDA_EXCLUDEFROMCAPTURE`. Windows Server 2022 returned error 8 during validation. When a visible overlay lacks protection, the local capture engine falls back to BitBlt. External screen sharing can still show the overlay. Verify exclusion with the intended recorder before displaying private material.

## Computer Use Safety Guardrails

- **Ask before risky actions:** New profiles default to `FullAccess = false`. The policy requires individual confirmation for flagged payments, destructive deletions, submissions, credential interactions and shell commands even with Full Access enabled.
- **Scoped approvals:** Only the close-window category permits scoped approval. The executor checks the target again after approval.
- **Undo stack:** Tracks reversible actions so you can roll back cleanly when supported.
- **Instant human override:** Double-tap `Esc` (or press Stop on the HUD) to halt immediately. Deliberate physical mouse movement can interrupt guarded runs.
- **Password & secret redaction:** Password fields are redacted from grounding snapshots before reaching any LLM, and `AppMemoryStore` refuses to remember passwords or API keys.

Routine recording rejects steps targeting known password or redacted elements and checks action values for masked or recognized secrets. Pattern matching can miss unlabelled secrets. Set-of-Mark capture masks known sensitive rectangles before visual grounding.

## Local Server & MCP Security

- The built-in OpenAI-compatible API and MCP server bind strictly to loopback (`http://127.0.0.1:17870`) and require a bearer API key.
- External MCP servers are explicitly configured by you in `Data\mcp-clients.json`.

## Reporting Issues

See [SECURITY.md](../SECURITY.md) for responsible disclosure instructions.
