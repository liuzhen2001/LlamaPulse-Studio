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
   - **RTX 50-series (Blackwell)**: the app detects it automatically and recommends the **⚡ Basalt engine**, which runs native `.basalt` NVFP4 model packages at several times GGUF speed (see "Basalt speed engine" below)
3. Click **Download / Update** and wait until you see `✓ Found llama-server.exe`.

### Step 2: Download & Add Models
Search and download models directly from the built-in **Model Hub** in the left sidebar. A query such as `Qwen4` returns both **GGUF** and **Basalt** results (filter with `All / GGUF / Basalt`); after you pick a repo, the version that best fits your GPU is marked **★ Best Fit**:

![Built-in Model Hub](images/08-model-hub.png)

![Model Hub filtering and installed models](images/13-model-hub-filter.gif)

- **Downloads**: large files use multi-threaded chunked downloads with resume, SHA-256 verification and a sequential queue; once paused you can **Resume** or **Delete** the partial download.
- **When listing a repo fails**: the exact reason is shown on the right, with **Retry** and **Retry via another mirror** buttons.
- **Installed Models**: the second tab shows disk usage, lets you select or delete a model, and cleans leftover `.part` files.

### Basalt speed engine (RTX 50-series only)
Basalt is a native NVFP4 inference engine for Blackwell GPUs (RTX 50-series) that runs `.basalt` model packages. Install it from **Settings → Models & Engine**; `.basalt` and GGUF models then appear side by side in the model picker. Use **Compare** to see the speed difference on the same prompt. Other GPUs simply keep using llama.cpp.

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
6. **Role Presets**: Switch system-prompt roles (translation, code review, writing…) in one click; create, import or export presets as JSON under **Manage Presets**.

### Model Compare Lab & Report Cards
Open **Compare** in the left sidebar, pick Model A / Model B (different quantizations of one model, GGUF vs Basalt, or a **remote node**), enter one prompt (or a quick test prompt) and click **▶ Run Compare**:

![Model Compare Lab](images/12-model-compare-live.gif)

- A and B run **sequentially** on a single GPU, recording decode speed, TTFT, peak VRAM and power. **Cold start** disables KV prefix reuse so both sides start fair.
- Drag the handles to resize the A/B width and the compare area height (double-click to reset); SVG / HTML outputs render live.
- Click **Compare Report Card** to copy or save a PNG, or copy a text summary to share:

![Compare report card](images/10-compare-report-card.png)

In normal chats you can also click **📸 Card** under a reply to generate a single-turn or whole-session benchmark card.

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
| **Energy per Turn** | Estimates Wh and cost from average power during inference (set your electricity rate in Settings), plus peak VRAM / temperature / power |
| **History Curves** | Throughput curve (last 60 turns) and GPU VRAM / power / temperature curves (last 5 minutes); hover for exact values |

---

## 5. All Six Settings Pages

### 5.1 Models & Engine
Configure your models root folder, `llama.cpp` / `Basalt` engine directories, online engine download/update, local port (default `8088`), on-demand startup behavior, and idle auto-unload timer.

- **Inference Mode**: `Local GPU` or `Remote Node`. For a remote node, enter the address of a `llama-server` / Basalt / any OpenAI-compatible service on another PC or server (e.g. `http://192.0.2.10:8088/v1`) and an optional API key, then click **Test & Fetch Models** to pick a remote model. Local VRAM stays free; chat and context compaction are forwarded to the remote node.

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
- **VRAM Budget Estimator**: For the selected model and context it splits usage into **weights / KV cache / vision / buffer** and turns red when VRAM is exceeded, suggesting a smaller quantization or context.
- **Basalt Options**: With the Basalt engine this page shows native options instead: `KV precision (--kv)`, `Vision encoder (--vision)` and `Speculative window (--spec)`.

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
- **OpenAI-Compatible API Hub**: Turn on **Expose API Service** to generate a persistent key, optionally **Allow LAN access** (API key always required), and copy the local / LAN Base URL, model ID and ready-made curl / Python / Cherry Studio / VS Code snippets:

![Settings - API Hub](images/11-settings-api-hub.png)
- **Electricity Rate**: Used to estimate per-turn / per-session energy cost.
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

**Q5: I have a strong GPU but it still feels slow. Why?**  
First check that the **★ Best Fit** version from the Model Hub fits fully in VRAM, then look at Hardware & Inference: an oversized context or MoE expert layers placed in RAM both slow things down. On RTX 50-series, running a `.basalt` NVFP4 model with the Basalt engine is usually several times faster — verify it with **Compare**.

**Q6: The Model Hub says it failed to read a repo, or downloads are slow?**  
The exact reason (404, 403, 429 rate limit, timeout…) is shown in the panel. Click **Retry**, or **Retry via Hugging Face / HF-Mirror** to switch mirrors; in mainland China prefer ModelScope or HF-Mirror.
