# Changelog

## 2.0.0 — Open-Source Desktop Release

*Created end to end using **Gemini Helium in Antigravity** on **Extra High effort**. Testing and manual verification were performed manually, with all resulting improvements and fixes implemented by the AI.*

### Added
- **Direct ChatGPT subscription sign-in (OAuth 2.0 PKCE):** Connect your own ChatGPT account directly inside **Settings → Computer Use** — pick any cloud model from your account and set its default thinking level (`Off`, `Low`, `Medium`, `High`, `XHigh`). Tokens are encrypted locally via Windows DPAPI, with automatic token refresh and optional one-click `~/.codex/auth.json` import.
- **Centered & remembered floating labels:** New on-screen labels appear cleanly in the center of the monitor by default (never blocking the HUD or top bar). Ask Nothing to place labels at a specific spot (e.g., *"put labels in the bottom right"*) and it remembers that preference.
- **Skydive-style permanent labels & widgets:** Pin notes, live counters, dual-player scoreboards (with `−`/`+`, round badge, Reset, Pause/Next, and `×` close), timers, clocks, and checklists directly on your desktop. Right-click any label to pin, copy, remember its position, reset to center, or remove.
- **Real-time camera & screen games:** Play **Rock-Paper-Scissors** vs. AI or use Nothing as a 2-player live referee with floating move tags and a permanent scoreboard, plus real-time *"watch my camera/screen and count…"* mode. Prefers your open Camera app window to avoid webcam locks, with a RAM-only OpenCV fallback.
- **Live Voice working memory & UI Navigation Graph:** During a Live Call, Nothing remembers start-to-end conversation context, previous instructions, mid-steps (both AI and user clicks), visited pages/URLs, and discovered buttons/menus so repeated navigation jumps straight there without re-searching. Strictly RAM-only and cleared when the call ends.
- **Hardware-adaptive local model selection:** `SystemHardwareInfo` dynamically inspects available RAM, CPU threads, and Vulkan free VRAM to size local models for any Windows PC.
- **Open-source documentation & community templates:** Added full architecture, customization, ChatGPT OAuth, Live Call memory, real-time games, privacy/safety, and build guides, plus real UI screenshots, GitHub issue/PR templates, and CI workflow.

### Changed
- **Unified Windows desktop application:** Removed the legacy split-edition build configuration so every build ships the full desktop feature set (Computer Use, Live Voice, local LLM, ChatGPT OAuth, image generation, Office tools, and MCP).
- **Double-click capsule toggle fix:** When no mode is active, double-clicking the HUD drag capsule toggles to the sleek idle orb without showing a stale **"Ready"** pill.
- **Settings cleanup:** Removed legacy third-party router auto-seeding/UI and removed the **Board arrow duration (s)** setting from Computer Use settings.
- **Renamed `PortablePaths` → `AppPaths`** across the codebase and updated launcher metadata to `Nothing desktop launcher`.

### Removed
- **Legacy split-edition packaging mode** (consolidated into the single full Windows desktop app).
- **Legacy third-party router integration** (replaced by direct ChatGPT subscription OAuth).
- **Dictate-at-cursor global shortcut & HUD action** (Live Voice call and HUD mic remain intact).
- **Board arrow duration setting** in Computer Use settings.
