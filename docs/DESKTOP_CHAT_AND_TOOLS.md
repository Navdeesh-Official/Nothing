# Desktop Chat, Document Q&A, Agentic Tools & Image Generation

Nothing is a full Windows 10 and 11 desktop AI suite, not only a Computer Use agent. Press `Ctrl+I` from the compact overlay (`Ctrl+Space`) to open Full Chat.

## Full Desktop Chat

- **Streaming Markdown and code:** Headings, lists, tables, and syntax-highlighted code blocks (AvalonEdit) stream as the model responds.
- **Collapsible Thinking:** Toggle reasoning with the lightbulb beside the composer (`Off`, `Low`, `Medium`, `High`, or `XHigh` depending on the model). Thinking is saved in a collapsible section; copying the reply copies only the clean answer.
- **Model switching:** Switch across your local GGUF models (`Ctrl+0`–`Ctrl+9` for the first ten), Direct ChatGPT OAuth, OpenAI, Anthropic Claude, Google Gemini, OpenRouter, Groq, DeepSeek, Mistral AI, xAI Grok, Ollama, LM Studio, or any OpenAI-compatible URL.
- **Chat-only model filtering:** Computer Use grounding models (`Vocaela-500M` and `Mage-VL-Cowork`) are automatically hidden from Chat model pickers and hotkeys.
- **Multi-key failover:** Remote providers support DPAPI-encrypted extra API key pools with round-robin selection, HTTP `429` cooldown backoff, and optional fallback model failover.

## Interactive Reply Widgets

When **Interactive replies** is enabled (on by default), replies can include inline widgets inside the chat stream using the `nothing-ui` block:

- **Charts:** `bar`, `line`, `area`, `pie`, `donut`, `scatter`, and `progress` (selectable points with a data table view).
- **Structured views:** sortable `table`, `metrics`, `steps`, `timeline`, `checklist` (checked items persist with the chat), `tabs`, `accordion`, and `choices`.

Turn **Interactive replies** off anytime from the model menu to receive plain text replies only.

## Ask About Files (up to 250 pages / slides)

Attach one or more files from the composer paperclip button and ask follow-up questions across the same chat:

| File category | Formats | Limits |
| --- | --- | --- |
| PDF & Office | `PDF`, `DOCX`, `DOC`, `ODT`, `RTF`, `PPTX`, `PPT`, `PPSX`, `ODP` | 250 pages or slides · 100 MB |
| Plain text & data | `TXT`, `Markdown`, `CSV`, `TSV`, `LOG`, `JSON`, `XML` | 4 MB · 1,000,000 characters |
| Images | Screenshots (`Ctrl+Shift+S`), `PNG`, `JPEG`, etc. | Auto-switches to a vision model |

Nothing combines selectable text with rendered pages and slides (using LibreOffice when installed for Office layouts), so scans, charts, and diagrams are reviewed alongside text.

## Agentic Tools (`Ctrl+T`)

Toggle tools beside the composer; Nothing remembers each setting and chains enabled tools in a single reply:

- **Web search:** Uses public DuckDuckGo search or Bing Search RSS with no paid search key. Each query saves an expandable source card (provider, title, snippet, links) in chat history and copied replies.
- **PowerShell:** Proposes the exact command and working folder inside a confirmation dialog before running under your Windows account.
- **Create files:** Generates editable `.pptx` presentations, `.docx` documents, and standalone HTML pages inside **Nothing Workspace** (`Documents\Nothing Workspace`, override with `NOTHING_WORKSPACE`).

### Editable Word & PowerPoint Themes

- **8 built-in themes:** `Studio`, `Midnight`, `Botanical`, `Editorial`, `Ocean`, `Ember`, `Violet`, and `Monochrome`.
- **Editable Office primitives:** Covers, columns, cards, quotes, process diagrams, timelines, data views, galleries, tables, and flowcharts. Word supports report, brief, handout, landscape, and letter presets.
- **Embedded chart workbooks:** Bar, line, area, pie, donut, and scatter charts include real embedded data workbooks so you can edit values directly in PowerPoint or Word.

## Local Image Generation (`stable-diffusion.cpp`)

Turn on the image button beside the composer to generate images locally via Vulkan:

- **Presets:** **Fast** (`DreamShaper 8 LCM`, 512 × 512, 4 steps) and **Detail** (higher resolution and steps).
- **Controls:** Dimensions, batch size, steps, sampler, scheduler, CFG guidance, seed, negative prompt, PNG/JPEG output, denoising strength, CLIP skip, tiled decoding, and high-res second pass.
- **Checkpoints & LoRAs:** Load custom `.safetensors` or GGUF checkpoints and bundled/imported style LoRAs (`Cubism`, `Post-impressionism`, `Ukiyo-e`).
- **Editing modes:** **Image to image** (attach one source image) and **Inpaint with mask** (attach source first, black-and-white mask second; white regions regenerate).
