# Contributing to Nothing

Thank you for helping make **Nothing** faster, smarter, and better for everyone on Windows!

## Development setup

- **OS:** Windows 10/11 (64-bit)
- **SDK:** .NET 10 SDK (`net10.0-windows10.0.19041.0`)
- **Optional (for native launcher & runtime fetch):** Python 3.11+, Visual Studio C++ Build Tools + Windows 10/11 SDK
- **Optional (for live webcam games):** Python with `opencv-python` and `numpy`

Run the regression suite before opening a PR:

```powershell
dotnet run --project tests/Nothing.ComputerUse.Tests/Nothing.ComputerUse.Tests.csproj -c Release
```

For changes to desktop input, grounding or overlays, run the [desktop benchmarks](docs/BUILDING.md#desktop-benchmarks) and report any environment-specific failures.

## Coding guidelines

1. **Community-first hardware assumptions:** Never hardcode GPU names, VRAM sizes, CPU models, or personal file paths. Use `SystemHardwareInfo.Detect()` and live `llama-server --list-devices` probing instead.
2. **Privacy by default:** Keep screen frames, webcam frames, and microphone audio strictly in RAM unless the user explicitly saves a file or screenshot. Encrypt all API keys and OAuth tokens with Windows DPAPI (`ProviderSecrets.Protect`).
3. **Keep `ComputerUseSchema.ActSystemPrompt` static and compact (< 3,600 chars):** Avoid injecting timestamps, window titles, or user-specific state into the static system prompt.
4. **No stale disk leakage into Live Call working memory:** `LiveCallWorkingMemory` is strictly RAM-only and session-scoped; `AppMemoryStore` holds deliberate persistent user preferences and facts.
5. **Respect Windows accessibility & UX:** Test any WPF overlay or dialog change for contrast, keyboard Escape dismissal, and Per-Monitor V2 DPI scaling.
6. **Add a regression test** in `tests/Nothing.ComputerUse.Tests/Program.cs` for every behavior change or bug fix.

## Pull request checklist

- [ ] `dotnet run --project tests/Nothing.ComputerUse.Tests/Nothing.ComputerUse.Tests.csproj -c Release` passes with 0 failures and 0 warnings
- [ ] No secrets, tokens, runtime data, model weights or personal absolute paths in git diff
- [ ] Documentation updated if user-facing settings, commands, or shortcuts changed
- [ ] Screenshots attached for UI or overlay changes
