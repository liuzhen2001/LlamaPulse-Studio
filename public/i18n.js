(() => {
  'use strict';

  const STORAGE_KEY = 'lp-lang';

  // Exact-match Chinese -> English dictionary for static DOM elements & tooltips.
  // Original Chinese strings are cached on each node/attribute so switching back to 'zh' is 100% lossless.
  const ZH_TO_EN = {
    // ===== Topbar =====
    '收起/展开历史会话': 'Toggle sidebar',
    '点击立即加载当前所选模型': 'Click to load the selected model now',
    '待命 · 未加载模型': 'Idle · No model loaded',
    '立即卸载当前模型，1秒释放全部显存': 'Unload current model and free VRAM immediately',
    '释放显存': 'Unload',
    '显卡专用显存实时占用': 'Real-time dedicated GPU VRAM usage',
    '显卡核心温度 / 实时功耗 / 利用率': 'GPU temperature / power draw / utilization',
    '系统物理内存占用': 'System physical RAM usage',
    'llama.cpp 引擎 KV 缓存槽位驻留上下文': 'KV cache slot context occupancy in llama.cpp',
    'KV 槽': 'KV Slot',
    '切换外观主题 (14 套)': 'Switch theme (14 presets)',
    '切换外观主题 (8 套)': 'Switch theme (8 presets)',
    '打开设置 (模型目录 / 硬件参数 / 采样偏好)': 'Open Settings (Models / Hardware / Sampling)',
    '收起/展开右侧 llama 遥测与日志面板': 'Toggle telemetry & logs inspector',

    // ===== Sidebar =====
    '新建对话': 'New Chat',
    'Token 统计': 'Token Analytics',
    '模型中心': 'Model Hub',
    '历史对话': 'History',
    '打开设置': 'Open Settings',
    '设置': 'Settings',

    // ===== Welcome Hero & Engine Missing Banner =====
    '有什么可以帮你？': 'How can I help you?',
    '当前处于零显存待命状态 · 在下方选择模型并发送第一条消息即可自动加载': 'Standby with zero VRAM used · Select a model below and send a message to load it',
    '⚠️ 未检测到推理引擎': '⚠️ Inference engine missing',
    '未找到 llama-server.exe': 'llama-server.exe not found',
    '当前目录尚未安装 llama.cpp 推理引擎。可直接一键下载官方 Windows 版本，或在设置中选择已有目录。': 'The llama.cpp engine is not installed in the current directory. Download the official Windows build or select an existing folder in Settings.',
    '⬇ 一键下载 llama-server.exe': '⬇ Download llama-server.exe',
    '一键下载 llama-server.exe': 'Download llama-server.exe',
    '一键下载 / 更新': 'Download / Update',
    '📁 在设置中选择目录...': '📁 Select folder in Settings...',
    '取消下载': 'Cancel',
    '准备下载...': 'Preparing download...',
    '💻 编写 Canvas 小游戏': '💻 Build a Canvas Game',
    '🎨 动态 SVG 矢量动画': '🎨 Animated SVG Illustration',
    '🧠 逻辑推理测试': '🧠 Logic Reasoning Puzzle',
    '🖼️ 上传 / 粘贴图片分析': '🖼️ Analyze Image (Upload / Paste)',
    '请用现代 HTML5 Canvas + JS 写一个霓虹打砖块单文件小游戏，代码可以直接运行。': 'Write a single-file neon breakout game using modern HTML5 Canvas and JS that runs directly in a browser.',
    '画一个带流畅踩踏与车轮旋转动画的鹈鹕骑自行车动态 SVG。': 'Draw an animated SVG of a pelican riding a bicycle with smooth pedaling and spinning wheels.',
    '桌上有三个不透明盒子，分别贴着“全是红球”、“全是蓝球”、“一红一蓝”，但所有标签全都贴错了。最少摸几次能100%确定每个盒子里的球？': 'Three opaque boxes are labeled "All Red", "All Blue", and "One Red, One Blue", but every label is wrong. What is the minimum number of draws needed to be 100% sure what is in each box?',
    '松开鼠标添加图片或文件至当前对话': 'Drop images or files here to attach',

    // ===== Composer =====
    '输入消息，首次发送将自动加载所选模型（支持 Ctrl+V 粘贴截图）...': 'Message... first send auto-loads the model (Ctrl+V to paste images)',
    '添加图片、文件或代码工程': 'Attach image, file, or project folder',
    '上传图片': 'Upload Images',
    '支持视觉识图 · 也可 Ctrl+V 粘贴': 'Vision analysis · also supports Ctrl+V',
    '上传文件 / 文档': 'Upload Files / Docs',
    '代码、TXT、MD、JSON、CSV、Word、Excel': 'Code, TXT, MD, JSON, CSV, Word, Excel',
    '添加代码工程 / 文件夹': 'Add Project Folder',
    '自动生成目录树并读取核心源码': 'Generates folder tree and reads key source files',
    '点击切换模型（发送消息时按需加载）': 'Switch model (loads on first message)',
    '选择模型': 'Select Model',
    '重新扫描模型目录': 'Rescan models directory',
    '↻ 刷新列表': '↻ Refresh',
    '刷新列表': 'Refresh',
    '⬇ 下载新模型': '⬇ Download Models',
    '下载新模型': 'Download Models',
    '📁 管理目录...': '📁 Manage Folder...',
    '切换思考强度（即时生效，无需重载模型）': 'Switch thinking intensity (takes effect immediately)',
    '思考 · 标准': 'Think · Std',
    '思考强度 (原生优先 · 自动配额兜底)': 'Thinking Effort (Native preferred · budget fallback)',
    '关闭思考': 'Off',
    '直接输出答案，首字最快': 'Answer directly for fastest first token',
    '快速 · low': 'Fast · low',
    '轻量构思，适合问答与联网总结': 'Brief reasoning for quick Q&A and web summaries',
    '标准 · high': 'Std · high',
    '均衡推理，日常编程与分析推荐': 'Balanced reasoning for coding and analysis',
    '深度 · xhigh': 'Deep · xhigh',
    '深度长考，复杂算法与精细画图': 'Extended reasoning for complex algorithms and SVG/code',
    '开启后模型会自动联网检索最新网页资讯并附带来源': 'Automatically search the web and cite sources',
    '联网': 'Web',
    '当前对话上下文剩余可用 Token 额度': 'Remaining context token quota for this chat',
    '剩余': 'Left',
    '刷新剩余额度与实时状态': 'Refresh quota and live status',
    '发送 (Enter)': 'Send (Enter)',
    '停止生成': 'Stop generating',
    '待命中 · 发送消息自动加载模型': 'Idle · Send a message to load the model',
    '点击复制本地 OpenAI 兼容接口地址': 'Click to copy local OpenAI-compatible API URL',

    // ===== Token Analytics View =====
    '本地离线聚合解析历史会话遥测记录 · 精确追踪每次推理的输入、缓存复用、思考与吐字速度': 'Offline aggregation of local telemetry · Track prompt, cache reuse, thinking tokens, and speed',
    '导出全部历史推理遥测记录为 CSV（兼容 Excel 中文）': 'Export all inference telemetry records to CSV',
    '⬇ 导出 CSV': '⬇ Export CSV',
    '导出 CSV': 'Export CSV',
    '导出全部历史推理遥测记录与汇总指标为 JSON': 'Export all inference telemetry and summaries to JSON',
    '⬇ 导出 JSON': '⬇ Export JSON',
    '导出 JSON': 'Export JSON',
    '← 返回对话': '← Back to Chat',
    '返回对话': 'Back to Chat',
    '今天': 'Today',
    '7天': '7D',
    '30天': '30D',
    '90天': '90D',
    '全部': 'All',
    '总 Token': 'Total',
    '净增消耗': 'Net Used',
    '调用次数': 'Calls',
    '总消耗 Token': 'Total Tokens',
    '新输入 0 · 缓存 0 · 输出 0': 'New 0 · Cached 0 · Out 0',
    '平均缓存命中率': 'Avg Cache Hit',
    '总输入 0 · 思考 0 · 正文 0': 'Prompt 0 · Think 0 · Answer 0',
    '活跃天数 & 单日峰值': 'Active Days & Peak',
    '/ 30 天': '/ 30 days',
    '峰值 0': 'Peak 0',
    '归因覆盖范围': 'Scope Covered',
    '个会话': 'chats',
    '共 0 次推理 · MTP 平均 --%': '0 calls · MTP avg --%',
    '每日消耗趋势': 'Daily Usage Trend',
    '近 26 周共活跃 0 天（点击方格可筛选单日统计）': '0 active days in last 26 weeks (click a cell to filter)',
    '贡献网格': 'Heatmap',
    '近 14 天': '14D Bars',
    '连续活跃 0 天 · 单日最高 0': '0-day streak · Peak 0',
    '少': 'Less',
    '多': 'More',
    '按模型分布': 'By Model',
    '会话排行': 'Top Chats',
    '推理与加速分布': 'Modes & Acceleration',
    '新输入': 'New Prompt',
    '缓存命中': 'Cache Hit',
    '输出(含思考)': 'Output (incl. Think)',

    // ===== Model Hub View =====
    '自动检测本机显存与内存，为你智能推荐最合适的 GGUF 量化版本 · 支持断点续传与 SHA-256 校验': 'Auto-detects VRAM & RAM to recommend optimal GGUF quantizations · Resumable downloads with SHA-256 verification',
    '选择模型下载源': 'Select model download mirror',
    'ModelScope 魔搭 (国内直连高速)': 'ModelScope (CN Direct)',
    'HF-Mirror (国内镜像直连)': 'HF-Mirror (CN Mirror)',
    'Hugging Face (国际 / 代理)': 'Hugging Face (Official)',
    '搜索 GGUF / Basalt 模型或仓库，如 Qwen4、Gemma-4、DeepSeek...': 'Search GGUF / Basalt models or repos, e.g. Qwen4, Gemma-4, DeepSeek...',
    '搜索模型': 'Search',
    '精选：': 'Featured:',
    '正在下载模型...': 'Downloading model...',
    '暂停 (保留断点)': 'Pause (keep partial)',
    '继续': 'Resume',
    '暂停': 'Pause',
    '等待队列 (0)': 'Queue (0)',
    '清空队列': 'Clear Queue',
    '▶ 继续下载': '▶ Resume',
    '🗑 删除已下载部分': '🗑 Delete Partial',
    '在线发现与下载': 'Discover & Download',
    '已下载管理': 'Installed Models',
    '已下载本地模型': 'Installed Local Models',
    '正在扫描本地模型目录...': 'Scanning local models folder...',
    '暂无已下载的本地 GGUF 模型': 'No local GGUF models installed yet',
    '未完成断点文件 (.part)': 'Incomplete Partial Files (.part)',
    '可释放不再继续下载的临时分片文件': 'Remove abandoned partial download files to free disk space',
    '准备中...': 'Preparing...',
    '搜索结果': 'Search Results',
    '点击「搜索模型」或上方精选标签浏览最新 GGUF / Basalt 模型': 'Click Search or pick a featured tag to browse GGUF / Basalt models',
    '模型对比': 'Compare',
    '⚖️ 模型对比实验室': '⚖️ Model Compare Lab',
    '单卡安全顺序 A/B 实测：自动切换模型并记录输出速度、首字延迟、显存峰值与功耗差异（支持 GGUF vs Basalt NVFP4 / 远程节点）': 'Single-GPU sequential A/B benchmark: compares speed, TTFT, peak VRAM, and power across GGUF, Basalt NVFP4, or remote nodes',
    '模型 A': 'Model A',
    '模型 B': 'Model B',
    '公平冷测': 'Cold start',
    '快速测试题：': 'Quick prompts:',
    '💻 算法代码': '💻 Coding',
    '🧠 逻辑推理': '🧠 Reasoning',
    '✍️ 中文写作': '✍️ Writing',
    '📊 技术总结': '📊 Summary',
    '📋 复制对比报告': '📋 Copy Report',
    '📊 生成对比报告卡': '📊 Compare Report Card',
    '模型对比报告卡': 'Compare Report Card',
    '▶ 开始对比': '▶ Run Compare',
    '■ 停止': '■ Stop',
    '清空': 'Clear',
    '推理运行模式': 'Inference Mode',
    '本机 GPU': 'Local GPU',
    '远程节点': 'Remote Node',
    '🖥️ 本地引擎 (本机 GPU)': '🖥️ Local Engine (This GPU)',
    '🌐 远程引擎节点 (多机 / LAN)': '🌐 Remote Node (Multi-PC / LAN)',
    '远程引擎节点配置（llama-server / Basalt / OpenAI 兼容）': 'Remote Node (llama-server / Basalt / OpenAI-Compatible)',
    '远程服务地址 (Base URL)': 'Remote Base URL',
    'API Key（可选）': 'API Key (Optional)',
    '🔌 测试连接 & 拉取模型': '🔌 Test & Fetch Models',
    '远程模型 ID': 'Remote Model ID',
    '上下文参考上限 (tokens)': 'Context Reference Limit (tokens)',
    'OpenAI 兼容 API 接入中心': 'OpenAI-Compatible API Hub',
    '对外提供 API 服务': 'Expose API Service',
    '未开启': 'Off',
    '允许局域网设备访问（监听 0.0.0.0 · 强制 API Key 鉴权）': 'Allow LAN access (bind 0.0.0.0 · API Key required)',
    '本机 Base URL': 'Local Base URL',
    '局域网 Base URL（同 Wi-Fi / 网线其他设备使用）': 'LAN Base URL (for other devices on same network)',
    '当前模型 ID (model)': 'Active Model ID (model)',
    '复制示例': 'Copy Snippet',
    '量化版本与显存适配推荐': 'Quantizations & VRAM Fit',
    '请选择左侧模型': 'Select a repo',
    '同时下载视觉投影文件 (': 'Also download vision projector (',
    '· 支持识图)': '· Vision)',
    '从左侧选择一个模型仓库，自动解析各量化体积并标出最适合本机显卡/内存的版本': 'Choose a repository on the left to inspect quant sizes and best-fit picks for your hardware',

    // ===== Right Inspector =====
    '遥测剖析': 'Telemetry',
    '底层日志': 'Logs',
    '上下文剩余额度 & Token 统计': 'Context Quota & Tokens',
    '100% 剩余': '100% left',
    '立即刷新额度与实时状态': 'Refresh quota and live status',
    '剩余可用额度': 'Remaining Quota',
    '当前对话已用': 'Chat Used',
    '本会话累计生成': 'Session Generated',
    '0 tokens (0 轮)': '0 tokens (0 turns)',
    '保留全部聊天记录显示，将较早对话压缩为结构化摘要并重新计算上下文额度': 'Keep full chat visible while summarizing earlier turns to free context quota',
    '🗜️ 压缩上下文重算': '🗜️ Compact & Recalculate',
    '最新一轮 llama 推理剖析': 'Latest Inference Breakdown',
    '等待推理': 'Waiting',
    '生成速度': 'Decode Speed',
    '预填充速度': 'Prefill Speed',
    '首字延迟 (TTFT)': 'TTFT',
    'MTP 投机命中': 'MTP Acceptance',
    'KV 缓存命中率': 'KV Cache Hit',
    'KV 缓存直接复用的 Token': 'Tokens reused from KV cache',
    '本轮新计算的输入 Token': 'Newly evaluated prompt tokens',
    '前缀匹配相似度 (LCP): --': 'Prefix similarity (LCP): --',
    '单轮输出结构': 'Output Breakdown',
    '深度思考 Token': 'Thinking tokens',
    '正式回答 Token': 'Answer tokens',
    '思考: 0 tok · 正文: 0 tok · 图复用: --': 'Think: 0 tok · Answer: 0 tok · Reused: --',
    '导出本会话遥测': 'Export session telemetry',
    '导出当前对话各轮 tok/s、TTFT、KV 命中率、MTP 数据为 CSV': 'Export per-turn speed, TTFT, KV hit, and MTP stats as CSV',
    '导出当前对话完整遥测 JSON（含硬件与汇总均值）': 'Export full session telemetry JSON with hardware info',
    '吞吐速度曲线 (tok/s)': 'Throughput Curve (tok/s)',
    '生成 (tok/s)': 'Decode (tok/s)',
    '预填充 (tok/s)': 'Prefill (tok/s)',
    'GPU 显存与功耗实时监控': 'GPU VRAM & Power Monitor',
    '显存 (%)': 'VRAM (%)',
    '功耗 (%)': 'Power (%)',
    '引擎实例与休眠计时': 'Engine & Idle Timer',
    '未加载': 'Unloaded',
    '当前已加载模型': 'Loaded Model',
    '无 (0 显存)': 'None (0 VRAM)',
    '槽位 #0 已驻留': 'Slot #0 Cached',
    '闲置自动休眠': 'Idle Auto-Sleep',
    '15 分钟无操作释放显存': 'Unload after 15 min idle',
    '计时': 'Timing',
    '缓存': 'Cache',
    '警告': 'Warn',

    // ===== Settings Modal Chrome =====
    '模型与引擎': 'Models & Engine',
    '硬件与推理': 'Hardware & Inference',
    '对话与采样': 'Chat & Sampling',
    '外观与布局': 'Appearance & Layout',
    '交互与数据': 'Interaction & Data',
    '常规与数据': 'General & Data',
    '关于': 'About',
    '关闭': 'Close',
    '保存后生效': 'Changes apply on save',
    '取消': 'Cancel',
    '保存设置': 'Save Settings',

    // ===== Settings Layout Customization =====
    '服务端口与生命周期': 'Port & Lifecycle',
    '长对话与上下文策略': 'Long-Chat & Context Strategy',
    '上下文 ≥85% 自动压缩重算': 'Auto-compact context at ≥85%',
    '交互、代码与窗口行为': 'Interaction, Code & Window',
    '界面布局与展示项定制': 'Layout & Display Customization',
    '即时生效': 'Live',
    '实时预览': 'Live Preview',
    '标准三栏': 'Standard',
    '专注极简': 'Focus Mode',
    '监控大师': 'Monitor Pro',
    '恢复默认': 'Reset Defaults',
    '历史侧边栏位置': 'History Sidebar',
    '左侧 (默认)': 'Left (Default)',
    '右侧': 'Right',
    '不显示': 'Hidden',
    '遥测与日志面板位置': 'Telemetry Panel',
    '右侧 (默认)': 'Right (Default)',
    '左侧': 'Left',
    '硬件监控条位置': 'Hardware Bar',
    '顶栏右侧 (默认)': 'Topbar Right (Default)',
    '底部状态栏': 'Bottom Status Bar',
    '引擎状态徽标位置': 'Engine Badge',
    '顶栏左侧 (默认)': 'Topbar Left (Default)',
    '顶栏右侧': 'Topbar Right',
    '上下文剩余额度位置': 'Context Quota',
    '输入栏 + 遥测面板': 'Composer + Inspector',
    '仅输入栏': 'Composer Only',
    '仅遥测面板': 'Inspector Only',
    '底栏状态与 API 地址': 'Status & API Bar',
    '状态 + API': 'Hint + API',
    '仅状态提示': 'Hint Only',
    '硬件监控条单项显隐': 'Hardware Monitor Items',
    'VRAM 显存': 'VRAM',
    'GPU 温度与功耗': 'GPU Temp & Power',
    'RAM 内存': 'RAM',
    'KV 缓存槽': 'KV Slot',
    '界面功能按钮与元素显隐': 'UI Controls & Elements',
    '顶栏主题图标': 'Topbar Theme Button',
    'Token 统计入口': 'Token Analytics Nav',
    '模型中心入口': 'Model Hub Nav',
    '欢迎页推荐提问': 'Starter Prompt Chips',
    '思考强度按钮': 'Thinking Effort Pill',
    '联网搜索按钮': 'Web Search Pill',
    '消息下方推理数据条': 'Per-Message Telemetry Bar',
    '遥测面板卡片显隐与排序': 'Telemetry Cards Visibility & Order',

    // ===== Settings Pane 1: Models & Engine =====
    '本地目录配置': 'Local Directories',
    '模型存放根目录': 'Models Root Directory',
    '已识别 1 个可用模型': '1 model detected',
    '例如 D:\\LLM\\models': 'e.g. D:\\LLM\\models',
    '放入 .gguf 模型及可选 mmproj 文件后会自动扫描识别': 'Drop .gguf models and optional mmproj files here for auto-detection',
    '浏览...': 'Browse...',
    'llama.cpp 引擎目录': 'llama.cpp Engine Directory',
    '正在检测...': 'Detecting...',
    '包含 llama-server.exe 与运行库的目录': 'Folder containing llama-server.exe and runtime DLLs',
    '在线获取 / 更新引擎': 'Download / Update Engine',
    'NVIDIA CUDA 13.x (RTX 40/50 · 推荐)': 'NVIDIA CUDA 13.x (RTX 40/50 · Recommended)',
    'NVIDIA CUDA 12.4 (旧版 N 卡驱动)': 'NVIDIA CUDA 12.4 (Older NVIDIA drivers)',
    'Vulkan 通用 GPU 加速 (~39MB)': 'Vulkan Universal GPU (~39MB)',
    '纯 CPU 兼容版 (~25MB)': 'CPU-only Fallback (~25MB)',
    '⬇ 一键下载 / 更新': '⬇ Download / Update',
    '服务端口与启动策略': 'Port & Startup Policy',
    '本地引擎端口': 'Local Engine Port',
    '启动软件时行为': 'On App Startup',
    '按需加载 (推荐 · 零显存待命)': 'Load on demand (0 VRAM standby · Rec.)',
    '启动即加载上次模型': 'Auto-load last model on startup',
    '本地 OpenAI 兼容 API（外部客户端接入）': 'Local OpenAI-Compatible API (External Clients)',
    '启用固定 API Key': 'Enable persistent API key',
    '默认仅监听本机': 'Listens strictly on',
    '（不暴露到局域网）。开启后生成固定密钥供 Chatbox、Cherry Studio、Cursor、Python SDK 等本地工具调用。': ' (localhost only). Enable to generate a fixed key for Chatbox, Cherry Studio, Cursor, or Python SDK.',
    '复制地址': 'Copy URL',
    '显示/隐藏密钥': 'Show/Hide API key',
    '显示': 'Show',
    '复制': 'Copy',
    '重置': 'Rotate',
    '查看 curl / Python SDK 调用示例': 'View curl / Python SDK examples',

    // ===== Settings Pane 2: Hardware & Inference =====
    '🔗 当前独立绑定：': '🔗 Bound to model:',
    '读取当前模型 GGUF 架构与本机显存/CPU 自动计算最优硬件参数': 'Auto-calculate optimal hardware parameters from GGUF metadata and system specs',
    '✨ 恢复该模型智能推荐': '✨ Reset to Smart Defaults',
    '上下文与 KV 缓存精度': 'Context Window & KV Cache',
    '自定义': 'Custom',
    '如 300': 'e.g. 300',
    '精确控制模型上下文上限 (-c)，支持点击上方自定义直接填 K 值，或在此输入任意 token 数（无硬上限）': 'Exact context size (-c). Pick Custom above for K values or enter any token count (no hard cap)',
    '上下文上限 (-c)': 'Context Size (-c)',
    'Key 缓存精度 (-ctk)：Key 对推理精度更敏感，高上下文推荐 q8_0 或 f16': 'Key cache precision (-ctk). q8_0 or f16 recommended for high accuracy',
    'KV-Key 精度': 'KV-Key Type',
    'Value 缓存精度 (-ctv)：V 对量化容忍度更高，q8_0 几乎无损，超长上下文可降至 q4_0': 'Value cache precision (-ctv). q8_0 is nearly lossless; q4_0 saves VRAM for ultra-long contexts',
    'KV-Value 精度': 'KV-Value Type',
    'f16 (无损)': 'f16 (lossless)',
    'bf16 (原生)': 'bf16 (native)',
    'q8_0 (省显存无损 · 推荐)': 'q8_0 (balanced · Rec.)',
    'q5_1 (中等压缩)': 'q5_1 (medium)',
    'q5_0 (较高压缩)': 'q5_0 (compact)',
    'q4_0 (极限压缩)': 'q4_0 (max savings)',
    'GPU / MoE 混合卸载与批处理': 'GPU / MoE Offloading & Batching',
    '智能自适应 (--fit on) 会自动按显存余量最大化分配 GPU 层；手动模式 (-ngl) 可自行指定卸载层数': 'Auto (--fit on) maximizes GPU layers with reserved headroom; Manual (-ngl) lets you set exact layers',
    '显存分配策略': 'VRAM Allocation',
    '智能自适应 (--fit on · 推荐)': 'Auto Fit (--fit on · Rec.)',
    '手动控制层数 (-ngl)': 'Manual Layers (-ngl)',
    '给 GPU 预留的安全显存余量 (--fit-target MiB)，其余显存自动全部塞满模型与 KV': 'Safety VRAM headroom (--fit-target MiB); remaining VRAM holds weights & KV cache',
    'GPU 显存余量 (MiB)': 'GPU Headroom (MiB)',
    '手动卸载到 GPU 的层数 (-ngl)，填 all 表示全放 GPU，或填具体层数如 28': 'Layers offloaded to GPU (-ngl): use all or a number like 28',
    'GPU 层数 (-ngl)': 'GPU Layers (-ngl)',
    'all 或数字如 32': 'all or e.g. 32',
    '强制将前 N 层 MoE 专家权重放在系统内存 (-ncmoe)，-1 为自动，0 为不强制': 'Place first N MoE expert layers in RAM (-ncmoe): -1 auto, 0 disabled',
    'CPU MoE 专家层 (-ncmoe)': 'CPU MoE Layers (-ncmoe)',
    '在显存中为 CPU 专家权重开辟热缓存 (--moe-cache-mib)，0 表示关闭，高显存显卡可自由设置更大值': 'Hot VRAM cache for CPU MoE experts (--moe-cache-mib), 0 disables',
    'MoE 显存缓存 (MiB)': 'MoE VRAM Cache (MiB)',
    '逻辑批大小 (-b)，高显存 GPU 可填 2048 / 4096 / 8192 等任意更大值提升预填充吞吐': 'Logical batch size (-b); higher values boost prefill speed on high-VRAM GPUs',
    '物理微批大小 (-ub)，可下拉选常用档位或直接输入任意数值（引擎会自动保证 ≤ Batch）': 'Physical micro-batch (-ub); automatically clamped ≤ Batch',
    '限制发送给模型的多轮历史对话数量，可大幅节省上下文与预填充时间': 'Limit conversation turns sent to model to save context & prefill time',
    '携带历史轮数': 'History Turns Sent',
    '全量上下文': 'Full history',
    '最近 6 轮': 'Last 6 turns',
    '最近 12 轮': 'Last 12 turns',
    '最近 20 轮': 'Last 20 turns',
    '生成阶段 CPU 线程数 (-t)，MoE 模型建议设为物理核心数，高核数工作站无上限': 'Decode CPU threads (-t); physical cores recommended for MoE',
    '生成线程 (-t)': 'Threads (-t)',
    '预填充阶段批处理线程数 (-tb)，0 表示与 -t 相同，高核数 CPU 可自由设置更大值': 'Prefill batch threads (-tb); 0 matches -t',
    '批处理线程 (-tb)': 'Batch Threads (-tb)',
    '加速开关与自定义启动参数': 'Acceleration & Extra CLI Args',
    '针对 Qwen4 等带 MTP 头的模型开启多步投机解码，生成速度提升显著': 'Enable Multi-Token Prediction speculative decoding for supported models (e.g. Qwen4)',
    '启用 MTP 投机解码加速': 'Enable MTP speculative decoding',
    '步数': 'Drafts',
    'MTP 投机草稿步数 (--spec-draft-n-max)，默认 1，可自由输入更大步数': 'MTP draft max (--spec-draft-n-max), default 1',
    '开启 Flash Attention 以大幅降低长上下文显存占用并提速': 'Enable Flash Attention to reduce long-context VRAM and boost speed',
    '启用 Flash Attention (-fa on)': 'Enable Flash Attention (-fa on)',
    '将 KV 缓存尽量保留在 GPU 显存中；取消勾选相当于 --no-kv-offload，可在极端超长上下文下省显存但大幅降速': 'Keep KV cache in VRAM; uncheck (--no-kv-offload) to save VRAM at lower speed',
    'KV 缓存驻留显存 (关闭即 --no-kv-offload)': 'Keep KV cache on GPU (off = --no-kv-offload)',
    '当对话超出上下文上限时自动平滑裁剪最旧 KV 槽位而不报错中断': 'Automatically shift oldest KV tokens on overflow instead of erroring',
    '启用 Context Shift 超长上下文自动滑窗': 'Enable Context Shift sliding window',
    '对话占用达到上下文窗口 85% 以上时，自动把较早对话压缩为结构化摘要并重算额度': 'Automatically summarize earlier turns once context reaches ≥85%',
    '上下文 ≥85% 自动压缩重算（保留历史显示）': 'Auto-compact context at ≥85% (keeps visible history)',
    '自动加载模型目录下的 mmproj-*.gguf 以支持图片分析': 'Auto-load mmproj-*.gguf from the model directory for vision input',
    '自动挂载 mmproj 多模态识图模块': 'Auto-attach mmproj vision projector',
    '追加任意原生 llama-server CLI 参数，例如 -ot per_layer_token_embd=CPU 或 --mlock': 'Append raw llama-server CLI flags, e.g. -ot per_layer_token_embd=CPU or --mlock',
    '额外 CLI 参数 (高级覆盖)': 'Extra CLI Arguments (Advanced)',
    '例如 -ot per_layer_token_embd=CPU --mlock': 'e.g. -ot per_layer_token_embd=CPU --mlock',
    '实时命令行预览': 'Command Preview',
    '复制命令': 'Copy Command',

    // ===== Settings Pane 3: Chat & Sampling =====
    '切换模型时自动独立保存与载入': 'Saved & loaded automatically per model',
    '场景采样预设': 'Sampling Presets',
    '恢复官方推荐': 'Reset to Official',
    'Temperature 0.2 · Top-P 0.85：适合代码生成、严谨分析': 'Temperature 0.2 · Top-P 0.85: Best for coding and precise analysis',
    '🎯 精准编程': '🎯 Precise Coding',
    'Temperature 1.0 · Top-P 0.95：官方日常通用推荐': 'Temperature 1.0 · Top-P 0.95: Official balanced default',
    '⚖️ 官方均衡': '⚖️ Balanced',
    'Temperature 1.15 · Min-P 0.05：适合头脑风暴与文本创作': 'Temperature 1.15 · Min-P 0.05: Great for brainstorming & writing',
    '✨ 创意写作': '✨ Creative',
    '微调参数': 'Sampling Parameters',
    '重复惩罚': 'Repeat Penalty',
    '单次回答最大生成 Token 数（含思考+正文），可拖动滑块或直接在右侧输入框填写任意更大值': 'Max output tokens per turn (thinking + answer); drag or enter any larger value',
    '单次最大输出': 'Max Output',
    'Presence Penalty：对已出现过的词施加一次惩罚，降低车轱辘话': 'Presence penalty: discourages repeating topics already mentioned',
    'Frequency Penalty：按词出现频次惩罚，减少局部高频重复': 'Frequency penalty: reduces verbatim repetition by token frequency',
    'DRY 抗复读倍率 (0 为关闭，建议 0.8)：精准抑制长文本循环复读': 'DRY anti-repetition multiplier (0 = off, 0.8 recommended)',
    'DRY 抗复读': 'DRY Multiplier',
    '固定非负整数可复现相同回答；-1 表示每次随机': 'Set a non-negative integer for reproducible output; -1 for random',
    '随机种子 (Seed · -1 随机)': 'Seed (-1 = Random)',
    '非线性思考配额预览': 'Dynamic Thinking Budget Preview',
    '快速 1.4K · 标准 3.8K · 深度 7.7K': 'Fast 1.4K · Std 3.8K · Deep 7.7K',
    '遇到这些字符串时立即截断停止输出，多个请用逗号或换行分隔': 'Stop generation when any sequence matches (comma or newline separated)',
    '自定义停止词 (Stop Sequences)': 'Stop Sequences',
    '可选，多个用英文逗号分隔，如 <|im_end|>, END': 'Optional, comma-separated, e.g. <|im_end|>, END',
    '全局系统提示词 (System Prompt)': 'Global System Prompt',
    '默认留空以获得最快首字响应，或填写全局人设/输出规范...': 'Leave empty for fastest TTFT, or specify global instructions...',

    // ===== Settings Pane 4: General & Data =====
    '外观主题': 'Appearance Theme',
    '极夜深空': 'Midnight Dark',
    '展开全部 (14 套) ▾': 'Expand all (14) ▾',
    '收起 ▴': 'Collapse ▴',
    '界面语言': 'Interface Language',
    '显示语言': 'Display Language',
    '交互与代码显示': 'Interaction & Code Display',
    '发送消息快捷键': 'Send Shortcut',
    'Enter 发送 · Shift+Enter 换行': 'Enter to send · Shift+Enter for newline',
    'Enter 换行 · Shift+Enter 发送': 'Enter for newline · Shift+Enter to send',
    '长代码块自动折叠': 'Auto-Collapse Code',
    '超过 18 行自动折叠 (推荐)': 'Collapse over 18 lines (Recommended)',
    '所有代码块默认折叠': 'Collapse all code blocks by default',
    '不自动折叠': 'Never auto-collapse',
    '生命周期与显存回收': 'Lifecycle & VRAM Cleanup',
    '闲置自动释放显存': 'Idle Auto-Unload',
    '不自动休眠': 'Never auto-unload',
    '闲置 5 分钟释放': 'After 5 min idle',
    '闲置 10 分钟释放': 'After 10 min idle',
    '闲置 15 分钟释放': 'After 15 min idle',
    '闲置 30 分钟释放': 'After 30 min idle',
    '关闭主窗口时': 'On Window Close',
    '退出并立即释放全部显存': 'Exit and free all VRAM',
    '最小化到右下角托盘': 'Minimize to system tray',
    '对话数据与备份': 'Chat Data & Backup',
    '📤 导出全部对话 (JSON)': '📤 Export All Chats (JSON)',
    '🗑️ 清空历史对话': '🗑️ Clear All History',

    // ===== Settings Pane 5: About =====
    '轻量原生 Windows 本地大模型工作台 · 基于 C# + WebView2 + llama.cpp': 'Lightweight native Windows local LLM studio · C# + WebView2 + llama.cpp',
    '↻ 检查更新': '↻ Check Updates',
    '检查更新': 'Check Updates',
    '⚡ 立即一键更新': '⚡ Update Now',
    '当前运行环境': 'System Environment',
    '图形处理器 (GPU)': 'GPU',
    '处理器与内存': 'CPU & RAM',
    '检测中...': 'Detecting...',
    '本地 OpenAI 兼容接口': 'Local OpenAI API',
    '已识别本地模型': 'Local Models',
    '0 个': '0',
    '架构与协议': 'Stack & License',
    '快速上手与开源致谢': 'Quick Start & Credits',
    '安装后只需两步即可开始对话：在「模型与引擎」中一键下载 ': 'Two steps to get started: in Models & Engine, download ',
    '，并将任意 GGUF 模型放入模型目录，发消息时即按需自动加载、闲置自动释放显存。': ', then drop any GGUF model into your models folder. Models load on demand and auto-unload when idle.',
    '↗ llama.cpp 官方引擎': '↗ llama.cpp Releases',
    'llama.cpp 官方引擎': 'llama.cpp Releases',

    // ===== v1.7.0: VRAM Budget, Telemetry Curves, Report Card & Prompt Presets =====
    '角色': 'Role',
    '快速切换角色与系统提示词预设': 'Quick-switch role & system prompt presets',
    '角色与提示词预设': 'Role & Prompt Presets',
    '⚙ 管理预设...': '⚙ Manage Presets...',
    '显存预算实时估算': 'Live VRAM Budget Estimator',
    '选择模型后将自动读取 GGUF 头部参数估算各段显存占用。': 'Select a model to estimate VRAM breakdown from its GGUF header.',
    '角色与提示词预设库': 'Prompt Preset Library',
    '+ 新建': '+ New',
    '导入': 'Import',
    '导出': 'Export',
    '预设名称，如：代码审查专家': 'Preset name, e.g. Code Reviewer',
    '保存预设': 'Save Preset',
    '删除': 'Delete',
    '电价设置 (元/度)': 'Electricity Rate (¥/kWh)',
    '用于估算每轮/整场会话推理所消耗的电费成本（人民币元 / kWh）': 'Used to estimate electricity cost per turn / session (CNY per kWh)',
    '📸 报告卡': '📸 Card',
    '生成可一键复制/保存的测速报告卡 PNG 图片': 'Generate a shareable benchmark report card PNG',
    '最近 60 轮 · 悬停曲线查看明细': 'Last 60 turns · Hover for details',
    '最近 5 分钟环形缓存 · 悬停查看读数': '5 min ring buffer · Hover for values',
    '温度 (°C)': 'Temp (°C)',
    '推理测速报告卡': 'Benchmark Report Card',
    '本轮推理': 'Single Turn',
    '整场会话': 'Session',
    '跟随主题': 'Auto Theme',
    '极夜深色': 'Dark',
    '纯净浅色': 'Light',
    '支持一键复制 PNG 图片直接粘贴到微信/QQ/社区晒图': 'Copy the PNG card directly to paste into chats or communities',
    '📄 复制文本': '📄 Copy Text',
    '⬇ 保存 PNG': '⬇ Save PNG',
    '📋 复制图片': '📋 Copy Image',

    // ===== v1.8.0: Basalt NVFP4 Support =====
    'Basalt 引擎目录（RTX 50 系 Blackwell · 原生 NVFP4）': 'Basalt Engine Directory (RTX 50-series Blackwell · Native NVFP4)',
    '⚡ Basalt 引擎 (RTX 50 系 Blackwell 原生 NVFP4 · 极速)': '⚡ Basalt Engine (Blackwell Native NVFP4 · Fast)',
    'NVIDIA CUDA 13.x (llama.cpp · GGUF 推荐)': 'NVIDIA CUDA 13.x (llama.cpp · GGUF Recommended)',
    'NVIDIA CUDA 12.4 (llama.cpp · 旧版 N 卡)': 'NVIDIA CUDA 12.4 (llama.cpp · Older NVIDIA)',
    'Vulkan 通用 GPU 加速 (llama.cpp ~39MB)': 'Vulkan Universal GPU (llama.cpp ~39MB)',
    '纯 CPU 兼容版 (llama.cpp ~25MB)': 'CPU Compatible (llama.cpp ~25MB)',
    'Apple Silicon Metal (llama.cpp · 推荐)': 'Apple Silicon Metal (llama.cpp · Rec.)',
    'macOS Intel x64 (llama.cpp)': 'macOS Intel x64 (llama.cpp)',
    '⚡ Basalt 原生引擎专属参数 (Blackwell NVFP4)': '⚡ Basalt Native Engine Options (Blackwell NVFP4)',
    'KV 缓存精度 (--kv)': 'KV Cache Precision (--kv)',
    '视觉编码器 (--vision)': 'Vision Encoder (--vision)',
    '投机窗口 (--spec)': 'Speculative Window (--spec)',
    '自动最佳 (DFlash 2 / dmtp)': 'Auto Best (DFlash 2 / dmtp)',

    // ===== v1.8.0: Compare / Remote / API / Basalt options =====
    '思考强度': 'Thinking Effort',
    '快速': 'Fast',
    '标准': 'Standard',
    '深度': 'Deep',
    '对比完成': 'Comparison complete',
    '待命': 'Idle',
    '计算中…': 'Calculating…',
    '权重 --': 'Weights --',
    '识图 --': 'Vision --',
    '缓冲/系统 --': 'Buffer/System --',
    '峰值 --': 'Peak --',
    '本轮耗电 0.00 Wh · ≈ ¥0.0000': 'Energy 0.00 Wh · ≈ ¥0.0000',
    '简体中文 (Chinese)': '简体中文 (Chinese)',
    'int8 (官方推荐)': 'int8 (Official Rec.)',
    'nvfp4 (4-bit · 超省显存)': 'nvfp4 (4-bit · Max VRAM savings)',
    'fp16 (无损)': 'fp16 (lossless)',
    'k8v4 (实验)': 'k8v4 (experimental)',
    'k8v5 (实验)': 'k8v5 (experimental)',
    'dynamic (零闲置显存 · 推荐)': 'dynamic (0 idle VRAM · Rec.)',
    'off (关闭视觉)': 'off (vision disabled)',
    'cpu (纯 CPU 编码)': 'cpu (CPU-only encoder)',
    '0 (关闭投机解码)': '0 (speculative decoding off)',
    '选择两个模型并在下方输入同一道题目，开始并排实测对比': 'Pick two models and enter a prompt below to compare side by side',
    '支持同一模型的不同量化对比，也支持 GGUF vs Basalt NVFP4 极速对比': 'Compare quantizations, GGUF vs Basalt NVFP4, or remote nodes',
    '连接局域网另一台机器（如台式机）或远程服务器上运行的推理服务。开启后本机零显存占用，聊天与压缩摘要将直接转发至远程节点。': 'Connect to an inference service on another LAN machine or a remote server. Local VRAM stays free; chat and summaries are forwarded to the remote node.',
    '开启后生成固定 API Key，可将本机或局域网内的 Cherry Studio、Chatbox、VS Code (Continue/Cline)、Python SDK 直接接入当前运行中的模型。': 'Generates a fixed API key so Cherry Studio, Chatbox, VS Code (Continue/Cline) or the Python SDK on this PC or your LAN can use the running model.',
    '安装后只需两步即可开始对话：在「模型与引擎」中一键下载': 'Two steps to get started: in Models & Engine, download',
    '互换模型 A 与模型 B': 'Swap Model A and Model B',
    '禁用 KV 前缀缓存复用，确保两个模型都从冷启动状态公平测速': 'Disable KV prefix reuse so both models are benchmarked from a cold start',
    '左右拖动调整模型 A / B 展示宽度（双击恢复 50/50）': 'Drag to resize Model A / B width (double-click to reset 50/50)',
    '上下拖动调整对比区高度（双击恢复自适应满屏）': 'Drag to resize compare area height (double-click to auto-fit)',
    '输入同一道测试 Prompt，同时对比模型 A 与模型 B（Ctrl+Enter 快速开始）...': 'Enter one prompt to compare Model A and Model B (Ctrl+Enter to run)...',
    '若远程节点开启了密钥验证请填入': 'Fill in if the remote node requires an API key',
    '如 Qwen4-35B-A3B 或点击上方拉取': 'e.g. Qwen4-35B-A3B, or fetch via the button above',
    '放入 .gguf / .basalt 模型及可选 mmproj 文件后会自动扫描识别': 'Drop .gguf / .basalt models and optional mmproj files here for auto-detection',
    '包含 llama-server.exe 与运行库的目录（运行 GGUF 模型）': 'Folder with llama-server.exe and runtime DLLs (runs GGUF models)',
    '包含 bin\\basalt.exe 与 .venv 的目录（运行 .basalt 原生 NVFP4 模型包）': 'Folder with bin\\basalt.exe and .venv (runs native .basalt NVFP4 packages)',
    'Basalt KV 缓存精度 (--kv)：int8 为官方推荐平衡点，nvfp4 最省显存': 'Basalt KV cache precision (--kv): int8 is the balanced default; nvfp4 saves the most VRAM',
    'dynamic 模式仅在识图瞬间将视觉塔载入显存，闲置零显存占用': 'dynamic mode loads the vision tower only while analyzing images; zero idle VRAM',
    '投机解码验证窗口大小 (--spec)，自动模式将启用模型内置 DFlash 2 / dmtp 草稿器': 'Speculative verification window (--spec); auto enables the built-in DFlash 2 / dmtp drafter',
    '局域网模式自动关闭 WebUI 与 /slots 并限制浏览器跨域；持有 API Key 的局域网设备可直接调用 /v1 推理，请勿公开泄露密钥。': 'LAN mode disables WebUI and /slots and restricts browser CORS. Any LAN device holding the API key can call /v1 inference — keep the key private.'
  };

  function readStoredLang() {
    try {
      const saved = (localStorage.getItem(STORAGE_KEY) || '').toLowerCase();
      return saved === 'en' ? 'en' : 'zh';
    } catch {
      return 'zh';
    }
  }

  let currentLang = readStoredLang();

  function getLang() {
    return currentLang;
  }

  function isEn() {
    return currentLang === 'en';
  }

  function L(zh, en) {
    return currentLang === 'en' ? en : zh;
  }

  function translateText(str) {
    if (!str) return str;
    if (currentLang !== 'en') return str;
    const trimmed = str.trim();
    if (!trimmed) return str;
    const mapped = ZH_TO_EN[trimmed];
    if (!mapped) return str;
    const lead = str.slice(0, str.indexOf(trimmed));
    const trail = str.slice(str.indexOf(trimmed) + trimmed.length);
    return lead + mapped + trail;
  }

  function isSkippedNode(node) {
    const el = node.parentElement;
    if (!el) return true;
    const tag = el.tagName;
    if (tag === 'SCRIPT' || tag === 'STYLE' || tag === 'CODE' || tag === 'PRE' || tag === 'TEXTAREA') return true;
    if (el.closest('#messagesList, #logConsole, #chatList, #cmdPreviewBox, #localApiExampleCode, #appUpdateNotes, #modelPopoverList, #settingsThemeGrid, #themePopover, #tsHeatmapWrap, #tsBarsWrap, #tsBreakdownList, #mhRepoList, #mhQuantList, #cmpBodyA, #cmpBodyB')) {
      return true;
    }
    return false;
  }

  function applyToDom(root) {
    const scope = root || document.body;
    if (!scope) return;
    document.documentElement.lang = currentLang === 'en' ? 'en' : 'zh-CN';

    // 1. Text nodes (preserves inline <svg>, <code>, <strong> children cleanly)
    const walker = document.createTreeWalker(scope, NodeFilter.SHOW_TEXT, null, false);
    let node;
    while ((node = walker.nextNode())) {
      if (isSkippedNode(node)) continue;
      const cur = node.nodeValue || '';
      const trimmed = cur.trim();
      if (!trimmed) continue;

      if (node.__lpZh === undefined) {
        if (Object.prototype.hasOwnProperty.call(ZH_TO_EN, trimmed)) {
          node.__lpZh = cur;
        } else {
          continue;
        }
      }
      const nextVal = currentLang === 'en' ? translateText(node.__lpZh) : node.__lpZh;
      if (node.nodeValue !== nextVal) {
        node.nodeValue = nextVal;
      }
    }

    // 2. <option> elements (some browsers handle TreeWalker inside <select> inconsistently)
    scope.querySelectorAll('option').forEach((opt) => {
      if (opt.dataset.i18nZh === undefined) {
        const t = (opt.textContent || '').trim();
        if (Object.prototype.hasOwnProperty.call(ZH_TO_EN, t)) {
          opt.dataset.i18nZh = opt.textContent;
        } else {
          return;
        }
      }
      opt.textContent = currentLang === 'en' ? translateText(opt.dataset.i18nZh) : opt.dataset.i18nZh;
    });

    // 3. placeholder attributes
    scope.querySelectorAll('[placeholder]').forEach((el) => {
      if (el.dataset.i18nPhZh === undefined) {
        const v = (el.getAttribute('placeholder') || '').trim();
        if (Object.prototype.hasOwnProperty.call(ZH_TO_EN, v)) {
          el.dataset.i18nPhZh = el.getAttribute('placeholder');
        } else {
          return;
        }
      }
      el.setAttribute('placeholder', currentLang === 'en' ? translateText(el.dataset.i18nPhZh) : el.dataset.i18nPhZh);
    });

    // 4. data-prompt attributes (welcome starter chips)
    scope.querySelectorAll('[data-prompt]').forEach((el) => {
      const dp = el.dataset.prompt || '';
      if (dp.startsWith('__')) return;
      if (el.dataset.i18nPromptZh === undefined) {
        if (Object.prototype.hasOwnProperty.call(ZH_TO_EN, dp.trim())) {
          el.dataset.i18nPromptZh = dp;
        } else {
          return;
        }
      }
      el.dataset.prompt = currentLang === 'en' ? translateText(el.dataset.i18nPromptZh) : el.dataset.i18nPromptZh;
    });

    // 5. Tooltips: handle both migrated data-tip and native title attributes
    scope.querySelectorAll('[data-tip], [title]').forEach((el) => {
      if (el.closest('#messagesList, #logConsole, #chatList, #mhRepoList, #mhQuantList, #settingsThemeGrid')) return;
      const hasDataTip = el.hasAttribute('data-tip');
      const rawTip = hasDataTip ? (el.dataset.tip || '') : (el.getAttribute('title') || '');
      if (el.dataset.i18nTipZh === undefined) {
        const t = rawTip.trim();
        if (Object.prototype.hasOwnProperty.call(ZH_TO_EN, t)) {
          el.dataset.i18nTipZh = rawTip;
        } else {
          return;
        }
      }
      const nextTip = currentLang === 'en' ? translateText(el.dataset.i18nTipZh) : el.dataset.i18nTipZh;
      if (hasDataTip) {
        el.dataset.tip = nextTip;
      } else {
        el.setAttribute('title', nextTip);
      }
    });
  }

  function setLang(lang, persist = true) {
    currentLang = (String(lang || '').toLowerCase() === 'en') ? 'en' : 'zh';
    if (persist) {
      try { localStorage.setItem(STORAGE_KEY, currentLang); } catch {}
    }
    applyToDom(document.body);
    return currentLang;
  }

  window.LP_I18N = {
    getLang,
    isEn,
    setLang,
    L,
    translateText,
    applyToDom
  };
})();
