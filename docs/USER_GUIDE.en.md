# 📖 LlamaPulse Studio User Guide

[简体中文](USER_GUIDE.md)

Welcome to **LlamaPulse Studio**! This guide walks you through installation, downloading the inference engine and local GGUF models, everyday workflows, real-time telemetry metrics, and all six Settings pages.

---

## Table of Contents

1. [System Requirements & Quick Installation](#1-system-requirements--quick-installation)
2. [First-Time Setup: Engine & Models](#2-first-time-setup-engine--models)
3. [Main Interface & Daily Workflow](#3-main-interface--daily-workflow)
4. [Real-Time Telemetry & Token Analytics](#4-real-time-telemetry--token-analytics)
5. [All Six Settings Pages](#5-all-six-settings-pages)
6. [FAQ](#6-faq)

---

## 1. System Requirements & Quick Installation

### System Requirements
- **OS**: Windows 10 (1903+) or Windows 11 (64-bit)
- **Runtime**: No Node.js, Python, or Visual Studio required (uses the built-in Microsoft Edge WebView2 runtime)
- **Hardware**:
  - Recommended: NVIDIA RTX 30/40/50 GPU (CUDA acceleration) or Vulkan-capable AMD / Intel GPU
  - CPU-only fallback is also supported for smaller models

### Installation Steps
1. Download the latest **`LlamaPulse-Setup.exe`** installer from **GitHub Releases**.
2. Run the wizard, pick an install directory (per-user install by default, no admin rights needed), and optionally create Desktop / Start Menu shortcuts.
3. Click **Install** — setup finishes in ~3 seconds and launches **LlamaPulse Studio**.
4. To uninstall, remove **LlamaPulse Studio** from Windows **Apps & Features** — the install folder, cached files, and shortcuts are removed completely (your external models folder is never touched).

---

## 2. First-Time Setup: Engine & Models

On launch, the app stays in **zero-VRAM standby** without loading any model into GPU memory:

![Zero-VRAM standby home](images/01-home-light.png)

### Step 1: Download `llama-server.exe`
Open the gear icon in the top-right corner (or **Settings** at the bottom left) and go to **Models & Engine**:

![Settings - Models & Engine](images/03-settings-models.png)

1. Verify your **llama.cpp Engine Directory** (or click **Browse...** if you already have `llama-server.exe`).
2. Under **Download / Update Engine**, choose the backend matching your hardware:
   - **NVIDIA RTX 40 / 50 (modern driver)**: `NVIDIA CUDA 13.x` (Recommended)
   - **Older NVIDIA drivers**: `NVIDIA CUDA 12.4`
   - **AMD / Intel GPUs**: `Vulkan Universal GPU`
   - **CPU only**: `CPU-only Fallback`
3. Click **Download / Update** and wait until you see `✓ Found llama-server.exe`.

### Step 2: Download & Add GGUF Models
You can search and download GGUF models directly from the built-in **Model Hub** in the left sidebar (with automatic quantization recommendations based on your GPU VRAM/RAM and resumable downloads):

![Built-in Model Hub](images/08-model-hub.png)

You can also download `.gguf` files manually from open model hubs and place them under your models root folder:
- [Hugging Face — Unsloth GGUF Collection](https://huggingface.co/unsloth)
- [ModelScope — Unsloth GGUF Collection](https://modelscope.cn/organization/unsloth)

Example folder layout:
```text
D:\LLM\models\
├── Qwen4-35B-A3B-GGUF\
│   ├── Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf
│   ├── Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf
│   └── mmproj-BF16.gguf            ← Optional: enables image vision automatically
└── gemma-4-26B-A4B-it-GGUF\
    ├── gemma-4-26B-A4B-it-UD-IQ4_NL.gguf
    └── mmproj-BF16.gguf
```
Click **Save Settings** (or **Refresh** inside the composer model dropdown). Multi-shard GGUF files are grouped automatically and paired with any `mmproj-*.gguf` in the same folder.

#### Recommended Model Sizing by VRAM

| GPU VRAM | Suggested Model Size | Quantization | Notes |
| :--- | :--- | :--- | :--- |
| **8 GB VRAM** | 7B–9B dense (e.g. Qwen3.5 9B / Gemma 4 E4B) | `Q4_K_M` / `Q5_K_M` | Snappy everyday Q&A |
| **12 GB VRAM** | 12B–14B dense (e.g. Gemma-4-12B / Qwen3 14B) | `Q4_K_M` / `Q6_K` | Balanced speed & quality |
| **16 GB VRAM + 32–48 GB RAM** | **Gemma-4-26B-A4B-it** / **Qwen4-35B-A3B** / **gpt-oss-20b** | `UD-IQ4_NL` / `UD-IQ4_XS` | MoE hybrid offload reaches **128K–384K** context at 60–100 tok/s |
| **24 GB+ VRAM** | 27B–32B dense or higher-precision MoE | `Q4_K_M`–`Q8_0` | Full-VRAM fidelity & high speed |

---

## 3. Main Interface & Daily Workflow

![Chat and real-time telemetry](images/02-chat-light.png)

![Live inference and hardware monitoring](images/00-telemetry-live.gif)

### Top Bar
- **Model Status Pill**:
  - When showing `Idle · No model loaded`, click it to **preload** the selected model immediately — or simply send a message to auto-load it.
  - While running, click **Unload** next to it to release all GPU VRAM within a second.
- **Hardware Monitor Strip**: Live `VRAM`, `GPU temp/power` (hover to see the exact GPU model), `RAM`, and `KV Slot` usage.
- **Right-Side Icons**: Theme palette (14 presets), Settings gear, and Telemetry panel toggle.

### Composer Control Bar
From left to right:
1. **`+` Attach Menu**:
   - **Upload Images** (or `Ctrl+V` / drag-and-drop screenshots) for vision analysis via `mmproj`.
   - **Upload Files / Docs**: source code, TXT, Markdown, JSON, CSV, Word (`.docx`), and Excel (`.xlsx`).
   - **Add Project Folder**: builds a directory tree and extracts key source files automatically.
2. **Model Picker**: Switch between detected local models and automatically load each model's bound hardware & sampling profile.
3. **Thinking Effort (4 instant tiers, no reload needed)**:
   - `Off`: direct output for lowest TTFT;
   - `Fast · low` / `Std · high` / `Deep · xhigh`: combines native template effort levels with nonlinear token-budget fallbacks.
4. **Web Search Toggle**: Automatically searches the web and attaches clickable `[Source N ↗]` citations with hover previews (works both through a system proxy and via direct proxy-free news sources).
5. **Context Quota Pill**: Shows remaining context percentage; hover for exact used/remaining token counts and click `↻` to refresh.

### Code Folding, Live Previews & Context Menus
- **Smart Code Folding**: Long code blocks fold cleanly after your configured line threshold with a top preview and expand/collapse/copy buttons that stay responsive even during streaming.
- **Live SVG & HTML Preview**: Complete SVG or HTML/Canvas outputs automatically render in a sandboxed preview card with one-click `.svg` download or interactive preview.
- **Custom Right-Click Menu**: Right-click any message to copy text or revert to that turn; right-click sidebar chats to open or delete them.

---

## 4. Real-Time Telemetry & Token Analytics

The right inspector offers **Telemetry** and **Logs** tabs, and the left sidebar opens the full offline **Token Analytics** dashboard (with CSV/JSON export):

| Metric | Description |
| :--- | :--- |
| **Decode Speed (tok/s)** | Token generation speed during output (25+ tok/s feels responsive; 60–100+ tok/s is very fast) |
| **Prefill Speed (tok/s)** | Speed at which the model reads your prompt history, docs, or code files |
| **TTFT** | Time from sending a message to receiving the first token |
| **KV Cache Hit** | Share of prompt tokens reused directly from VRAM cache. Keeping model, prompt, and thinking tier unchanged between follow-ups achieves **90%–99%** hit rates |
| **MTP Acceptance** | For models with Multi-Token Prediction heads (e.g. Qwen4), speculative acceptance rate and average speedup factor (e.g. `86% · 1.86x`) |
| **Output Breakdown** | Splits each turn into Thinking vs. Answer tokens, and warns clearly if a reply hits the max output token limit |

---

## 5. All Six Settings Pages

### 5.1 Models & Engine
Configure your models root folder, `llama.cpp` directory, online engine download/update, local port (default `8088`), on-demand startup behavior, and idle auto-unload timer.

### 5.2 Hardware & Inference (Bound per Model)

![Settings - Hardware & Inference](images/04-settings-engine.png)

> 🔗 The top banner shows which model's profile you are editing. Click **Reset to Smart Defaults** to inspect the model's GGUF metadata and your real GPU/CPU specs and fill recommended parameters.

- **Context Size (`-c`)**: Quick chips (`64K / 128K / 256K / 384K / 512K / 1M`), **Custom** K input, or any exact token count (no hard cap).
- **KV-Key / KV-Value Precision (`-ctk / -ctv`)**: Dual `q8_0` is recommended for half the VRAM with near-lossless quality; V can be lowered to `q4_0` for extreme context lengths.
- **VRAM Allocation**:
  - `Auto Fit (--fit on)` (Recommended): keeps your configured `GPU Headroom (MiB)` and fills remaining VRAM with model weights and KV cache.
  - `Manual Layers (-ngl)`: specify exact GPU layers or `all`.
- **MoE & Batch Tuning**: `-ncmoe` (CPU expert layers), `--moe-cache-mib` (VRAM hot cache for CPU experts), uncapped `Batch (-b)` / `uBatch (-ub)`, and uncapped `Threads (-t)` / `Batch Threads (-tb)`.
- **Acceleration & Extra CLI Args**: `MTP`, `Flash Attention`, `KV Offload`, `Context Shift`, `mmproj` vision auto-attach, raw extra CLI flags, and a live copyable command preview.

### 5.3 Chat & Sampling (Bound per Model)
- **Long-Chat & Context Strategy**: Limit history turns sent and toggle automatic context compaction at ≥85% usage (keeps the entire visible chat history while summarizing older turns).
- **Presets**: **Precise Coding**, **Balanced**, **Creative**, plus **Reset to Official**.
- **Fine-Grained Controls**: `Temperature`, `Top-P`, `Top-K`, `Min-P`, `Repeat Penalty`, `Presence`, `Frequency`, `DRY Multiplier`, `Seed`, `Stop Sequences`, global `System Prompt`, and uncapped `Max Output`.

### 5.4 Appearance & Layout (14 Themes · Bilingual UI · Custom Layout)

![Settings - Appearance & Layout](images/05-settings-themes.png)

![Themes and customizable layout](images/07-layout-themes-demo.gif)

- **Appearance Theme (collapsed by default)**: Click the header bar to expand all **14 themes** (6 signature material/typography/geometry style themes + 8 classic color palettes), synced with the Windows 11 title bar.
- **Interface Language**: Switch between `简体中文` and `English` instantly with no restart.
- **Layout & Display Customization**: One-click presets (`Standard`, `Focus Mode`, `Monitor Pro`, `Reset Defaults`); reposition or hide the history sidebar, telemetry panel, hardware monitor bar, engine badge, context quota, and composer subbar/API URL; toggle individual items; and reorder or toggle the **5 telemetry cards (`↑` / `↓`)**.

### 5.5 Interaction & Data
- **Interaction, Code & Window**: Switch `Enter` vs `Shift+Enter` sending, set auto-collapse line threshold for code blocks, and choose exit vs minimize-to-tray on window close.
- **Local OpenAI-Compatible API**: Enable a persistent API key (localhost `127.0.0.1` only) for Chatbox, Cherry Studio, Cursor, or Python SDKs.
- **Chat Data & Backup**: Export all conversations as JSON or clear history.

### 5.6 About

![Settings - About](images/06-settings-about.png)

Check the current version, run **Check Updates / Update Now**, view detected GPU / CPU / RAM specs, inspect the local API endpoint, and jump to official engine and model repositories.

---

## 6. FAQ

**Q1: Do I have to reconfigure context and sampling every time I switch models?**  
No. LlamaPulse Studio binds hardware and sampling settings to each model path automatically, and computes smart defaults the first time you select a new GGUF model.

**Q2: Why does KV cache hit rate occasionally show `0%`?**  
The KV cache lives in VRAM for the current prompt prefix. Restarting the engine, unloading VRAM, switching models, or changing the Thinking tier / System Prompt changes the prefix and triggers a fresh prefill. Subsequent follow-ups with unchanged settings hit 90%–99%.

**Q3: What should I do if a reply stops with "Output limit reached"?**  
Combined thinking + answer tokens hit `Max Output`. Click **▶ Continue** on the reply to resume seamlessly, raise `Max Output` under **Settings → Chat & Sampling** (e.g. `32768` or `65536`), or lower the Thinking tier.

**Q4: Does web search work without a proxy?**  
Yes. Web search automatically uses proxy-free real-time news sources when no proxy is active, and blends additional global news sources when a system proxy is enabled.
