<div align="center">

# ⚡ LlamaPulse Studio

**A lightweight, native, zero-dependency local LLM workstation and real-time telemetry dashboard for Windows**

Built with **Native C# (.NET) + WebView2 + llama.cpp** · No Node.js / Python required · Double-click to install

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0ea5e9?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio)
[![Engine](https://img.shields.io/badge/Backend-llama.cpp-6366f1?style=flat-square)](https://github.com/ggml-org/llama.cpp)
[![Release](https://img.shields.io/github/v/release/liuzhen2001/LlamaPulse-Studio?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/liuzhen2001/LlamaPulse-Studio/total?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio/releases)
[![License](https://img.shields.io/badge/License-MIT-10b981?style=flat-square)](LICENSE)

[简体中文](README.md) · [📖 Full User Guide](docs/USER_GUIDE.en.md) · [🚀 Quick Start](#quick-start) · [⬇ Download](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest)

</div>

---

## Why LlamaPulse Studio?

Running local LLMs on Windows usually means terminal commands, environment setup, and no visibility into VRAM usage, generation speed, or cache hit rate. LlamaPulse Studio wraps `llama.cpp` in a native desktop app: double-click to install, no Node.js or Python, with a live telemetry panel for GPU temperature/power and inference speed, and per-model parameter memory when you switch models.

## ✨ Screenshots

> Captured in the unified **Pure Mist** light theme. All VRAM, temperature, power, speed, KV/MTP metrics, and chat histories stay strictly on your PC — zero cloud telemetry.

### Live inference & local-only hardware monitor
![LlamaPulse Studio live telemetry demo](docs/images/00-telemetry-live.gif)

### Zero-VRAM standby home
![LlamaPulse Studio home](docs/images/01-home-light.png)

### Deep reasoning, live SVG preview & full telemetry
![Chat and real-time telemetry](docs/images/02-chat-light.png)

### 14 themes & customizable layout
![Themes and customizable layout demo](docs/images/07-layout-themes-demo.gif)

## 📊 Desktop Size Comparison (2026-12)

| Tool | Installer Size | License / Stack | Live GPU & KV/MTP Monitor | Notes |
|---|---:|---|---|---|
| **LlamaPulse Studio** | **~0.7 MB** | MIT · Native C# + WebView2 | ✅ All-in-one + CSV/JSON export | Zero runtime dependencies |
| LM Studio | ~660 MB | Closed · Electron | External tools needed | Rich ecosystem, heavy bundle |
| GPT4All | ~750 MB | OSS · Qt | Basic | Slowed updates |
| Ollama (Windows) | ~1.7 GB | OSS · Go | CLI basics only | Strongest CLI ecosystem |

> On first use, the app downloads the official `llama.cpp` runtime directly from GitHub Releases (CPU ~25 MB / Vulkan ~39 MB / NVIDIA CUDA ~300–500 MB).

## 🌟 Features

- **Tiny native app & ready to use**: Pure C# + built-in WebView2, ~0.7 MB installer, no Node.js or Python needed, with built-in `llama.cpp` download and one-click in-app updates.
- **Zero-VRAM standby & long-chat continuity**: Uses no VRAM at startup, loads on demand with idle auto-sleep; auto-compacts near the context limit and supports one-click continue when output is truncated.
- **Built-in Model Hub & VRAM recommendations**: Search GGUF models from ModelScope, HF-Mirror, or Hugging Face with automatic quantization recommendations for your GPU and resumable downloads.
- **All-in-one local monitor & export**: Live GPU VRAM/temp/power, gen & prefill speed, TTFT, KV cache hit rate, MTP acceptance, and token analytics dashboard — exportable as CSV or JSON.
- **Per-model settings & deep tuning**: Auto-detects model metadata to suggest optimal defaults and remembers settings per model; supports 64K–1M+ custom context, K/V cache quantization, and MoE offloading.
- **Local OpenAI-compatible API**: Optional persistent API key bound to `127.0.0.1` for Chatbox, Cherry Studio, Cursor, or Python scripts.
- **Web search & multimodal tools**: Built-in web search with clickable sources (works with or without a proxy), image vision, document/project uploads, collapsible code blocks, and live SVG / HTML preview.
- **14 themes, custom layout & bilingual UI**: 8 classic palettes plus 6 signature style themes (Aurora Glass, Cyber Terminal, Neo-Brutalism, Editorial Print, Liquid Frost, Blueprint CAD), customizable panel positions, item visibility and telemetry card order, plus instant Chinese / English switching.

## 🚀 Quick Start

1. **Install** — Download `LlamaPulse-Setup.exe` from [Releases](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest) and run the wizard (~3 seconds). *(If Windows SmartScreen warns "Unknown publisher", click **More info → Run anyway** — this is an unsigned open-source build with SHA-256 checksums.)*
2. **Get the engine** — Open LlamaPulse Studio, go to **Settings → Models & Engine**, and click **Download / Update** to fetch the `llama-server.exe` build for your GPU.
3. **Add a model** — Search and download GGUF models right from the built-in **Model Hub**, or drop `.gguf` files into your model folder, pick one in the input box, and start chatting.

## 🛠️ Build from Source

No Visual Studio needed — only the `.NET Framework 4.x` compiler (`csc.exe`) bundled with Windows:

```bat
:: Build LlamaPulse.exe only
build-native.bat

:: Build the app and package the single-file installer LlamaPulse-Setup.exe
build-installer.bat
```

## 📄 License

[MIT](LICENSE)
