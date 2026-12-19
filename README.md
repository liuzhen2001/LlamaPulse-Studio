<div align="center">

# ⚡ LlamaPulse Studio

**轻量、原生、零依赖的 Windows 本地大模型工作台与实时遥测面板**

基于 **Native C# (.NET) + WebView2 + llama.cpp** 构建 · 无需安装 Node.js / Python · 双击安装即用

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0ea5e9?style=flat-square)](https://github.com)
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

### 实时推理与全维本地硬件监控（东京夜幕深色主题）
![LlamaPulse Studio 实时遥测演示](docs/images/00-telemetry-live.gif)

> 🔒 **100% 本地监控（Local-only Live Hardware Monitor）**：所有显存、温度、功耗、速度、KV/MTP 指标与对话记录均仅在本机采集和存储，零云端遥测上报，不会向任何外部服务器发送你的数据。

### 零显存待命主页（纯净晨雾浅色主题）
![LlamaPulse Studio 主界面](docs/images/01-home-light.png)

### 深度推理、SVG 实时预览与全维遥测（东京夜幕深色主题）
![对话与实时遥测](docs/images/02-chat-dark.png)

---

## 📊 与主流本地大模型桌面工具对比（2026-12）

| 工具 | 安装包体积 | 开源 / 技术栈 | 实时硬件 & KV/MTP 监控 | 备注 |
|---|---:|---|---|---|
| **LlamaPulse Studio** | **~0.7 MB** | MIT · Native C# + WebView2 | ✅ 全维同屏 + CSV/JSON 导出 | 零依赖，安装包最小 |
| LM Studio | ~660 MB | 闭源 · Electron | 需外部工具补充 | 生态成熟、体积较大 |
| GPT4All | ~750 MB | 开源 · Qt | 基础 | 更新趋缓 |
| Ollama (Windows) | ~1.7 GB | 开源 · Go | 仅命令行基础指标 | CLI 生态最强 |

> **透明说明**：上述 `~0.7 MB` 为 LlamaPulse Studio 本体安装包体积。首次使用时，软件内一键下载官方 `llama.cpp` 引擎包的额外体积约为：CPU 版 `~25 MB` / Vulkan 版 `~39 MB` / NVIDIA CUDA 版 `~300–500 MB`（直接从官方 GitHub Releases 拉取并执行 SHA-256 校验）。

---

## 🌟 核心特性

- **零依赖原生桌面端**：纯 C# + 系统内置 WebView2，安装包仅 ~670 KB，无需配置 Node.js 或 Python 环境，支持常规安装向导、开始菜单/桌面快捷方式与干净卸载。
- **内置 `llama.cpp` 引擎下载器**：软件内自动识别显卡类型（NVIDIA CUDA 13/12、Vulkan、CPU），一键拉取最新官方 `llama-server.exe`，告别手动折腾环境变量。
- **零显存按需加载 & 自动回收**：启动软件不占显存，发送第一条消息或点击状态胶囊按需加载模型；支持一键释放显存与闲置自动休眠。
- **多模型独立参数绑定 + GGUF 智能推荐**：自动解析模型 GGUF 元数据（架构、原生上下文、MoE/混合 KV、MTP 支持、思考模板）并结合本机显存与 CPU 核心数生成推荐配置；切换模型时自动独立保存与载入该模型专属的硬件与采样参数。
- **内置模型中心 & 显存智能推荐（v1.2）**：支持在 **ModelScope 魔搭（国内直连）**、**HF-Mirror**、**Hugging Face** 一键搜索 GGUF 模型；自动识别本机显存与内存，标出最适配量化版本，支持分片自动归并、`mmproj` 视觉文件联选、**.part 断点续传**与流式 SHA-256 校验。
- **遥测数据导出（v1.2）**：支持将单会话或全部历史推理记录（`tok/s`、预填充速度、TTFT、KV 命中率、MTP 接受率、思考/正文 Token）一键导出为 **CSV（兼容 Excel 中文）** 或 **JSON（含硬件信息与均值汇总）**，方便做基准测试与对比。
- **本地 OpenAI 兼容 API 密钥管理（v1.2）**：默认关闭并始终仅监听 `127.0.0.1`；按需开启固定 API Key 后可一键复制 Base URL / Key 或重置密钥，内置 `curl` 与 Python SDK 示例，方便对接 Chatbox / Cherry Studio / Cursor 等本地客户端。
- **安全与可靠性加固（v1.1）**：引擎下载 SHA-256 + 域名校验与原子 Staging 回滚、配置白名单与 `extraArgs` 防御、严格 CSP、SSRF/Office/GGUF 防护、`File.Replace` 原子落盘与 `.bak` 自动恢复、引擎崩溃状态自恢复。
- **专业级推理调试与全维遥测**：实时监控 GPU 显存/温度/功耗/利用率、系统内存、KV 槽位、生成速度（tok/s）、预填充速度、首字延迟（TTFT）、**KV 前缀缓存命中率**、**MTP 投机解码接受率**与底层实时日志；内置独立 **Token 统计看板**。
- **高自由度底层参数调控**：支持 `64K ~ 1M+` 及任意自定义上下文、独立 K/V 缓存量化（`-ctk / -ctv`）、`--fit` 智能分配或手动 `-ngl`、MoE CPU 卸载与显存缓存（`-ncmoe / --moe-cache-mib`）、无硬上限 Batch/线程/最大输出与额外 CLI 参数透传，并实时预览完整启动命令。
- **免代理双模实时联网**：自动拆分多品牌/多实体检索关键词；开启代理时融合 Google News + Bing News + 国内实时新闻，关闭代理时通过国内免代理实时新闻频道直连获取当天最新资讯，并附带可点击来源气泡卡片。
- **多模态与生产力增强**：支持粘贴/上传图片识图（自动挂载 `mmproj-*.gguf`）、上传文本/代码/Word/Excel 或整份代码工程文件夹；代码块带行号、可流式展开与折叠，内置 **SVG 矢量/动画与 HTML Canvas 沙箱实时预览**。
- **8 套 Antigravity 风格外观主题**：内置 5 深 + 3 浅主题（极夜深空、东京夜幕、猫布奇诺、北欧极光、翡翠深林、纯净晨雾、暖纸米白、冰川晴蓝），联动 Windows 11 原生标题栏自动染色。

---

## 🚀 三步快速上手

1. **安装软件**  
   前往本仓库 **Releases** 页面下载 `LlamaPulse-Setup.exe`，双击运行按向导完成安装（约 3 秒）。
2. **一键获取推理引擎**  
   打开 LlamaPulse Studio，点击引导卡片或进入 **设置 → 模型与引擎**，点击 **「⬇ 一键下载 / 更新」** 自动下载适配你显卡的 `llama-server.exe`。
3. **放入大模型即开始对话**  
   从 [ModelScope 魔搭 (Unsloth)](https://modelscope.cn/organization/unsloth) 或 [Hugging Face (Unsloth)](https://huggingface.co/unsloth) 下载任意 `.gguf` 模型（如带视觉识图可将同仓库的 `mmproj-*.gguf` 放同一子目录），放入你指定的模型目录（如 `D:\LLM\models`），在底部输入框左下角选择模型发消息即可自动加载！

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
│   ├── EngineDownloader.cs     # 官方 llama.cpp Release 在线检测、SHA-256 校验与原子回滚安装
│   ├── ModelHubService.cs      # 模型中心搜索、显存量化推荐、分片归并与断点续传下载
│   └── SetupProgram.cs         # 单文件安装向导与卸载程序
├── public/                     # 前端界面（编译时自动内嵌进主程序资源）
│   ├── index.html              # 主界面、Token 统计看板与 5 标签设置弹窗
│   ├── styles.css              # 8 套主题变量与 Antigravity 风格样式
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

- 推理引擎驱动：[ggml-org/llama.cpp](https://github.com/ggml-org/llama.cpp)
- 桌面渲染宿主：[Microsoft Edge WebView2](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)
- 开源协议：本项目采用 [MIT License](LICENSE) 开源。
