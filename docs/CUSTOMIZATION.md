# Customization Guide

Nothing is built to adapt to **your** Windows PC, your preferred models, and your desktop workflow — no hardcoded hardware assumptions.

## 1. AI Engine (Cloud or Local)

Open **Settings → Computer Use → General → AI engine**:

- **Cloud · ChatGPT:** Connect directly with your own ChatGPT subscription (OAuth 2.0 PKCE). Pick **any model** available to your account (or type a custom slug) and set its **Default thinking** level (`Off`, `Low`, `Medium`, `High`, `XHigh`). See [CHATGPT_SUBSCRIPTION.md](CHATGPT_SUBSCRIPTION.md).
- **Local · On-device (`Smart` / `Fast` profiles):** Runs 100% offline via `llama-server.exe`. Nothing inspects your PC's live GPU VRAM (Vulkan), total/available RAM, and CPU threads via `SystemHardwareInfo`.
  - **Smart:** Highest accuracy with built-in vision (`Qwen3.5-4B`, automatically layer-splitting across dedicated + integrated GPUs when VRAM is tight).
  - **Fast:** Prioritizes speed (`Qwen3.8-4B-Distill` + optional `Vocaela-500M` visual sidecar, falling back to `MiniCPM5-2B` / `Qwen3.8-2B`).
  - Computer Use–only grounding models (`Vocaela-500M`, `Mage-VL-Cowork`) are hidden from Chat pickers and hotkeys.
  - Force CPU inference anytime via **Settings → Quick preferences → Use CPU only for local models**.

### Custom Cloud & Local API Providers

Open **Settings → AI Models & Providers** to add any number of extra providers for Chat:
- OpenAI API
- Anthropic Claude
- Google Gemini
- OpenRouter
- Groq
- DeepSeek
- Mistral AI
- xAI Grok
- Ollama (`http://localhost:11434/v1/chat/completions`)
- LM Studio (`http://localhost:1234/v1/chat/completions`)
- Any custom OpenAI-compatible endpoint

API keys are encrypted locally using **Windows DPAPI** (`CurrentUser`). Loopback endpoints (`localhost` / `127.0.0.1`) do not require an API key.

## 2. Floating Labels & Permanent Widgets

By default, new on-screen labels appear cleanly at the **center** of your monitor working area (never covering the HUD or top bar).

- **Change in Settings:** **Settings → Computer Use → General → Default label position** (`Center`, `Top left`, `Top center`, `Top right`, `Left side`, `Right side`, `Bottom left`, `Bottom center`, `Bottom right`).
- **Change by voice or text:**
  - *"Put labels in the bottom right"* / *"Always show labels on the left side"*
  - *"Reset label position"* (returns default to Center)
- **Change with right-click:** Right-click any floating label on screen and choose **Remember this position for future labels** or **Reset default position to center**.
- **Permanent widgets:**
  - *"Create a permanent label saying Focus on Chapter 4"*
  - *"Create a counter for water glasses"*
  - *"Create a scoreboard for Alex and Sam"*
  - *"Start a 5 minute timer"*
  - Close any permanent label with its dedicated **×** button, right-click → **Remove**, or **Clear labels & screen marks** in the HUD menu.

## 3. Speed, Voice & Microphone

Under **Settings → Computer Use → General → Speed & voice**:
- **Cursor speed:** `Fastest (~250/min)`, `Balanced (recommended)`, `Smooth`, or `Deliberate (audit)`
- **Speech language (STT):**
  - `Automatic (Recommended)` (default) uses the English speech model included with Nothing, or Parakeet if you installed it yourself.
  - Any other speech model you download in **Settings → Model library → Speech**.
- **Live Call voice:** Pick from neural voices in the dropdown.
- **Microphone:** Pick `System default microphone` or pin a specific USB/headset mic.
- **Show live text while speaking** & **Allow interrupting while Nothing is speaking (barge-in)**.

## 4. Safety & Behavior

Open **Settings → Computer Use** and select **Guide only** to follow a walkthrough without automated input. Save the setting, open the HUD and ask for guidance. If the HUD asks you to load a model, first [configure a backend](#1-ai-engine-cloud-or-local).

During an autonomous run, select **Pause** or double-tap Esc to interrupt. Check what happened on screen before selecting **Resume**. The agent replans from the current desktop. Select **Stop** to discard the pending request.

- **Ask before closing windows unexpectedly** controls confirmation for window closes. Flagged payments, deletions and shell commands still require approval.
- **Hands-free voice:** Keep listening after each turn.
- **Speak replies aloud:** Toggle spoken responses vs. silent Skydive-style on-screen labels only.
- **Hide capsule from screenshots and screen shares:** Requests Windows capture exclusion. Check the [screen-share limitations](PRIVACY_AND_SAFETY.md#data-handling) for your setup.

## 5. Keyboard Shortcuts

Open **Settings → Keyboard shortcuts** to customize global bindings:

| Default Shortcut | Action |
| --- | --- |
| `Ctrl+Space` | Show / hide compact overlay |
| `Ctrl+I` | Switch between compact overlay and full chat |
| `Ctrl+Shift+S` | Capture desktop screenshot and attach |
| `Alt+Space` | Show or hide the Computer Use HUD |
| `Ctrl+Alt+V` | Start or end Live Call |
| `Ctrl+D` | Voice input inside the Computer Use HUD |
| `Ctrl+0` – `Ctrl+9` | Switch local model slots |
| `Ctrl+N` | New chat |
| `Ctrl+Shift+Delete` | Delete active chat |
| `Ctrl+.` | Stop current reply |
| `Ctrl+Q` | Quit Nothing |
| `Esc` | Hide the overlay / cancel (double-tap `Esc` interrupts active Computer Use) |

## 6. Local GGUF Models (`Models/models.json`)

The easiest way is **Settings → Model library**, which finds, downloads, switches and deletes models for you. To add your own files, edit `Models/models.json` (paths must stay inside `Models/`):

```json
{
  "default_slot": "0",
  "last_vision_slot": "0",
  "slots": {
    "0": {
      "name": "Example-Vision-4B-GGUF",
      "file": "Example-Vision-4B-Q4_K_M.gguf",
      "vision": true,
      "mmproj": "mmproj-Example-Vision-4B-Q8_0.gguf",
      "enabled": true,
      "quantization": "Q4_K_M",
      "context": 8192,
      "max_context": 32768
    }
  }
}
```

Click **Settings → Reload models** to pick up changes without restarting.

## 7. Routines, Instructions & MCP Servers

- **Routines (`Settings → Computer Use → Routines`):** Save multi-step workflows with voice aliases and `{{variable}}` placeholders.
  Say the exact name or alias, optionally preceded by “run”, “start”, “execute” or “play”. If several routines match, choose a unique alias.
- **Extra instructions (`Advanced`):** Append personal guidelines to Computer Use tasks.
- **Perception toggles (`Advanced`):** OCR fallback, direct Chromium CDP, isolated Chrome CDP launch, and RAM-only webcam vision.
- **External MCP servers (`Data\mcp-clients.json`):** Connect external tool servers straight from the `Advanced` tab.
