name: Bug report
description: Report a crash, wrong behavior, or UI glitch in Nothing
labels: ["bug"]
body:
  - type: textarea
    id: what-happened
    attributes:
      label: What happened?
      description: Clear description of the bug and what you expected instead.
    validations:
      required: true
  - type: textarea
    id: steps
    attributes:
      label: Steps to reproduce
      placeholder: |
        1. Open Nothing HUD (Ctrl+D / Alt+Space)
        2. Run ...
        3. Observe ...
    validations:
      required: true
  - type: dropdown
    id: mode
    attributes:
      label: AI mode
      options:
        - Cloud (ChatGPT subscription)
        - Local (On-device llama.cpp)
        - Custom API provider (OpenAI / Anthropic / Gemini / Ollama / LM Studio)
    validations:
      required: true
  - type: input
    id: specs
    attributes:
      label: Windows version & hardware
      placeholder: "Windows 11 24H2, 16 GB RAM, RTX 4060 / Intel Iris / CPU-only"
  - type: textarea
    id: logs
    attributes:
      label: Relevant log or screenshot (redact any keys/personal data)
      render: text
