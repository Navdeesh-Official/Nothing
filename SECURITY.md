# Security Policy

## Reporting a vulnerability

If you discover a security issue in Nothing (for example: DPAPI secret handling, OAuth PKCE callback validation, Local API auth bypass, or Computer Use SafetyGuard bypass), **please do not open a public issue**.

Instead, open a private security advisory via the repository's **Security → Advisories → Report a vulnerability** page on GitHub.

Include:
- Affected version / commit SHA
- Steps to reproduce
- Expected vs. actual security impact

## Security architecture highlights

- **Encrypted local credentials:** API keys and ChatGPT OAuth tokens are encrypted at rest with Windows DPAPI (`DataProtectionScope.CurrentUser`) inside `Data\`.
- **No third-party OAuth proxies:** Direct OAuth 2.0 PKCE (`S256`) login connects straight to `auth.openai.com` with state verification and loopback callback (`http://localhost:1455/auth/callback`).
- **RAM-only live perception:** Screen captures, webcam game frames, and Live Call microphone buffers stay in memory — never written to disk by default.
- **Explicit safety guardrails:** Risky Computer Use actions (payments, destructive deletes, arbitrary shell commands) can require user confirmation (`Ask before risky actions`).
- **Loopback-only local server:** The optional OpenAI-compatible API and MCP server bind strictly to `127.0.0.1:17870` with bearer token auth.
- **No hardcoded telemetry:** Nothing does not ship analytics or phone-home telemetry.
