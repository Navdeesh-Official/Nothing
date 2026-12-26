# Changelog

## 2.6.0

### Changed
- **Replies stay in the overlay.** Sending from the small overlay no longer closes it. Replies, pictures and errors appear there as they arrive, and you can keep asking. The overlay grows to fit and then scrolls. Use **+** to start a new chat.
- Nothing is copied to your clipboard unless you press **Copy**.
- **Full chat works like a regular window.** It has a taskbar button, minimize and maximize, resizes from any edge, and reopens where you left it. `Esc` cancels but no longer hides it.
- If you hide Nothing while it is working, a notice tells you when the reply is ready. The first time you close it, a notice explains that it is still running.
- Nothing opens with a new chat. Earlier chats stay in the history.

### Fixed
- Numbers in numbered lists were cut off.
- Release notes in the update window are now formatted.

## 2.5.0

### Added
- **Model library:** Open **Settings → Model library** to search Hugging Face, see which models suit your PC, and download, switch or delete them. Downloads show progress, continue after an interruption and are checked before use. Vision models include the file they need to read images.
- **Speech and image downloads:** Get more accurate or multilingual speech models, or install local image generation, from the same window.
- You can now keep more than ten local models.

### Fixed
- **Speech works after a normal install.** The speech engine and an English model are now included. Earlier installers left them out.
- **Image generation works after a normal install** once downloaded from the model library.
- Computer Use answers questions such as "What is this page about?" in words when a local model is selected. Small models could respond with a made-up checklist.
- QR codes and barcodes no longer need Python. The webcam now falls back to the Windows camera API when Python isn't installed.
- Live Call lists only the voices your PC can play, and says why when it can't use the microphone.
- The slim edition can download the local model engine from the model library.

## 2.4.1

### Fixed
- The installer and the update check no longer fail on networks where GitHub limits API requests, such as busy offices, schools and VPNs. They now fall back to GitHub's regular download links. Downloads are still verified with SHA-256.

New in 2.4: light mode, six accent colors with matching afterlight artwork, custom shortcuts, a redesigned app and Computer Use fixes. See 2.4.0 in the changelog.

## 2.4.0

### Added
- **Light mode and accent colors:** Choose dark or light mode and one of six accents: White (default), Iris, Ocean, Mint, Amber or Rose. The afterlight artwork follows the accent, and your choice is saved.
- **More custom shortcuts:** Settings, workspace, chat, Computer Use HUD and replay actions can now be assigned their own keys. Right-click a shortcut to reset it. Conflicts are checked by where each shortcut applies.

### Changed
- Redesigned the overlay, chat, settings and Computer Use HUD, with matching artwork for light mode.

### Fixed
- Computer Use could skip the first field of a form after the HUD closed and still report success. It now restores and checks the target window before typing.
- Saved routines now keep timer durations and checklist items.

## 2.3.0

### Added
- **Local Computer Use profiles (`Smart` / `Fast`):** Choose between **Smart** (highest accuracy with built-in vision, prioritizing `Qwen3.5-4B` with automatic layer-split across dedicated + integrated GPUs when VRAM is tight) and **Fast** (prioritizing dedicated-GPU speed with `Qwen3.8-4B` and optional `Vocaela-500M` visual sidecar, falling back to `MiniCPM5-2B` / `Qwen3.8-2B`) from Settings or the HUD Engine menu.
- **3-tier Computer Use security level (`Smart` / `Asking` / `Turbo`):** Switch in Settings or the HUD context menu between **Smart** (asks only before risky or sensitive actions), **Asking** (confirms every mutating action, including Tier-0 instant commands), and **Turbo** (full local access with no confirmation prompts or guardrails). External Computer Use MCP clients continue enforcing a separate human-only confirmation gate.
- **Screen-context speech transcription (`ScreenVocabularyCorrector`):** Extracts visible non-sensitive terms from the active window title and UI elements (excluding password/redacted fields and password managers) and aligns spoken dictation phonetically across all STT backends (Parakeet TDT, faster-whisper, native whisper.cpp `prompt`, Windows Speech) — including split words and spelled-out letter sequences — so on-screen names are transcribed accurately without corrupting common English words.
- **Zero-VLM pixel-polarity chess tracking (`ChessBoardVision` / `ChessEngine`):** Deterministically tracks opening positions, legal moves, captures, castling, en passant, and rematch resets directly from board pixels in local mode so small local models no longer stall on VLM FEN hallucinations.
- **Resilient local structured inference & diagnostics:** Sanitizes lone UTF-16 surrogates, null characters, and mid-conversation `system` roles; keeps `id_slot = 0` safe under `--parallel 1`; writes redacted diagnostic errors to `Data\logs\cu-errors.log`; auto-recovers from context overflows, KV/slot glitches, `json_schema` rejections, and Vulkan HTTP 500s (resetting session, disabling `cache_prompt`/strict grammar, trimming stale history, and retrying on CPU when needed); and keeps VRAM headroom when running the `Vocaela-500M` sidecar alongside a main GPU model.

### Fixed
- **Fast-mode chess reliability & history compaction:** Compacts stale board briefings out of older turns while keeping the latest turn and recent move log, strictly preserving role alternation and keeping prompt tokens compact across long games instead of bloating VRAM or triggering `"The model couldn't process this prompt"` errors.
- **False-positive `"Complete the sensitive step manually."` on normal websites:** `RunVocaelaDirectAsync` no longer blocks entire pages (such as LinkedIn profiles) just because an unrelated element is password/redacted; it checks only password-manager windows and the actual target element under the predicted click, and falls back gracefully to the main planner if Vocaela declines, misses, or errors.
- **Hide Computer Use–only models from Chat:** `Vocaela-500M` and `Mage-VL-Cowork` are now marked `IsComputerUseOnly` and excluded from Chat model pickers, hotkeys, and vision auto-switching while remaining fully available inside Computer Use.
- **Chess/search reliability:** Capped repeated chess FEN sync failures and invalid JSON retries with clear messages, and auto-redirected bare Google/Bing/DuckDuckGo `web(go)` calls with query text to direct search URLs.

## 2.2.0

### Added
- **Pixel-level sensitive-window blackout (`ScreenCaptureEngine`):** Automatically masks visible password managers, `CredentialUIBroker`, `consent`, lock screens, and authenticator/password URLs solid black (`BGRA 0,0,0,255`) across DPI-aware multi-monitor bounds before frames reach OCR, Set-of-Mark, local vision, cloud APIs, or MCP. Flags captures when ≥ 85% covered; toggle in Settings (default **ON**).
- **Prompt-injection containment & deterministic escalation guard:** Wraps external UIA, CDP DOM, OCR, document, form, and tool output inside `<untrusted_data>` delimiters (neutralizing embedded closing tags), detects instruction-override/escalation phrases, and prevents untrusted on-screen text from bypassing user confirmation on shell, file-write, MCP, credential/banking, payment, delete, or send actions.
- **Execution Posture (`Drive` / `Dry Run` / `Tutor (Read-Only)`):** First-class mode selector in Settings and the HUD Options menu. **Tutor** hard-blocks mutations at the actuator boundary (`SendInput` count stays `0`); **Dry Run** previews exact redacted actions without injecting clicks or keystrokes.
- **Opt-in Computer Use MCP server (`/mcp/computer-use`):** Disabled by default on loopback `127.0.0.1:17870` with a separate DPAPI-encrypted bearer key, strict Origin/Host checks, blackout-filtered `capture_screen`, desktop control tools (`list_apps`, `get_app_state`, `annotate`, `click_ref`, `type_text`, `press_key`, `scroll`, `wait`, `undo_last`), unbypassable human-only local `Allow Once` Confirm gate, and one-click client config snippets for Claude Code, Codex, Cursor, Gemini CLI, and `opencode`.
- **Multi-key pool rotation & `429` cooldown failover:** Remote providers now accept DPAPI-encrypted extra API key pools with SHA-256-indexed round-robin selection, exponential backoff on HTTP `429`/quota errors, and optional fallback model failover.
- **Built-in `Doctor` diagnostics:** Added `Nothing.exe --doctor` CLI mode and a **Run Health Check** button in Settings checking OS/DPI, DXGI/BitBlt warm & cold latency, sensitive-window blackout, UIA3, Chrome/Edge CDP, OCR packs, mic/STT, TTS voices, `llama-server`/Vulkan, ChatGPT OAuth presence, and port `17870`.
- **Background CDP helpers & non-cursor-hijacking mode:** Added `BackgroundMode` preference enforcing UIA patterns without moving the cursor or stealing focus, plus `ListBackgroundTabsAsync` / `OpenBackgroundTabAsync` on `BackgroundCdpJobRunner`.
- **Optional Realtime WebSocket voice/vision adapter (`RealtimeVoiceClient`):** Built-in `ClientWebSocket` support for Gemini Live and OpenAI Realtime with diff-gated blackout-filtered frames and instant barge-in cancel, keeping local Parakeet/Whisper → LLM → Edge/OneCore as the default offline pipeline.
- **Bilingual/Hinglish zero-LLM instant commands & anti-echo tuning:** Added configurable alias registration and Hinglish system commands (volume, mute, brightness, desktop, screenshot, lock, snap, tabs, scroll, edit, `<app> kholo`), plus adaptive TTS speaker-echo gating with a `320 ms` decay hangover.

### Changed
- Tightened static `ComputerUseSchema.ActSystemPrompt` to **< 3,600 chars** while keeping all merged `v2.1.1` helpers (`inspect_context`, `scroll_until`, `batch_fill_form`, `type_into_element`, `press_keys`, `finish_or_ask`) and `<untrusted_data>` containment rules.
- Unified cleanly with all `v2.1.1` privacy, Stop-cancellation, DXGI layered-overlay, routine disambiguation, and desktop/browser benchmark improvements.

## 2.1.1

- Saved routines now require a unique name or voice alias. Say the name alone or use a command such as “Please run Mail report.” A partial match inside another request no longer starts a routine.
- Live-call history masks recognized secret values before storing utterances or summarizing earlier requests.

## 2.1.0

- **Privacy** masks sensitive fields in Windows and browser snapshots, form summaries and owned dialogs. Browser fills recheck the page after focus.
- **Stop** cancels a restarted run immediately, including pending inference reads.
- **Screen capture** handles layered overlays on Windows Server 2022 and samples DXGI visual signatures directly. OCR refreshes when small labels or privacy settings change.

- **Guide only** highlights steps while you control the desktop. Autonomous runs can pause and replan from the current screen.
- **Computer Use** checks targets before clicking, verifies field edits and rejects ambiguous browser tabs. Form filling supports up to five fields per batch.
- **Safety** requires individual approval for flagged high-impact actions. New profiles ask before unexpected window closes.
- **Local inference** requests structured output and prompt caching. A local process failure triggers one retry.
- **Desktop regression checks** cover WPF and Edge with an optional [Markdown scorecard](docs/BUILDING.md#desktop-benchmarks).

## 2.0.2 — Editable Model Dropdown, Submenus & UX Polish

### Fixed
- **Selected cloud model now displays cleanly:** Added the missing `PART_EditableTextBox` (with dark-mode styling and custom focus-free template) to `FieldCombo` in `Theme.xaml` so selecting any model in **Settings → Computer Use → Cloud model** immediately shows the chosen model name instead of a blank box. Synced `SelectedItem` and `SelectionChanged` thinking-level updates with `e.AddedItems`, `DropDownClosed`, and `LostFocus`.
- **Submenus & checkmarks in context menus:** Added the missing `PART_Popup` submenu host, `SubArrow` chevron (`▸`), and `CheckGlyph` (`✓`) indicator to `MenuItem` in `Theme.xaml` so **Cursor speed**, **Engine**, **Routines**, and **Switch Ollama/LM Studio model…** submenus open and display active checks properly.
- **Visible `Expander` headers:** Fixed missing `TextElement.Foreground` propagation in `Theme.xaml`'s `Expander` template so headers like **Advanced options** and **Advanced settings** render brightly on dark backgrounds.
- **ComboBox text contrast & clipping:** Added explicit foreground propagation, `ContentTemplateSelector`, `TextTrimming="CharacterEllipsis"`, focus/open border highlights, and selected-item checkmarks to `FieldCombo`.
- **Settings UX consistency & auto-refresh:** Increased default heights of **Settings Hub** (`660`) and **Computer Use Settings** (`720`) to eliminate clipped checkboxes/controls, tightened **Speech language** labels so they don't truncate, auto-refreshed live ChatGPT account models when opening Computer Use Settings while signed in, and added Minimize (`—`) buttons across the remaining Settings windows (`ProviderSettingsWindow`, `MemorySettingsWindow`, `ImageSettingsWindow`, `ShortcutSettingsWindow`, `LocalAccessSettingsWindow`).

## 2.0.1 — Settings, OAuth & Stability Fixes

### Fixed
- **Settings windows Alt+Tab, click-outside & minimize:** All 7 Settings windows (`AppSettingsWindow`, `ComputerUseSettingsWindow`, `ProviderSettingsWindow`, `MemorySettingsWindow`, `LocalAccessSettingsWindow`, `ImageSettingsWindow`, `ShortcutSettingsWindow`) now run non-topmost (`Topmost = false`), appear in the Windows taskbar and Alt+Tab switcher (`ShowInTaskbar = true`), support `CanMinimize` (plus dedicated Minimize buttons on Settings Hub and Computer Use Settings), and `MainWindow` temporarily clears `Topmost` while Settings are open so clicking outside or pressing Alt+Tab switches away cleanly.
- **Connect ChatGPT stuck button & instant cancel:** Kept **Connect ChatGPT** clickable during browser sign-in by toggling it into **Cancel sign-in** (immediately cancels `HttpListener` and frees port `1455` on click, window close, or sign-out). Added closed-window and connection-test cancellation guards so closing Settings mid-flight never touches disposed controls.
- **OAuth callback resilience:** Ignored browser side requests (such as `/favicon.ico`) inside `ChatGptSubscriptionAuth.SignInWithBrowserAsync` so they never abort login, released `HttpListener` cleanly in `finally`, and surfaced real OAuth `error_description` messages.
- **ChatGPT live supported model list:** Updated `client_version` to `0.177.0`, filtered `ParseModelsPayload` to strictly listed & API-supported models (`visibility == "list"` and `supported_in_api != false`), sorted by `priority`, parsed `input_modalities` and `supported_reasoning_levels`, stopped mixing dead fallback slugs into live account dropdowns, updated fallback slugs to current Codex models (`gpt-6.2-sol`, `gpt-6.3-astra`, `gpt-6.1-terra`, `gpt-6-luna`), and dynamically synced **Default thinking** levels per selected model.
- **Reliability & crash prevention:** Fixed unguarded `DragMove()` calls in `LocalAccessSettingsWindow`, `ImageSettingsWindow`, and `ShortcutSettingsWindow`; added `try/catch` to `async void ShowLocalAccessSettings()`; fixed `ProviderConfig.IsConfigured` returning `true` for unsigned `ChatGptSubscription` entries; excluded duplicate unsigned ChatGPT template from `ProviderSettingsWindow`; guarded `MainWindow` shutdown/menu callbacks against `_quitting`; switched `Reset CU memory` to `AppPaths.Discover().Data`; added 1-shot retry without `reasoning.summary` when a ChatGPT model returns HTTP 400 rejecting `summary`.

## 2.0.0 — Open-Source Desktop Release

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
