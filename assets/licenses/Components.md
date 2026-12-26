# Bundled components

- llama.cpp b12921, including GGML and the multimodal engine, is distributed under the MIT license. [Release and sources](https://github.com/ggml-org/llama.cpp/releases/tag/b12921)
- The LLVM OpenMP runtime is covered by the Apache 2.0 license with LLVM exceptions. [OpenMP sources and license](https://github.com/llvm/llvm-project/tree/main/openmp)
- .NET and the Windows Desktop runtime include their own license and third-party notices. [Microsoft .NET](https://github.com/dotnet/runtime)
- The local API uses the MIT-licensed ASP.NET Core runtime. [ASP.NET Core](https://github.com/dotnet/aspnetcore)
- Microsoft Visual C++ runtime binaries are deployed alongside the engine. [Microsoft redistribution terms and guidance](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files)
- Markdig is distributed under the BSD 2-Clause license. [Markdig 1.6.0](https://github.com/xoofx/markdig/tree/1.6.0)
- AvalonEdit is distributed under the MIT license. [AvalonEdit](https://github.com/icsharpcode/AvalonEdit)
- The laptop edition uses the MIT-licensed Open XML SDK for Word and PowerPoint export. [Open XML SDK](https://github.com/dotnet/Open-XML-SDK)
- The laptop edition uses PdfPig to extract selectable PDF text under the Apache 2.0 license. [PdfPig 0.1.16](https://github.com/UglyToad/PdfPig/releases/tag/v0.1.16)
- Speech recognition uses whisper.cpp v1.9.1, including GGML, under the MIT license. The included English speech model is a converted OpenAI Whisper model, also under the MIT license. [whisper.cpp](https://github.com/ggml-org/whisper.cpp/releases/tag/v1.9.1)
- QR and barcode reading uses ZXing.Net under the Apache 2.0 license. [ZXing.Net](https://github.com/micjahn/ZXing.Net)
- The laptop edition uses the Model Context Protocol C# SDK for its image MCP under the Apache 2.0 license. [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)

## Model weights

The supplied model repositories identify their weights as Apache 2.0. The included Qwen license text contains the Apache 2.0 terms.

- Qwen 3.5 vision models and projectors, quantized by Unsloth. [2B GGUF](https://huggingface.co/unsloth/Qwen3.5-2B-GGUF) · [4B GGUF](https://huggingface.co/unsloth/Qwen3.5-4B-GGUF)
- Qwen 3.8 distills and quantizations from empero-ai. [2B GGUF](https://huggingface.co/empero-ai/Qwen3.8-2B-Distill-GGUF) · [4B GGUF](https://huggingface.co/empero-ai/Qwen3.8-4B-Distill-GGUF)
- OpenBMB MiniCPM5-2B. [MiniCPM5-2B GGUF](https://huggingface.co/openbmb/MiniCPM5-2B-GGUF)
