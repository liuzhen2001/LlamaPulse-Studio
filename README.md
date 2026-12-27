<div align="center">

# ⚡ LlamaPulse Studio

**轻量、原生、零依赖的 Windows / macOS 本地大模型工作台与实时遥测面板**

基于 **Native C# (.NET) + WebView2 / WKWebView + llama.cpp / Basalt** 构建 · 无需安装 Node.js / Python · 开箱即用

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20%7C%20macOS%2013%2B-0ea5e9?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest)
[![Engine](https://img.shields.io/badge/Backend-llama.cpp-6366f1?style=flat-square)](https://github.com/ggml-org/llama.cpp)
[![Release](https://img.shields.io/github/v/release/liuzhen2001/LlamaPulse-Studio?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/liuzhen2001/LlamaPulse-Studio/total?style=flat-square)](https://github.com/liuzhen2001/LlamaPulse-Studio/releases)
[![License](https://img.shields.io/badge/License-MIT-10b981?style=flat-square)](LICENSE)

[English](README.en.md) · [📖 完整图文使用手册](docs/USER_GUIDE.md) · [🚀 快速安装](#三步快速上手) · [⬇ 下载安装包](https://github.com/liuzhen2001/LlamaPulse-Studio/releases/latest) · [🛠️ 源码编译](#从源码编译)

</div>

---

## 👋 写在前面

之前想在自己电脑上跑本地大模型，试了一圈常见的工具，要么每次都要开黑框敲命令、配各种环境太麻烦，要么界面不太顺手、看不到显存占用、生成速度、缓存命中率这些想看的参数，一直没找到特别合心意的。

于是干脆就用 AI 一边聊一边改，把平时自己想要的功能全都“手搓”进了这个工具里：双击安装就能用、不用装 Node.js 或 Python，右侧还能实时看显卡温度功耗和推理速度，切换不同模型也会自动记住各自的参数。

工具还有很多缺陷，希望大家有问题可以一起沟通交流改进！

---

## ✨ 界面预览

> 统一采用 **纯净晨雾** 主题实拍。所有显存、温度、功耗、速度、KV/MTP 指标与对话记录均仅在本机采集和存储，零云端上报。

### 实时推理与全维本地硬件监控
![LlamaPulse Studio 实时遥测演示](docs/images/00-telemetry-live.gif)

### 零显存待命主页
![LlamaPulse Studio 主界面](docs/images/01-home-light.png)

### 深度推理、SVG 实时预览与全维遥测
![对话与实时遥测](docs/images/02-chat-light.png)

### 模型中心：GGUF / Basalt 一站式搜索筛选与管理
![模型中心](docs/images/13-model-hub-filter.gif)

### 模型对比实验室：同题 A/B 实测与报告卡
![模型对比实验室](docs/images/12-model-compare-live.gif)

### 一键生成对比报告卡
![对比报告卡](docs/images/10-compare-report-card.png)

### 14 套风格主题与自由布局定制
![主题切换与布局定制演示](docs/images/07-layout-themes-demo.gif)

---

## 📊 与主流本地大模型桌面工具对比（2026-12）

| 工具 | 安装包体积 | 开源 / 技术栈 | 实时硬件 & KV/MTP 监控 | 备注 |
|---|---:|---|---|---|
| **LlamaPulse Studio** | **~0.7 MB** | MIT · Native C# + WebView2 | ✅ 全维同屏 + CSV/JSON 导出 | 零依赖，安装包最小 |
| LM Studio | ~660 MB | 闭源 · Electron | 需外部工具补充 | 生态成熟、体积较大 |
| GPT4All | ~750 MB | 开源 · Qt | 基础 | 更新趋缓 |
| Ollama (Windows) | ~1.7 GB | 开源 · Go | 仅命令行基础指标 | CLI 生态最强 |

> 首次使用时，软件内会一键下载官方 `llama.cpp` 引擎包（CPU ~25 MB / Vulkan ~39 MB / NVIDIA CUDA ~300–500 MB）。

---

## 🌟 核心特性

- **极轻原生 & 开箱即用**：纯 C# + WebView2 原生桌面端，安装包仅 ~0.7 MB，无需 Node.js / Python，内置推理引擎一键下载与应用内一键更新。
- **RTX 50 系专属 Basalt 极速引擎**：自动识别 Blackwell 显卡，推荐并一键安装 Basalt，原生运行 `.basalt` NVFP4 模型，同模型生成速度可达 GGUF 的数倍；GGUF 与 Basalt 在同一界面无缝切换。
- **模型对比实验室**：同一道题并排跑两个模型（不同量化 / GGUF vs Basalt / 远程节点），自动记录速度、首字、显存与功耗，并一键生成可分享的对比报告卡。
- **零显存待命 & 长对话不断线**：启动软件不占显存，发消息按需加载、闲置自动释放；上下文接近上限可自动压缩重算，单次输出截断支持一键继续生成。
- **内置模型中心 & 显存推荐**：支持 ModelScope 魔搭、HF-Mirror、Hugging Face 搜索 GGUF / Basalt 模型（可按类型筛选），自动按本机显存推荐合适版本；多线程分片下载、断点续传、下载队列，并可在「已下载管理」中一键清理。
- **全维本地实时监控 & 导出**：同屏查看 GPU 显存/温度/功耗、生成与预填充速度、TTFT、KV 缓存命中率、MTP 接受率、本轮耗电估算与 Token 统计看板；支持历史曲线、测速报告卡与 CSV / JSON 导出。
- **多模型独立记忆 & 自由调参**：自动识别模型架构并匹配硬件推荐参数，切换模型自动保存各自设置；支持 64K–1M+ 自定义上下文、K/V 缓存量化与 MoE 混合卸载。
- **本地 OpenAI 兼容接口 & 远程节点**：一键开启对外 API（可选局域网访问），自带 curl / Python / Cherry Studio / VS Code 接入示例；也可把另一台电脑上的推理服务当作「远程节点」直接使用。
- **角色预设 & 显存预算**：一键切换系统提示词角色并支持导入导出；选模型时实时估算权重 / KV / 缓冲显存占用，提前避免爆显存。
- **实时联网 & 多模态生产力**：支持联网检索并附带可点击来源（直连与代理模式均可）；支持粘贴图片识图、上传文档/代码工程，内置代码块折叠与 SVG / HTML 实时预览。
- **14 套主题 & 自由布局 & 中英切换**：包含 8 套经典配色 + 6 套材质/字体/形态风格主题（极光毛玻璃、赛博终端、新粗野主义、社论杂志、液态晴空、工程蓝图），支持自定义面板位置、展示项显隐与遥测卡片排序，并可一键切换简体中文 / English 界面。

---

## 🚀 三步快速上手

1. **安装软件**  
   - **Windows**：前往 **Releases** 下载 `LlamaPulse-Setup.exe`，双击运行按向导安装（若出现 SmartScreen 提示，点击「更多信息 → 仍要运行」）。  
   - **macOS (Apple Silicon)**：前往 **Releases**（或 GitHub Actions 产物）下载 `LlamaPulse-Studio-macos-arm64.dmg`，拖入「应用程序」；首次打开未签名应用若被 Gatekeeper 拦截，在终端执行一次：  
     `xattr -cr "/Applications/LlamaPulse Studio.app"`
2. **一键获取推理引擎**  
   打开 LlamaPulse Studio，点击引导卡片或进入 **设置 → 模型与引擎**，点击 **「⬇ 一键下载 / 更新」**（RTX 50 系推荐 Basalt，其他 Windows 显卡为 `llama-server.exe`，macOS 自动下载 Metal 加速版 `llama-server`）。
3. **添加大模型即可对话**  
   在左侧 **「模型中心」** 直接搜索并下载模型（自动按显存推荐版本，支持断点续传）；也可手动把 `.gguf` / `.basalt` 文件放入模型目录，选好模型发消息即可自动加载。

> 📘 详细的模型选型、参数调优、遥测指标解读与常见问题，请查看 **[完整图文使用手册 (docs/USER_GUIDE.md)](docs/USER_GUIDE.md)**。

---

## 🛠️ 从源码编译

本项目无需安装 Visual Studio，仅依赖 Windows 自带的 `.NET Framework 4.x` 编译器（`csc.exe`）：

```bat
:: 仅编译主程序 LlamaPulse.exe
build-native.bat

:: 编译主程序并打包单文件安装向导 LlamaPulse-Setup.exe
build-installer.bat
```

### 目录结构

```text
llama-pulse/
├── native/                     # 原生 C# 后端与桌面宿主
│   ├── Program.cs              # WinForms + WebView2 宿主、托盘、DWM 标题栏主题联动
│   ├── BackendServer.cs        # 本地鉴权 HTTP/SSE 服务、流式推理代理、模型切换 API
│   ├── LlamaEngine.cs          # llama-server 进程生命周期、参数构建、阶梯降级重试、遥测解析
│   ├── ModelsAndStore.cs       # 配置/会话持久化、多模型独立配置绑定、GGUF 智能参数推荐
│   ├── SystemAndFiles.cs       # GGUF 元数据解析、硬件探测、文档/代码工程读取
│   ├── WebSearchService.cs     # 双模实时联网检索（含免代理国内新闻直连）与正文提取
│   ├── EngineDownloader.cs     # llama.cpp 引擎下载与安装
│   ├── ModelHubService.cs      # 模型中心搜索、量化推荐与下载
│   ├── AppUpdater.cs           # 应用更新检查与升级
│   └── SetupProgram.cs         # 安装与卸载向导
├── public/                     # 前端界面（编译时内嵌进主程序）
│   ├── index.html              # 主界面与弹窗布局
│   ├── styles.css              # 14 套主题变量、风格材质与自由布局样式
│   └── app.js                  # 流式渲染、代码折叠/预览、图表绘制与交互逻辑
├── docs/
│   ├── USER_GUIDE.md           # 图文详细使用手册
│   └── images/                 # 手册与 README 界面截图
├── app.ico                     # 多分辨率应用图标
├── build-native.bat            # 原生主程序编译脚本
├── build-installer.bat         # 单文件安装向导打包脚本
└── LICENSE                     # MIT 开源协议
```

---

## 🙏 致谢与协议

- 推理引擎驱动：[ggml-org/llama.cpp](https://github.com/ggml-org/llama.cpp)、Basalt（RTX 50 系 NVFP4 原生引擎）
- 桌面渲染宿主：[Microsoft Edge WebView2](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)
- 开源协议：本项目采用 [MIT License](LICENSE) 开源。
