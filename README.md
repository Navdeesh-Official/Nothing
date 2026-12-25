<p align="center">
  <img src="docs/assets/nothing-icon.png" alt="Nothing icon" width="84" height="84" />
</p>

<h1 align="center">Nothing</h1>

<p align="center">
  <strong>Open-source Windows AI desktop agent with Computer Use, real-time camera games, Skydive-style floating overlays, Live Voice working memory, local <code>llama.cpp</code> inference, and direct ChatGPT subscription sign-in.</strong>
</p>

<p align="center">
  <a href="https://github.com/Navdeesh-Official/Nothing/releases/latest"><img src="https://img.shields.io/github/v/release/Navdeesh-Official/Nothing?label=release&style=flat-square&color=111827" alt="Latest Release" /></a>
  <a href="https://github.com/Navdeesh-Official/Nothing/releases/latest"><img src="https://img.shields.io/github/downloads/Navdeesh-Official/Nothing/total?style=flat-square&color=16a34a" alt="Total Downloads" /></a>
  <img src="https://img.shields.io/badge/built%20with-Gemini%20Helium%20in%20Antigravity%20(Extra%20High)-4285F4?style=flat-square" alt="Built with Gemini Helium in Antigravity (Extra High effort)" />
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4?style=flat-square" alt="Windows 10/11" />
  <img src="https://img.shields.io/badge/.NET-10%20WPF-512BD4?style=flat-square" alt=".NET 10 WPF" />
  <img src="https://img.shields.io/badge/local%20AI-llama.cpp%20%7C%20Vulkan%20%7C%20CPU-1f2937?style=flat-square" alt="Local llama.cpp" />
  <img src="https://img.shields.io/badge/auth-Direct%20ChatGPT%20OAuth-10a37f?style=flat-square" alt="Direct ChatGPT OAuth" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green?style=flat-square" alt="MIT License" /></a>
</p>

<p align="center">
  <a href="https://github.com/Navdeesh-Official/Nothing/releases/latest"><strong>⬇ Download v2.0.2</strong></a> •
  <a href="#screenshots--live-demos">Screenshots</a> •
  <a href="#why-nothing">Features</a> •
  <a href="#quick-start">Quick Start</a> •
  <a href="#customization">Customization</a> •
  <a href="#documentation">Docs</a> •
  <a href="#faq">FAQ</a>
</p>

---

**Nothing** turns any 64-bit Windows 10/11 PC into a fast, privacy-first AI workspace. Use **your own ChatGPT subscription directly via OAuth 2.0 PKCE**, connect **OpenAI / Anthropic Claude / Google Gemini / OpenRouter / Ollama / LM Studio**, or run **100% offline local GGUF models** tuned automatically to your hardware.

Built for speed, transparency, and community customization — **zero hardcoded laptop specs, zero third-party auth proxies, zero telemetry, and RAM-only live perception**.

> **Built End to End with Gemini Helium in Antigravity:** This entire project — architecture, C#/.NET 10 WPF implementation, Computer Use agent, Skydive-style overlays, Live Voice working memory, real-time camera games, direct ChatGPT OAuth PKCE integration, refinements, and documentation — was created using **Gemini Helium in Antigravity** on **Extra High effort**, end to end. Real-world testing and manual verification were performed manually, and every improvement and fix resulting from that testing was implemented by the AI.

---

## Launch Video (30 s · Real UI · With Sound)

Watch the 1080p launch film built directly from Nothing's real Windows WPF components:

<p align="center">
  <a href="https://github.com/Navdeesh-Official/Nothing/releases/download/v2.0.0/nothing-v2.0.0-launch.mp4">
    <img src="docs/assets/floating-labels-and-scoreboard.png" alt="Watch Nothing v2.0.0 Launch Video" width="880" />
  </a>
</p>

<p align="center">
  <a href="docs/assets/nothing-v2.0.0-launch.mp4"><strong>▶ Play / Download Launch Video (1080p MP4 · ~6 MB)</strong></a> •
  <a href="https://github.com/Navdeesh-Official/Nothing/releases/download/v2.0.0/nothing-v2.0.0-launch.mp4">Direct Release Stream</a>
</p>

---

## Screenshots & Live Demos

### Real-Time Skydive Overlays, Permanent Widgets & Live RPS Scoreboard
Centered floating labels by default, pinned sticky notes, dual-player **Rock-Paper-Scissors** live scoreboard (`−` / `+`, round badge, reset, pause, next round, `×` close), floating move tags, focus timer, and interactive checklists.

![Floating Labels, Permanent RPS Scoreboard, Timer & Checklist](docs/assets/floating-labels-and-scoreboard.png)

### Clean Computer Use HUD & Idle Orb
Expandable floating capsule for quick commands or double-click the drag handle to collapse into a sleek orb — **no stale "Ready" pill when idle**.

![Computer Use HUD Capsule and Compact Idle Orb](docs/assets/hud-capsule-and-orb.png)

### Direct ChatGPT Subscription Sign-In & Hardware-Adaptive Local Mode
Pick **Cloud · ChatGPT** to connect directly with your account, choose any cloud model, and set its default thinking level (`Off` → `XHigh`) — or switch to **Local · On-device**, which automatically sizes models to your PC's live GPU VRAM, RAM, and CPU threads.

| Cloud · Direct ChatGPT OAuth | Local · Hardware-Adaptive On-Device |
| --- | --- |
| ![Computer Use Settings — Cloud ChatGPT Mode](docs/assets/computer-use-settings-cloud.png) | ![Computer Use Settings — Local On-Device Mode](docs/assets/computer-use-settings-local.png) |

### Unified Settings Hub & Multi-Provider Manager
One clean monochrome hub for AI models, Computer Use, persistent Memory, Image generation, Local API & MCP, and keyboard shortcuts.

![Settings Hub and AI Models & Providers](docs/assets/settings-hub-and-providers.png)

---

## Live Demo Scenarios

Try these right out of the box with voice or text:

1. **Real-Time Rock-Paper-Scissors (vs. AI or 2-Player Referee)**
   - *"Play rock paper scissors with me"* or *"Play RPS first to 5"*
   - *"Referee rock paper scissors for Alex and Sam"*
   - Displays a center countdown (`3 → 2 → 1 → Shoot!`), live floating move tags, and a permanent interactive scoreboard. Captures from an open Camera/OBS window first to avoid webcam locks, with a RAM-only OpenCV fallback and manual voice throws.
2. **Real-Time Camera / Screen Watch & Counting**
   - *"Watch my camera and count pushups"*
   - *"Watch my screen and count every time a goal is scored"*
   - Diff-gated low-overhead vision loop updates a permanent counter widget on screen.
3. **Skydive-Style Centered & Permanent Labels**
   - New labels appear cleanly at the **center of your monitor** (never blocking the HUD or top bar).
   - Say *"Put labels in the bottom right"* or right-click any label → **Remember this position for future labels** to persist your layout.
   - Say *"Create a permanent label saying Chapter 4 notes"*, *"Create a counter for water glasses"*, or *"Start a 5 minute timer"*. Close anytime with **`×`**.
4. **Live Voice Call with Start-to-End Working Memory**
   - Start a Live Call, navigate across multi-step web pages or desktop dialogs, and interrupt naturally with barge-in.
   - Nothing remembers what opened when clicking what (both AI clicks and **your own clicks**), every visited URL, and every discovered button — so saying *"go back to Settings"* or *"click Export CSV"* jumps straight there instead of searching again!
5. **Fast Desktop Computer Use**
   - Combines Windows **UI Automation (UIA)**, direct **Chrome DevTools Protocol (CDP)**, **OCR fallback**, and **Set-of-Mark vision** with zero-LLM instant commands (<20 ms) and double-tap `Esc` hardware interrupt.

---

## Why Nothing?

| Feature | Description |
| --- | --- |
| **Direct ChatGPT Subscription** | Built-in OAuth 2.0 PKCE (`S256`) login to your own ChatGPT account — pick any available model & thinking level, encrypted via Windows DPAPI, auto-refreshed, plus optional `~/.codex/auth.json` import. |
| **100% Local AI (`llama.cpp`)** | Run offline GGUF text & vision models via Vulkan GPU or CPU with dynamic hardware detection (`SystemHardwareInfo`) — works on laptops, desktops, and CPU-only PCs alike. |
| **Multi-Provider Chat** | OpenAI API, Anthropic Claude, Google Gemini, OpenRouter, Groq, DeepSeek, Mistral AI, xAI Grok, Ollama, LM Studio, or any OpenAI-compatible endpoint. |
| **Computer Use Automation** | Multi-tier grounding (UIA + CDP + OCR + Set-of-Mark), `SafetyGuard` approvals, scoped permissions, undo stack, action replay, and reusable routines with `{{variables}}`. |
| **Skydive Overlays & Permanent Widgets** | Centered default labels, remembered anchor positions, pinned notes, single counters, dual-player scoreboards, live timers, clocks, and checklists with crisp `×` close controls. |
| **Real-Time Camera & Screen Games** | Low-latency RPS vs. AI, 2-player refereeing, and diff-gated camera/screen counting in RAM. |
| **Live Voice & Episodic Memory** | Parakeet TDT / Whisper STT, neural TTS, natural barge-in, fan-hum filtering, and RAM-only UI Navigation Graph. |
| **Image Generation & Office Tools** | Optional local `stable-diffusion.cpp` Vulkan engine (with LoRA styles), OpenXML/PdfPig document tooling, Markdown/code-highlighted chat. |
| **Local API & MCP Server** | Optional loopback-only OpenAI-compatible REST API and MCP endpoint (`http://127.0.0.1:17870`) with bearer token auth. |

---

## Quick Start

### Option A — Download Ready-to-Run Release (Recommended)

Grab the latest Windows x64 build from **[GitHub Releases](https://github.com/Navdeesh-Official/Nothing/releases/latest)**:

| Package | What's inside | Best for |
| --- | --- | --- |
| **`Nothing-v2.0.2-win-x64.zip`** | Self-contained desktop app + native `Nothing.exe` launcher + `llama.cpp` (Vulkan GPU & CPU) + VC++ runtime + licenses + `Models/models.example.json` | Cloud ChatGPT **and** offline local GGUF models |
| **`Nothing-v2.0.2-win-x64-slim.zip`** | Self-contained desktop app + native `Nothing.exe` launcher + licenses + `Models/models.example.json` | Cloud ChatGPT or remote API users (smallest download) |
| **`SHA256SUMS.txt`** | SHA-256 checksums for both archives | Verifying download integrity |

Extract anywhere on Windows 10/11 (x64) and run **`Nothing.exe`**. No model weights or personal data are bundled — connect your ChatGPT subscription immediately, or drop your preferred `.gguf` files into `Models/` and rename `Models/models.example.json` to `Models/models.json`.

### Option B — Build & Run from Source (.NET 10)

```powershell
git clone https://github.com/Navdeesh-Official/Nothing.git
cd Nothing

# Run the regression suite
dotnet run --project tests/Nothing.ComputerUse.Tests/Nothing.ComputerUse.Tests.csproj -c Release

# Include live WPF and local Edge fixtures on an unlocked Windows desktop
dotnet run --project tests/Nothing.ComputerUse.Tests -c Release -- --desktop --browser --scorecard scorecard.md

# Publish self-contained Windows x64 desktop build
dotnet publish src/Nothing/Nothing.csproj -c Release -r win-x64 --self-contained true -o out/win-x64 -p:DebugType=None -p:DebugSymbols=false
```

In Computer Use settings, enable **Guide only** for highlighted steps that you carry out yourself. During an autonomous task, use Pause or double-tap Esc to interrupt input. Resume asks the agent to inspect the current screen and replan. Stop discards the pending resume request.

New profiles start with Full Access off. High-impact actions such as sending a message or deleting a file require individual confirmation. Windows must accept display affinity for external capture exclusion. See the [benchmark results and hardware guidance](docs/ARCHITECTURE.md#computer-use-execution) and [privacy notes](docs/PRIVACY_AND_SAFETY.md).

### Option C — Full Desktop Install (with Engines & Start Menu Shortcut)

Requires **Windows 10/11 (x64 or ARM64)**, **Python 3.11+**, and **Visual Studio C++ Build Tools + Windows SDK**:

```powershell
python tools/package.py install
```

This fetches SHA-verified `llama.cpp` (Vulkan + CPU), VC++ runtime DLLs, optional `stable-diffusion.cpp`, compiles the native Win32 launcher (`Nothing.exe`), and installs **Nothing** to `%LOCALAPPDATA%\Programs\Nothing`.

### Connect an AI Backend

1. **Direct ChatGPT Subscription (Recommended for Cloud):**
   Open **Settings → Computer Use → General → Cloud · ChatGPT → Connect ChatGPT**, sign in in your browser, choose any model, and set your thinking level.
2. **Local On-Device Models:**
   Place `.gguf` models inside `Models/`, configure `Models/models.json` (see [docs/CUSTOMIZATION.md](docs/CUSTOMIZATION.md)), click **Reload models**, and select **Local · On-device**.
3. **API Keys / Ollama / LM Studio:**
   Open **Settings → AI Models & Providers** to add OpenAI, Claude, Gemini, OpenRouter, Ollama, LM Studio, or any custom endpoint.

---

## Customization

Every user can tailor Nothing to their own machine and workflow — see the full **[Customization Guide](docs/CUSTOMIZATION.md)**:

- **Hardware-adaptive sizing:** `SystemHardwareInfo` detects live GPU VRAM, RAM, and CPU threads at runtime.
- **Label positions:** Pick any of 9 default anchors in Settings, by voice, or by right-clicking any label on screen.
- **Voice & STT:** Switch between Parakeet TDT 0.6B (English), Whisper `small.en`, multilingual Whisper `small`, or `tiny`; pin any microphone; pick your Live Call voice; toggle Silent Label Mode.
- **Cursor & Safety:** Tune cursor speed (`Instant` → `Deliberate`), toggle **Ask before closing windows unexpectedly**, **Hide capsule from screenshots/screen shares**, and manage **Max turns**.
- **Routines & MCP:** Save reusable workflows with `{{variables}}` and voice aliases, and connect external MCP servers in `Data\mcp-clients.json`.

---

## Default Keyboard Shortcuts

| Shortcut | Action |
| --- | --- |
| `Ctrl+Space` | Show / hide compact overlay |
| `Ctrl+I` | Switch between compact overlay and full chat |
| `Ctrl+Shift+S` | Capture desktop screenshot and attach |
| `Ctrl+D` | Toggle Computer Use HUD / voice |
| `Ctrl+0` – `Ctrl+9` | Switch local model slot |
| `Ctrl+N` | New chat |
| `Ctrl+Shift+Delete` | Delete active chat |
| `Ctrl+.` | Stop current reply |
| `Ctrl+Q` | Quit Nothing |
| `Esc` | Dismiss / cancel (double-tap `Esc` interrupts Computer Use) |

All global shortcuts can be customized in **Settings → Keyboard shortcuts**.

---

## Architecture Snapshot

```mermaid
flowchart LR
    U["WPF Desktop UI & Skydive Overlays"] --> C["ComputerUseController"]
    C --> A["Agent + SmartHarness"]
    C --> R["Realtime Games & Watch"]
    C --> V["Live Voice + RAM UI Graph"]
    A --> G["UIA · CDP · OCR · Set-of-Mark"]
    A --> E["InferenceEngine"]
    U --> E
    E --> O["ChatGPT OAuth PKCE"]
    E --> P["OpenAI · Claude · Gemini · Ollama"]
    E --> L["Local llama.cpp (Vulkan / CPU)"]
```

See **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** for the full subsystem breakdown and design invariants.

---

## Documentation

- **[Architecture Overview](docs/ARCHITECTURE.md)** — Subsystem map, Mermaid diagram, and design invariants
- **[Customization Guide](docs/CUSTOMIZATION.md)** — Models, label anchors, voices, hotkeys, routines, MCP, and `models.json`
- **[Direct ChatGPT Subscription](docs/CHATGPT_SUBSCRIPTION.md)** — OAuth 2.0 PKCE setup, model/thinking picker, Codex CLI import
- **[Live Call & Working Memory](docs/LIVE_CALL_AND_MEMORY.md)** — Consistent call memory, UI Navigation Graph, and RAM-only privacy
- **[Real-Time Camera Games](docs/REALTIME_GAMES.md)** — Rock-Paper-Scissors vs. AI, 2-player referee, and camera/screen watch counters
- **[Privacy & Safety](docs/PRIVACY_AND_SAFETY.md)** — DPAPI encryption, `SafetyGuard`, RAM-only perception, loopback API
- **[Building from Source](docs/BUILDING.md)** — Prerequisites, build commands, and repo structure

---

## Privacy & Security

- **API keys & OAuth tokens** are encrypted locally with Windows DPAPI (`CurrentUser`) in `Data\`.
- **Screenshots, webcam frames, and microphone audio** stay strictly in RAM during live tasks and games.
- **No telemetry, no analytics, no third-party auth relays.**
- See **[SECURITY.md](SECURITY.md)** to report vulnerabilities privately.

---

## FAQ

<details>
<summary><strong>Does Nothing work without a dedicated GPU?</strong></summary>
Yes. Connect your ChatGPT subscription (or any cloud API) for fast cloud execution with minimal local load, or run compact local GGUF models on CPU — Nothing detects your RAM and CPU threads automatically.
</details>

<details>
<summary><strong>Do I need an OpenAI API key to use Cloud mode?</strong></summary>
No. Cloud mode connects directly to your existing ChatGPT subscription via standard OAuth 2.0 PKCE (and also supports optional API keys under AI Models & Providers).
</details>

<details>
<summary><strong>Are webcam images or Live Call recordings saved to disk?</strong></summary>
No. Both live screen frames, webcam game frames, and Live Call audio buffers stay strictly in RAM and are discarded immediately.
</details>

<details>
<summary><strong>How do I play Rock-Paper-Scissors if another app is using my webcam?</strong></summary>
Just leave the Windows Camera app (or OBS / Photo Booth / Camo) open — Nothing automatically reads frames from that window to avoid webcam locks!
</details>

---

## Contributing & License

Contributions are welcome! Read **[CONTRIBUTING.md](CONTRIBUTING.md)** for setup, coding guidelines, and the PR checklist.

Released under the **[MIT License](LICENSE)**. Third-party component licenses live in `assets/licenses/`.
