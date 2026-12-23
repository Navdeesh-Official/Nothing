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
| **Computer Use Agent** | `src/Nothing/Laptop/ComputerUse/Agent/` | `ComputerUseAgent`, `MicroPlanExecutor`, `SmartHarness` (ref auto-repair, URL aliases, math, vision gating), `InstantCommandEngine` (zero-LLM <20 ms commands), `LoopRecovery`, `WalkthroughController`, `SkillCompiler`. |
| **Grounding & Execution** | `src/Nothing/Laptop/ComputerUse/Grounding/`, `Execution/` | Windows UI Automation (`UiaGroundingEngine`), Chrome DevTools Protocol (`CdpBridge`), OCR fallback (`OcrFallback`), `ScreenCaptureEngine` (WDA_EXCLUDEFROMCAPTURE + Set-of-Mark), `ActionActuator`, `InputInterruptHooks`, `SafetyGuard`, `ActionUndoStack`. |
| **Skydive Overlays** | `src/Nothing/Laptop/ComputerUse/UI/` | `ComputerUseHud` (capsule + idle/active orb), `LabelLayoutEngine` (centered default + remembered anchors + HUD collision avoidance), `LabelOverlayManager`, `FloatingLabelWindow` (pinned notes, scoreboards, timers, clocks, checklists). |
| **Real-Time Games & Watch** | `src/Nothing/Laptop/ComputerUse/Realtime/` | `RealtimeGameSystem` (`RpsEngine`, `PersistentWebcamWorker`, `RealtimeSessionController`) for live Rock-Paper-Scissors vs. AI, 2-player refereeing, and diff-gated camera/screen counting. |
| **Live Voice & Memory** | `src/Nothing/Laptop/ComputerUse/Voice/` | `LiveCallEngine` (VAD, barge-in, streaming neural TTS, Parakeet/Whisper STT), `LiveCallWorkingMemory` (RAM-only call transcript, Before→Action→After transitions, UI Navigation Graph). |
| **Image Generation & Office** | `src/Nothing/Laptop/` | Local `stable-diffusion.cpp` Vulkan engine (`DiffusionEngine`, `DiffusionLibrary`), OpenXML/PdfPig document tooling, system tray (`LaptopTray`). |
| **Native Launcher** | `src/Launcher/` | Lightweight Win32 launcher (`Nothing.exe`) that selects the native `x64` or `arm64` build. |

## Core Design Invariants

- **Hardware-agnostic:** Automatic local model selection uses runtime RAM/CPU/VRAM probing (`SystemHardwareInfo` + `llama-server --list-devices`). No fixed GPU or CPU assumptions.
- **Static compact system prompt:** `ComputerUseSchema.ActSystemPrompt` remains `< 3,600` characters and strictly static for high KV-cache hit rates.
- **Session isolation:** `LiveCallWorkingMemory` lives strictly in RAM for the active call/session and is wiped on call end. Persistent facts and app preferences are explicitly managed in `AppMemoryStore`.
- **Single-app unified architecture:** Every build includes the complete Windows desktop feature set.
