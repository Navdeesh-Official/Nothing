# Architecture Overview

**Nothing** is a native Windows 10/11 desktop AI application built on **.NET 10 WPF** (`net10.0-windows10.0.19041.0`) with an embedded **local inference engine (`llama.cpp`)**, **direct ChatGPT subscription OAuth 2.0 PKCE**, **multi-provider REST/SSE adapters**, **Computer Use automation**, **Live Voice with episodic working memory**, **real-time camera/screen games**, **local Stable Diffusion image generation**, and a **loopback OpenAI-compatible API & MCP server**.

```mermaid
flowchart TD
    UI["WPF Desktop UI (Chat, Compact Overlay, Settings Hub)"]
    HUD["Computer Use HUD & Skydive Orb"]
    LBL["Floating Label & Permanent Widget Pool"]
    CTRL["ComputerUseController"]
    AGENT["ComputerUseAgent + MicroPlanExecutor + SmartHarness"]
    MEM["LiveCallWorkingMemory (RAM-only UI Graph)"]
    APP_MEM["AppMemoryStore (Persistent Facts & Prefs)"]
    RT["RealtimeSessionController (RPS + Camera/Screen Watch)"]
    VOICE["LiveCallEngine (Parakeet / Whisper + Neural TTS)"]
    GROUND["Grounding: UIA + CDP + OCR + Set-of-Mark"]
    ENGINE["InferenceEngine"]
    CHATGPT["ChatGPT Subscription (OAuth PKCE / Responses SSE)"]
    API["OpenAI / Anthropic / Gemini / Ollama / LM Studio"]
    LOCAL["Local llama-server (Vulkan GPU / CPU)"]
    SAFE["SafetyGuard + ActionUndoStack"]
    SERV["Local API & MCP Server (127.0.0.1:17870)"]

    UI --> ENGINE
    HUD --> CTRL
    CTRL --> AGENT
    CTRL --> RT
    CTRL --> VOICE
    CTRL --> LBL
    CTRL --> MEM
    AGENT --> GROUND
    AGENT --> SAFE
    AGENT --> MEM
    AGENT --> APP_MEM
    AGENT --> ENGINE
    RT --> LBL
    RT --> GROUND
    VOICE --> MEM
    ENGINE --> CHATGPT
    ENGINE --> API
    ENGINE --> LOCAL
    SERV --> ENGINE
```

## Key Subsystems

| Subsystem | Location | Responsibility |
| --- | --- | --- |
| **Desktop Shell & Chat** | `src/Nothing/Views/`, `src/Nothing/Data/` | Full chat with Markdown/syntax highlighting, compact always-on-top overlay, screenshot capture, DPAPI-safe storage (`ChatStore`, `AppMemoryStore`). |
| **Inference & Auth** | `src/Nothing/Local/` | `InferenceEngine`, `ChatGptSubscriptionAuth` (OAuth 2.0 PKCE), `RemoteProviderClient` (ChatGPT Responses SSE, OpenAI, Anthropic, Gemini), `SystemHardwareInfo` (dynamic RAM/CPU/VRAM detection), `ModelCatalog`, `LocalServer` (OpenAI API + MCP). |
| **Computer Use Agent** | `src/Nothing/Laptop/ComputerUse/Agent/` | `ComputerUseAgent`, `MicroPlanExecutor`, `SmartHarness` (ref auto-repair, URL aliases, math, vision gating), `InstantCommandEngine` (direct commands), `LoopRecovery`, `WalkthroughController`, `SkillCompiler`. |
| **Grounding & Execution** | `src/Nothing/Laptop/ComputerUse/Grounding/`, `Execution/` | Windows UI Automation (`UiaGroundingEngine`), Chrome DevTools Protocol (`CdpBridge`), OCR fallback (`OcrFallback`), `ScreenCaptureEngine` (WDA_EXCLUDEFROMCAPTURE + Set-of-Mark), `ActionActuator`, `InputInterruptHooks`, `SafetyGuard`, `ActionUndoStack`. |
| **Skydive Overlays** | `src/Nothing/Laptop/ComputerUse/UI/` | `ComputerUseHud` (capsule + idle/active orb), `LabelLayoutEngine` (centered default + remembered anchors + HUD collision avoidance), `LabelOverlayManager`, `FloatingLabelWindow` (pinned notes, scoreboards, timers, clocks, checklists). |
| **Real-Time Games & Watch** | `src/Nothing/Laptop/ComputerUse/Realtime/` | `RealtimeGameSystem` (`RpsEngine`, `PersistentWebcamWorker`, `RealtimeSessionController`) for live Rock-Paper-Scissors vs. AI, 2-player refereeing, and diff-gated camera/screen counting. |
| **Live Voice & Memory** | `src/Nothing/Laptop/ComputerUse/Voice/` | `LiveCallEngine` (VAD, barge-in, streaming neural TTS, Parakeet/Whisper STT), `LiveCallWorkingMemory` (RAM-only call transcript, Before→Action→After transitions, UI Navigation Graph). |
| **Local Server & MCP** | `src/Nothing/Local/LocalServer.cs`, `src/Nothing/Laptop/LocalImageAccess.cs`, `ComputerUseMcpServer` | Loopback `127.0.0.1:17870`: OpenAI-compatible `/v1`, Image MCP (`/mcp`), and opt-in Computer Use MCP (`/mcp/computer-use`) with human-only `Allow Once` gating. |
| **Screen-Context STT & Chess Vision** | `Voice/ScreenVocabularyCorrector.cs`, `Grounding/ChessBoardVision.cs`, `Grounding/ChessEngine.cs` | Phonetic alignment from non-sensitive active-window text across Parakeet/Whisper/Windows Speech, plus deterministic zero-VLM pixel-polarity chess tracking. |
| **Diagnostics & Resilience** | `Diagnostics/`, `Local/InferenceEngine.Structured.cs` | `Nothing.exe --doctor` health checks, redacted `Data\logs\cu-errors.log`, surrogate/role sanitization, and automatic recovery from context overflows / Vulkan HTTP 500s. |
| **Image Generation & Office** | `src/Nothing/Laptop/` | Local `stable-diffusion.cpp` Vulkan engine (`DiffusionEngine`, `DiffusionLibrary`), OpenXML/PdfPig document tooling, system tray (`LaptopTray`). |
| **Native Launcher** | `src/Launcher/` | Lightweight Win32 launcher (`Nothing.exe`) that selects the native `x64` or `arm64` build. |

## Core Design Invariants

- **Hardware-agnostic:** Automatic local model selection uses runtime RAM/CPU/VRAM probing (`SystemHardwareInfo` + `llama-server --list-devices`). No fixed GPU or CPU assumptions.
- **Static compact system prompt:** `ComputerUseSchema.ActSystemPrompt` remains `< 3,600` characters and strictly static for high KV-cache hit rates.
- **Session isolation:** `LiveCallWorkingMemory` lives strictly in RAM for the active call/session and is wiped on call end. Persistent facts and app preferences are explicitly managed in `AppMemoryStore`.
- **Single-app unified architecture:** Every build includes the complete Windows desktop feature set.

## Computer Use execution

1. `ComputerUseController` routes typed and spoken requests. Guide only sends instructions to the walkthrough and highlight renderer. Autonomous requests can use deterministic commands or enter the planning loop.
2. `UiaGroundingEngine` implements `IPerceptionProvider` on a dedicated MTA. The agent enriches the foreground snapshot with CDP for a uniquely matched browser page. Sparse maps can trigger OCR. Native OS tools handle direct file and window operations. Visual grounding uses a cropped frame when semantic targets are insufficient.
3. `TieredPlanner` requests structured actions from `IInferenceBackend`. The local backend keeps the static prefix stable, requests prompt caching and retries once after a process failure. A batch can expand a form into up to five field edits.
4. `MicroPlanExecutor` implements `IActionExecutor`. It evaluates each step through `ISafetyPolicy`, requests approval where required and rechecks the target. UIA value readback and subsequent observations inform recovery. Pending voice input interrupts the batch so the next plan sees a refreshed desktop.
5. `IOverlayRenderer` draws guidance. The HUD shows tier and latency when available. Physical takeover or double Esc cancels guarded input and releases modifiers. Resume starts a fresh plan with the goal and recent observations. Verify any uncertain side effect before retrying.
6. `RoutineStore` implements `IWorkflowMemory`. It checks replay eligibility before saving steps and resolves targets against updated snapshots during playback.

### Hardware tuning

For limited GPU memory, start with a small quantized local model and a short context. Use CPU-only mode if GPU allocation fails. With more headroom, enable GPU offload and compare warm runs with the same model, prompt and context. Measure first-token latency, cached prompt tokens and peak process and GPU memory separately from fixture timings.

### Regression measurements

Run the README command with both fixture flags on an interactive Windows desktop with Edge installed. Edge uses a temporary profile and a local page. The scorecard times whole checks, including any setup inside them. Setup registrations count toward totals.

| Windows Server 2022, Release | Passed | Failed |
|---|---:|---:|
| Baseline after restoring missing data contracts from v2.0.2 | 86 | 1 |
| Original registrations after changes | 86 | 1 |
| Additional regressions and setup | 10 | 0 |
| Live WPF | 16 | 0 |
| Live Edge | 11 | 0 |

Both historical runs failed the overlay exclusion check with Win32 error 8. The layered-window fix passed all 124 registrations on Server 2022, including native affinity readback after toggling HUD protection. Windows 11 mixed-DPI targeting, live Explorer and Settings tasks, cross-tab research, voice interruption and model-driven task success require separate runs on representative hardware.
