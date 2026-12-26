# Building & Running from Source

## Prerequisites

- **OS:** 64-bit Windows 10 (build 19041+) or Windows 11
- **.NET SDK:** .NET 10 SDK (`10.0.x`)
- **Optional (for full install script with native launcher + engines):**
  - Python 3.11+
  - Visual Studio 2022+ C++ Build Tools + Windows 10/11 SDK
  - `curl.exe` (included in Windows 10/11)
- **Optional (for offline webcam hand-shape fallback in RPS):**
  - Python `opencv-python` and `numpy` (`pip install opencv-python numpy`)

## Portable Windows x64 releases

With the full build prerequisites installed, run `python tools/release.py v2.6.0` from the repository root. The tag must match the project version (`<Version>` in `src/Nothing/Nothing.csproj`). The script stages a clean app, writes slim and full ZIPs into `dist/v2.3.0`, verifies archive integrity and generates `SHA256SUMS.txt`. Both packages omit user data and model weights.

## Health Diagnostics (`--doctor`)

Run `.\Nothing.exe --doctor` on any installed build (or click **Run Health Check** under **Settings → Computer Use → Advanced**) to inspect OS/DPI, DXGI/BitBlt warm and cold latency, sensitive-window blackout, UIA3, Chrome/Edge CDP, OCR packs, microphone/STT, TTS voices, `llama-server`/Vulkan, ChatGPT OAuth presence, and loopback port `17870`.

## Quick Build & Run Tests

```powershell
git clone https://github.com/Navdeesh-Official/Nothing.git
cd Nothing

# Run the core regression harness
dotnet run --project tests/Nothing.ComputerUse.Tests/Nothing.ComputerUse.Tests.csproj -c Release

# Publish self-contained Windows x64 desktop build
dotnet publish src/Nothing/Nothing.csproj -c Release -r win-x64 --self-contained true -o out/win-x64 -p:DebugType=None -p:DebugSymbols=false
```

*(For Windows ARM64, replace `-r win-x64` with `-r win-arm64`.)*

## Desktop benchmarks

Use an unlocked Windows desktop with Microsoft Edge installed. Quit Nothing from the notification area before rebuilding so the executable can be replaced.

```powershell
dotnet run --project tests/Nothing.ComputerUse.Tests -c Release -- --desktop --browser --scorecard scorecard.md
```

Use `--desktop` for the WPF fixture or `--browser` for a temporary Edge profile and local test page. The scorecard records elapsed time and pass or fail for each check. See [regression measurements](ARCHITECTURE.md#regression-measurements) for the Windows baseline and capture checks.

Add `--ocr` on an English Windows desktop with the OCR language pack installed to check changing labels, stable references and privacy transitions with a single live OCR engine.

Use `--uia-endurance` to run the WPF fixture with 30 warmups and 500 changing editor values. The harness verifies every value and reference, prints end-to-end snapshot p50 and p95, and samples process handles, GDI objects, working set and private memory.

## Full Desktop Installer Script (with Engines & Launcher)

To download pinned `llama.cpp`, VC++ runtime DLLs, `stable-diffusion.cpp` (for local image generation), compile the native Win32 launcher (`src/Launcher`), and install **Nothing** into `%LOCALAPPDATA%\Programs\Nothing` with a Start Menu shortcut:

```powershell
python tools/package.py install
```

### Adding Local GGUF Models

The easiest way is **Settings → Model library** in the app. Nothing does not commit model weights to Git. To add files by hand, place your preferred `.gguf` models (and `mmproj` projectors for vision models) inside `Models/` and register them in `Models/models.json`. See [CUSTOMIZATION.md](CUSTOMIZATION.md#6-local-gguf-models-modelsmodelsjson).

Or skip local models entirely and connect your **ChatGPT subscription** (or any API key / Ollama / LM Studio instance) straight from Settings!

## Project Structure

```text
Nothing/
├── src/
│   ├── Launcher/                # Lightweight native Win32 launcher (Nothing.exe)
│   └── Nothing/                 # Full .NET 10 WPF desktop application
│       ├── Data/                # ChatStore, AppMemoryStore, persistence
│       ├── Local/               # InferenceEngine, ChatGptSubscriptionAuth, RemoteProviderClient, SystemHardwareInfo, LocalServer
│       ├── Platform/            # Global hotkeys, desktop capture, shortcuts
│       ├── Views/               # MainWindow, Overlay, Composer, Settings Hub, Provider & Memory windows
│       └── Laptop/              # Computer Use (Agent, Grounding, Execution, Voice, Realtime, UI), Diffusion, Office, Tray
├── tests/
│   └── Nothing.ComputerUse.Tests/
├── tools/
│   ├── package.py               # Fetches pinned engines & installs full desktop app
│   └── register-laptop.ps1      # Creates Start Menu shortcut
├── assets/
│   ├── downloads.json           # Pinned SHA-verified runtime URLs
│   └── licenses/                # Third-party license notices
├── docs/                        # Guides & real screenshots (docs/assets/)
└── .github/                     # Issue templates & PR template
```

## Automated GitHub Actions CI & Pages

This repository ships two GitHub Actions workflows:

- `.github/workflows/build-and-test.yml` — Restores, runs `Nothing.ComputerUse.Tests`, and publishes the Windows x64 desktop build on pushes and PRs to `main`.
- `.github/workflows/pages.yml` — Deploys the interactive product website (`site/`) to GitHub Pages.
