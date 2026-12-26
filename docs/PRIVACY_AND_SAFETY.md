# Privacy & Safety

Nothing is designed to keep your credentials, screen content, voice audio, and local files under your control.

## Data Handling

- **Pixel-level sensitive-window blackout (v2.2.0+):** When enabled (default **ON** in new profiles), visible password managers, `CredentialUIBroker`, `consent`, lock screens, and authenticator/password URLs are masked solid black (`BGRA 0,0,0,255`) across DPI-aware multi-monitor bounds before frames reach OCR, Set-of-Mark, local vision, cloud APIs, or MCP. Captures covered ≥ 85% are flagged automatically.
- **Prompt-injection containment (v2.2.0+):** External UIA, CDP DOM, OCR, document, form, and tool output is wrapped inside `<untrusted_data>` delimiters (neutralizing embedded closing tags), preventing untrusted on-screen text from bypassing user confirmation on shell, file-write, MCP, credential/banking, payment, delete, or send actions.
- **RAM-only live perception:** Live Call microphone audio, Computer Use screenshots, Set-of-Mark frames, and webcam game frames stay in memory and are never written to disk by default.
- **Encrypted secrets at rest:** Cloud API keys, multi-key pools, and ChatGPT OAuth access/refresh tokens are encrypted using **Windows DPAPI** (`DataProtectionScope.CurrentUser`). Nobody else (and no other Windows user account) can decrypt them.
- **No third-party auth relays:** ChatGPT sign-in uses direct OAuth 2.0 PKCE (`S256`) with `auth.openai.com`.
- **No telemetry:** Nothing sends zero analytics, crash reports, or usage tracking.
- **Screen-share privacy:** Enable **Hide capsule from screenshots and screen shares** to request Windows `WDA_EXCLUDEFROMCAPTURE`. The capsule may briefly disappear while Windows applies the setting. If Windows rejects exclusion, the local BitBlt fallback and external recorders can still show the overlay. Verify exclusion with the intended recorder before displaying private material.

## Computer Use Safety Guardrails

- **3-tier security level (v2.3.0+):** Switch in Settings or the HUD context menu between **Smart** (asks before risky/sensitive actions), **Asking** (confirms every mutating action, including Tier-0 instant commands), and **Turbo** (full local access with no local confirmation prompts).
- **Execution posture (v2.2.0+):** Choose **Drive** (guarded input), **Dry Run** (previews redacted actions without clicking or typing), or **Tutor (Read-Only / Guide only)** (hard-blocks mutations at the actuator boundary).

- **Ask before risky actions:** New profiles default to `FullAccess = false`. The policy requires individual confirmation for flagged payments, destructive deletions, submissions, credential interactions and shell commands even with Full Access enabled.
- **Scoped approvals:** Only the close-window category permits scoped approval. The executor checks the target again after approval.
- **Undo stack:** Tracks reversible actions so you can roll back cleanly when supported.
- **Instant human override:** Double-tap `Esc` (or press Stop on the HUD) to halt immediately. Deliberate physical mouse movement can interrupt guarded runs.
- **Password & secret redaction:** Password fields are redacted from grounding snapshots before reaching any LLM, and `AppMemoryStore` refuses to remember passwords or API keys.
- UI Automation checks editable field labels and identifiers before collecting values. In Edge and Chrome, the CDP bridge also checks input attributes, suppresses duplicate text under sensitive controls and rechecks fields after focus. Recognized password-manager tabs return masked form and page text.

Routine recording rejects steps targeting known password or redacted elements and checks action values for masked or recognized secrets. Pattern matching can miss unlabelled secrets. Set-of-Mark capture masks known sensitive rectangles before visual grounding.

## Local Server & MCP Security

- The built-in OpenAI-compatible API and MCP server bind strictly to loopback (`http://127.0.0.1:17870`) and require a bearer API key.
- External MCP servers are explicitly configured by you in `Data\mcp-clients.json`.

## Reporting Issues

See [SECURITY.md](../SECURITY.md) for responsible disclosure instructions.
