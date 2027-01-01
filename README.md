<p align="center">
  <a href="https://navdeesh-official.github.io/Nothing/">
    <img src="docs/assets/og-card.png" alt="Nothing: open-source Desktop AI for Windows 10 and 11" width="900" />
  </a>
</p>

<h1 align="center">Nothing</h1>

<p align="center">
  <strong>Open-source desktop AI for Windows 10 &amp; 11 — local GGUF models, full chat, editable Office creation, live voice, image generation, Computer Use, and an MCP server in one native app.</strong>
</p>

<p align="center">
  <a href="https://github.com/Navdeesh-Official/Nothing/releases/latest"><img src="https://img.shields.io/github/v/release/Navdeesh-Official/Nothing?label=release&style=flat-square&color=111827" alt="Latest Release" /></a>
  <a href="https://github.com/Navdeesh-Official/Nothing/releases/latest"><img src="https://img.shields.io/github/downloads/Navdeesh-Official/Nothing/total?style=flat-square&color=16a34a" alt="Total Downloads" /></a>
  <a href="https://navdeesh-official.github.io/Nothing/"><img src="https://img.shields.io/badge/website-live-111827?style=flat-square" alt="Product Website" /></a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4?style=flat-square" alt="Windows 10/11" />
  <img src="https://img.shields.io/badge/local%20AI-llama.cpp%20%7C%20Vulkan%20%7C%20CPU-1f2937?style=flat-square" alt="Local llama.cpp" />
  <img src="https://img.shields.io/badge/MCP-127.0.0.1%3A17870-111827?style=flat-square" alt="Loopback MCP Server" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green?style=flat-square" alt="MIT License" /></a>
</p>

<p align="center">
  <a href="https://navdeesh-official.github.io/Nothing/"><strong>Product Website</strong></a> •
  <a href="https://github.com/Navdeesh-Official/Nothing/releases/latest"><strong>Download v2.7.0</strong></a> •
  <a href="https://navdeesh-official.github.io/Nothing/?play=launch#demos"><strong>Watch Film</strong></a> •
  <a href="#complete-feature-suite">Capabilities</a> •
  <a href="#quick-start">Quick Start</a> •
  <a href="#local-api--mcp-server">MCP &amp; API</a> •
  <a href="#documentation">Docs</a>
</p>

---

**Nothing** is a native `.NET 10 WPF` desktop AI assistant built for everyday Windows 10 and 11 PCs. Run offline **GGUF models via `llama.cpp`** (Vulkan GPU or CPU, down to 4 GB VRAM), sign directly into your **ChatGPT subscription** over OAuth 2.0 PKCE, or add OpenAI, Claude, Gemini, OpenRouter, Groq, DeepSeek, Mistral, xAI, Ollama, or LM Studio.

If you are looking for an open-source Windows alternative to cloud-only desktop agents, **ChatGPT desktop**, **Anthropic Computer Use**, or **Operator** — with full chat, document Q&A, PowerPoint creation, local Stable Diffusion, voice, and privacy controls included — Nothing puts it in a single 144 MiB self-contained download with zero telemetry.

See **[what is new in v2.4.0](CHANGELOG.md#240)**: a redesigned app, light mode, six accent colors and custom shortcuts.

---

## Watch the film

<p align="center">
  <a href="https://navdeesh-official.github.io/Nothing/?play=launch#demos"><img src="docs/assets/film.webp" alt="The Nothing film: local chat, documents, Computer Use, Live Call, themes and shortcuts" width="840" /></a>
</p>

<p align="center"><a href="https://navdeesh-official.github.io/Nothing/?play=launch#demos"><strong>Watch in 1080p with sound (1:00)</strong></a></p>

The interface in the film is redrawn for close-ups. The Computer Use form scene is a real recording at 1×.

## Computer Use at 1× speed

These are unedited recordings of saved routines replaying locally. They do not measure how fast a model plans a new task. Click one to open it full size.

| Create a guest pass | Update a task board |
| --- | --- |
| [<img src="docs/assets/demo-form.webp" alt="Computer Use fills a six-field guest pass form" width="420" />](https://navdeesh-official.github.io/Nothing/?play=form#demos) | [<img src="docs/assets/demo-tasks.webp" alt="Computer Use adds and completes tasks, then exports them" width="420" />](https://navdeesh-official.github.io/Nothing/?play=tasks#demos) |
| **Write in Notepad** | **Start a rehearsal timer** |
| [<img src="docs/assets/demo-note.webp" alt="Computer Use writes a checklist in Windows Notepad" width="420" />](https://navdeesh-official.github.io/Nothing/?play=note#demos) | [<img src="docs/assets/demo-focus.webp" alt="A five-minute timer and floating checklist" width="420" />](https://navdeesh-official.github.io/Nothing/?play=focus#demos) |

**Recorded on:** Windows Server 2022 VM, Intel Xeon Platinum 8559C (8 logical processors), 32 GB RAM, no dedicated GPU, 1600 × 1200 virtual display.

---

## Complete Feature Suite

Nothing is not just a Computer Use loop. Every build ships the complete Windows desktop workspace:

| Pillar | What you get |
| --- | --- |
| **Desktop Chat & Thinking** | Streaming Markdown, syntax-highlighted code (AvalonEdit), collapsible reasoning, a model library that downloads GGUF models from Hugging Face, `Ctrl+0`–`Ctrl+9` for the first ten, multi-provider manager, and `IsComputerUseOnly` filtering so grounding models never clutter Chat. |
| **Interactive Reply Widgets** | Inline `bar`, `line`, `area`, `pie`, `donut`, `scatter`, and `progress` charts, sortable tables, metric cards, steps, timelines, persistent checklists, tabs, accordions, and option pickers. |
| **250-Page Document Q&A** | Attach PDFs, DOCX, DOC, ODT, RTF, PPTX, PPT, PPSX, ODP (up to **250 pages/slides · 100 MB**), plus TXT, Markdown, CSV, JSON, XML (up to 4 MB), and screenshots. Reads both text and rendered visual pages across batches. |
| **Agentic Tools & Office Creation** | Toggle Web search (DuckDuckGo / Bing RSS source cards), confirmation-gated PowerShell, and **Create files** (`Ctrl+T`) to generate editable `.pptx` decks, `.docx` reports, and standalone HTML in **8 built-in themes** (`Studio`, `Midnight`, `Botanical`, `Editorial`, `Ocean`, `Ember`, `Violet`, `Monochrome`) with embedded Excel chart workbooks. |
| **Local Image Generation** | Built-in `stable-diffusion.cpp` (Vulkan) with **DreamShaper 8 LCM** 4-step Fast & Detail presets, custom `.safetensors`/GGUF checkpoints, LoRA styles (`Cubism`, `Post-impressionism`, `Ukiyo-e`), image-to-image, and mask inpainting. |
| **Computer Use Automation** | **Smart** (`Qwen3.5-4B` vision with layer-split) / **Fast** (`Qwen3.8-4B` + `Vocaela-500M`) local profiles or **Direct ChatGPT OAuth**. 4-tier grounding (UIA3, CDP, OCR, Set-of-Mark), **Smart / Asking / Turbo** security tiers, **Drive / Dry Run / Tutor (Guide only)** postures, background CDP, reusable routines with `{{variables}}`, zero-VLM chess tracking, English & Hinglish instant commands, and double-tap `Esc` override. |
| **Live Voice & Working Memory** | Built-in offline `Whisper` speech recognition (more languages in the model library) with **`ScreenVocabularyCorrector`** phonetic alignment, neural TTS, adaptive echo gating, natural barge-in, optional Gemini Live / OpenAI Realtime WebSocket adapter, and a RAM-only UI Navigation Graph. |
| **Skydive Overlays & Camera Games** | Centered default floating labels with 9 remembered anchors, pinned notes, counters, timers, checklists, and live **Rock-Paper-Scissors** vs. AI or 2-player referee + diff-gated camera/screen counting. |
| **Privacy, Security & Doctor** | Pixel-level **sensitive-window blackout** (`BGRA 0,0,0,255`) before OCR/vision/cloud/MCP, `<untrusted_data>` prompt-injection containment, Windows DPAPI secret encryption, multi-key `429` failover, `Nothing.exe --doctor` diagnostics, and zero telemetry. |
| **Local API & MCP Server** | Loopback-only (`http://127.0.0.1:17870`) OpenAI-compatible `/v1` API, Image MCP (`/mcp`), and opt-in Computer Use MCP (`/mcp/computer-use`) with human-only `Allow Once` gating and snippets for Claude Code, Codex, Cursor, Gemini CLI, `opencode`, and Hermes. |

---

## Screenshots

| Full chat | Overlay |
| --- | --- |
| ![Local chat with an exhibition schedule](site/media/app/conversation-white.webp) | ![Compact overlay with a prompt](site/media/app/overlay-white.webp) |
| **Settings, dark with the white accent** | **Settings, light mode** |
| ![Dark settings](site/media/app/settings-white.webp) | ![Light settings](site/media/app/settings-light-white.webp) |

Choose dark or light mode and one of six accents: White (default), Iris, Ocean, Mint, Amber or Rose. The afterlight artwork changes with your choice.

![Nothing in all six accents, dark and light](docs/assets/accents.webp)

| Shortcut editor | Computer Use settings |
| --- | --- |
| ![Shortcut editor](site/media/app/keys-white.webp) | ![Computer Use settings](site/media/app/cloud-white.webp) |

---

## How Nothing Compares

| Capability | Nothing | Cloud-only desktop agents | CLI / script frameworks |
| --- | --- | --- | --- |
| Offline local GGUF (`llama.cpp` Vulkan/CPU) | Built in | No | Bring your own server |
| Direct ChatGPT subscription OAuth PKCE | Yes (DPAPI encrypted) | Vendor locked | Varies |
| Windows UIA3 + CDP + OCR + Set-of-Mark | All 4 tiers | Mostly screenshot only | 1–2 tiers |
| Chat, 250-page docs & editable Office decks | Built in | Chat only / cloud upload | No |
| Local Stable Diffusion + LoRA + inpainting | Built in (Vulkan) | No | No |
| Pixel-level sensitive-window blackout | Yes (`BGRA 0,0,0,255`) | No | Rare |
| Floating overlays, voice & RAM UI graph | Built in | Limited | No |
| License & telemetry | MIT · zero telemetry | Proprietary | Usually open source |

---

## Quick Start

### Option A — Single-Click Installer &amp; Live Auto-Updates (Recommended)

Download from **[GitHub Releases](https://github.com/Navdeesh-Official/Nothing/releases/latest)**:

| Package | Size | What's inside | Best for |
| --- | ---: | --- | --- |
| **`NothingSetup.exe`** | Single file | Monochrome per-user Windows installer (**no admin prompt**), Start Menu &amp; Desktop shortcuts, Windows Installed Apps uninstall entry, Full/Slim picker, SHA-256 verification, and offline ZIP auto-detection | First-time installs &amp; seamless upgrades |
| **`Nothing-v2.7.0-win-x64.zip`** | **~202 MiB** | Portable self-contained app + native `Nothing.exe` launcher + `llama.cpp` (Vulkan GPU &amp; CPU) + VC++ runtime + licenses + `Models/models.example.json` | Offline local GGUF **and** Cloud ChatGPT |
| **`Nothing-v2.7.0-win-x64-slim.zip`** | **~152 MiB** | Portable self-contained app + native `Nothing.exe` launcher + licenses + `Models/models.example.json` | Cloud ChatGPT or remote API users |
| **`SHA256SUMS.txt`** | — | SHA-256 digests for release assets | Verifying download integrity |

**Live in-app updates:** Open **Settings → Software updates** inside Nothing to check GitHub Releases automatically, verify `SHA256SUMS.txt`, swap binaries cleanly while keeping your **`Data/`** and **`Models/`** untouched, and restart automatically.

Extract anywhere on Windows 10/11 (x64) and run **`Nothing.exe`**. No weights or personal data are bundled. Verify checksums in PowerShell:

```powershell
Get-FileHash .\Nothing-v2.7.0-win-x64.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

### Option B — Build & Run from Source (.NET 10 SDK)

```powershell
git clone https://github.com/Navdeesh-Official/Nothing.git
cd Nothing

# Run the desktop app
dotnet run --project src/Nothing -c Release

# Quit Nothing from the notification area, then run regression checks
dotnet run --project tests/Nothing.ComputerUse.Tests/Nothing.ComputerUse.Tests.csproj -c Release

# Run health diagnostics on an installed build
.\Nothing.exe --doctor

# Include live WPF and local Edge fixtures on an unlocked Windows desktop
dotnet run --project tests/Nothing.ComputerUse.Tests -c Release -- --desktop --browser --scorecard scorecard.md
```

### Option C — Full Desktop Install (with Engines & Start Menu Shortcut)

Requires Windows 10/11 (x64 or ARM64), Python 3.11+, and Visual Studio C++ Build Tools + Windows SDK:

```powershell
python tools/package.py install
```

---

## Local API & MCP Server

Enable under **Settings → Local API & MCP** to serve on loopback **`http://127.0.0.1:17870`** with separate DPAPI bearer keys:

- **`/health` & `/v1/health`** — Minimal loopback liveness probe and authenticated server status summary (used by `Nothing.exe --doctor`).
- **`/v1`** — OpenAI-compatible `GET /v1/models`, `GET /v1/models/{id}` (including `/` IDs), streaming `POST /v1/chat/completions` (local GGUF, InferSSD, remote APIs, and ChatGPT subscription), `GET /v1/images/options`, `POST /v1/images/generations`.
- **`/mcp`** — Streamable HTTP Image MCP (`list_image_options`, `generate_image`) with `outputSchema` and `structuredContent`.
- **`/mcp/computer-use`** — Opt-in Computer Use MCP (disabled by default) with spec-compliant JSON-RPC 2.0/camelCase Streamable HTTP, blackout-filtered `capture_screen`, `list_apps`, `get_app_state`, `annotate`, `click_ref`, `type_text`, `press_key`, `scroll`, `wait`, `undo_last`, and a human-only **Allow Once** confirmation gate.

See **[docs/MCP_AND_LOCAL_API.md](docs/MCP_AND_LOCAL_API.md)** for Claude Code, Codex, Cursor, Gemini CLI, `opencode`, Hermes, and `cURL` examples.

---

## Default Keyboard Shortcuts

| Shortcut | Action |
| --- | --- |
| `Ctrl+Space` | Show / hide compact overlay |
| `Ctrl+I` | Switch between compact overlay and full chat |
| `Ctrl+T` | Focus tool switches (PowerShell, Web search, Create files) |
| `Ctrl+Shift+S` | Capture desktop screenshot and attach |
| `Alt+Space` | Show / hide the Computer Use HUD (`Ctrl+Shift+Space` is the fallback) |
| `Ctrl+Alt+V` | Start / end Live Call |
| `Ctrl+D` | Voice input inside the Computer Use HUD |
| `Ctrl+B` | Show / hide the chat sidebar |
| `Ctrl+,` | Open settings |
| `Ctrl+Shift+K` | Edit shortcuts |
| `Ctrl+0` – `Ctrl+9` | Switch local model slot |
| `Ctrl+N` | New chat |
| `Ctrl+Shift+Delete` | Delete active chat |
| `Ctrl+.` | Stop current reply |
| `Ctrl+Q` | Quit Nothing |
| `Esc` | Hide the overlay / cancel (double-tap `Esc` interrupts Computer Use) |

Change these in **Settings → Keyboard shortcuts**. Click a shortcut to record a new one, or right-click it to reset it. More actions are listed there without a default key.

---

## Architecture Snapshot

```mermaid
flowchart LR
    U["WPF Desktop UI & Full Chat"] --> E["InferenceEngine"]
    U --> T["Tools: Web · PowerShell · Office · SD"]
    H["HUD Capsule & Skydive Overlays"] --> C["ComputerUseController"]
    C --> A["Agent + SmartHarness"]
    C --> R["Realtime Games & Watch"]
    C --> V["Live Voice + RAM UI Graph"]
    A --> G["UIA3 · CDP · OCR · SoM + Blackout"]
    A --> E
    E --> O["ChatGPT OAuth PKCE"]
    E --> P["OpenAI · Claude · Gemini · Ollama"]
    E --> L["Local llama.cpp (Vulkan / CPU)"]
    M["Local API & MCP (127.0.0.1:17870)"] --> E
```

---

## Documentation

- **[Product Website](https://navdeesh-official.github.io/Nothing/)** — Interactive showcase, specs, and instant-play video theater
- **[Changelog](CHANGELOG.md)** — Release history (`v2.0.0` → `v2.7.0`)
- **[Desktop Chat, Docs & Agentic Tools](docs/DESKTOP_CHAT_AND_TOOLS.md)** — Interactive widgets, 250-page attachments, Office themes, and Stable Diffusion
- **[Local API & MCP Server](docs/MCP_AND_LOCAL_API.md)** — `/v1`, `/mcp`, `/mcp/computer-use`, and coding-agent snippets
- **[Architecture Overview](docs/ARCHITECTURE.md)** — Subsystems, execution loop, and regression baseline
- **[Customization Guide](docs/CUSTOMIZATION.md)** — Smart/Fast profiles, security tiers, anchors, voices, hotkeys, routines, and `models.json`
- **[Direct ChatGPT Subscription](docs/CHATGPT_SUBSCRIPTION.md)** — OAuth 2.0 PKCE setup, model/thinking picker, Codex CLI import
- **[Live Call & Working Memory](docs/LIVE_CALL_AND_MEMORY.md)** — Episodic call memory, UI Navigation Graph, and RAM-only privacy
- **[Real-Time Camera Games](docs/REALTIME_GAMES.md)** — Rock-Paper-Scissors vs. AI, 2-player referee, and camera/screen watch counters
- **[Privacy & Safety](docs/PRIVACY_AND_SAFETY.md)** — Blackout masking, `<untrusted_data>` containment, DPAPI, and loopback API
- **[Building from Source](docs/BUILDING.md)** — Prerequisites, portable releases, benchmarks, and repo layout

---

## Privacy & Security

- **Pixel-level sensitive-window blackout** masks visible password managers, credential dialogs, lock screens, and authenticator URLs to solid black before OCR, vision, cloud APIs, or MCP.
- **Prompt-injection containment** wraps external UIA, CDP DOM, OCR, document, and tool output inside `<untrusted_data>` tags.
- **API keys & OAuth tokens** are encrypted locally with Windows DPAPI (`CurrentUser`) in `Data\`.
- **Zero telemetry, no analytics, no third-party auth relays.**
- See **[SECURITY.md](SECURITY.md)** to report vulnerabilities privately.

---

## FAQ

<details>
<summary><strong>Does Nothing work without a dedicated GPU?</strong></summary>
Yes. Connect your ChatGPT subscription (or any cloud API) for fast execution with minimal local load, or download a compact model in **Settings → Model library** and run it on CPU — Nothing detects your RAM and CPU threads automatically.
</details>

<details>
<summary><strong>Is Nothing only for Computer Use automation?</strong></summary>
No. Alongside Computer Use, Nothing includes full streaming Markdown chat, collapsible thinking, interactive reply widgets, 250-page PDF and Office attachments, web search, approval-gated PowerShell, editable Word/PowerPoint/HTML creation, local Stable Diffusion image generation, live voice, and a loopback API and MCP server.
</details>

<details>
<summary><strong>Do I need an OpenAI API key to use Cloud mode?</strong></summary>
No. Cloud mode connects directly to your existing ChatGPT subscription via standard OAuth 2.0 PKCE (`S256`). Separate API keys for OpenAI, Claude, Gemini, OpenRouter, Groq, DeepSeek, Mistral, xAI, Ollama, and LM Studio are also supported.
</details>

<details>
<summary><strong>Are webcam images or Live Call recordings saved to disk?</strong></summary>
No. Live screen frames, webcam game frames, and Live Call audio buffers stay strictly in RAM and are discarded immediately.
</details>

---

## Contributing & License

Contributions are welcome. Read **[CONTRIBUTING.md](CONTRIBUTING.md)** for setup, coding guidelines, and the PR checklist.

Released under the **[MIT License](LICENSE)**. Third-party component licenses live in `assets/licenses/`.
