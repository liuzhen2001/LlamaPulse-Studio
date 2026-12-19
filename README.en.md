<div align="center">

# ⚡ LlamaPulse Studio

**A lightweight, native, zero-dependency local LLM workstation and real-time telemetry dashboard for Windows**

Built with **Native C# (.NET) + WebView2 + llama.cpp** · No Node.js / Python required · Double-click to install

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0ea5e9?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio)
[![Engine](https://img.shields.io/badge/Backend-llama.cpp-6366f1?style=flat-square)](https://github.com/ggml-org/llama.cpp)
[![Release](https://img.shields.io/github/v/release/liuzhen2001/LlamaPulse-Studio?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/liuzhen2001/LlamaPulse-Studio/total?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio/releases)
[![License](https://img.shields.io/badge/License-MIT-10b981?style=flat-square)](LICENSE)

[简体中文](README.md) · [📖 User Guide (Chinese)](docs/USER_GUIDE.md) · [🚀 Quick Start](#quick-start) · [⬇ Download](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest)

</div>

---

## Why LlamaPulse Studio?

Running local LLMs on Windows usually means terminal commands, environment setup, and no visibility into VRAM usage, generation speed, or cache hit rate. LlamaPulse Studio wraps `llama.cpp` in a native desktop app: double-click to install, no Node.js or Python, with a live telemetry panel for GPU temperature/power and inference speed, and per-model parameter memory when you switch models.

## ✨ Screenshots

### Zero-VRAM standby home (light theme)
![LlamaPulse Studio home](docs/images/01-home-light.png)

### Deep reasoning, live SVG preview and full telemetry (dark theme)
![Chat and real-time telemetry](docs/images/02-chat-dark.png)

## 🌟 Features

- **Zero-dependency native app**: Pure C# + built-in WebView2, installer is only ~670 KB. Standard install wizard, Start Menu/desktop shortcuts, clean uninstall.
- **Built-in llama.cpp downloader**: Auto-detects your GPU (NVIDIA CUDA 13/12, Vulkan, CPU) and fetches the latest official `llama-server.exe` in one click.
- **Zero-VRAM on-demand loading**: Uses no VRAM at startup; the model loads on your first message. One-click VRAM release and idle auto-sleep.
- **Per-model parameter binding + smart GGUF recommendations**: Parses GGUF metadata (architecture, native context, MoE/hybrid KV, MTP, thinking template) and recommends settings based on your VRAM and CPU cores. Each model keeps its own hardware and sampling parameters.
- **Pro-grade inference telemetry**: Live GPU VRAM/temperature/power/utilization, system RAM, KV slots, generation speed (tok/s), prefill speed, time-to-first-token (TTFT), **KV prefix-cache hit rate**, **MTP speculative-decoding acceptance rate**, raw logs, and a token statistics dashboard.
- **Deep parameter control**: 64K–1M+ context, independent K/V cache quantization (`-ctk / -ctv`), `--fit` auto-allocation or manual `-ngl`, MoE CPU offload, uncapped batch/threads/max output, extra CLI args passthrough, with a live preview of the full launch command.
- **Real-time web search, with or without a proxy**: Splits multi-entity queries automatically; combines Google News + Bing News + Chinese real-time news with a proxy, or uses direct domestic news channels without one. Clickable source cards included.
- **Multimodal & productivity**: Paste/upload images (auto-mounts `mmproj-*.gguf`), upload text/code/Word/Excel or whole project folders; code blocks with line numbers, streaming expand/collapse, and a live **SVG/HTML Canvas sandbox preview**.
- **8 Antigravity-style themes**: 5 dark + 3 light, synced with the Windows 11 title bar color.

## 🚀 Quick Start

1. **Install** — Download `LlamaPulse-Setup.exe` from [Releases](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest) and run the wizard (~3 seconds).
2. **Get the engine** — Open LlamaPulse Studio, go to **Settings → Models & Engine**, and click **Download / Update** to fetch the `llama-server.exe` build for your GPU.
3. **Add a model** — Download any `.gguf` model from [Hugging Face (Unsloth)](https://huggingface.co/unsloth) or [ModelScope](https://modelscope.cn/organization/unsloth) (put `mmproj-*.gguf` in the same folder for vision), place it in your model directory (e.g. `D:\LLM\models`), pick it in the input box, and start chatting — it loads automatically.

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
