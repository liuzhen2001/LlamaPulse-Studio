(() => {
  // ================= State =================
  let appConfig = null;
  let engineStatus = { state: 'stopped' };
  let availableModels = [];
  let chats = [];
  let currentChatId = null; // null = fresh draft conversation
  let pendingImages = [];
  let pendingDocs = []; // { kind: 'file'|'project', name, text, estTokens, includedCount?, totalDiscovered?, truncated? }
  let isStreaming = false;
  let logEntries = [];
  let logFilter = 'all';
  const foldOverrides = new Map(); // code block manual fold states
  const foldMsgIds = new WeakMap();
  let foldMsgSeq = 0;
  function getMsgFoldPrefix(chatId, msg) {
    if (!msg || typeof msg !== 'object') return String(chatId || 'draft');
    if (!foldMsgIds.has(msg)) foldMsgIds.set(msg, ++foldMsgSeq);
    return `${chatId}:u${foldMsgIds.get(msg)}`;
  }

  const IFRAME_SANDBOX_CSP = `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline' 'unsafe-eval'; style-src 'unsafe-inline'; img-src data: blob:; media-src data: blob:; font-src data:; connect-src 'none'; frame-src 'none'; base-uri 'none'; form-action 'none';">`;
  function injectSandboxCsp(rawHtml) {
    const cleaned = String(rawHtml || '').replace(/<meta[^>]*http-equiv\s*=\s*["']?content-security-policy["']?[^>]*>/gi, '');
    const headMatch = /<head[^>]*>/i.exec(cleaned);
    if (headMatch) {
      const beforeHead = cleaned.slice(0, headMatch.index);
      const safePrologue = beforeHead
        .replace(/<!--[\s\S]*?-->/g, '')
        .replace(/<!doctype[^>]*>/gi, '')
        .replace(/<html[^>]*>/gi, '')
        .trim();
      if (!safePrologue) {
        return cleaned.slice(0, headMatch.index + headMatch[0].length) + IFRAME_SANDBOX_CSP + cleaned.slice(headMatch.index + headMatch[0].length);
      }
      // Content/scripts appeared before <head> — wrap whole output in a safe skeleton so CSP always executes first
      return `<!DOCTYPE html><html><head><meta charset="utf-8">${IFRAME_SANDBOX_CSP}</head><body>${cleaned}</body></html>`;
    }
    return `<!DOCTYPE html><html><head><meta charset="utf-8">${IFRAME_SANDBOX_CSP}</head><body>${cleaned}</body></html>`;
  }
  const speedHistory = [];
  const gpuHistory = [];

  const $ = (id) => document.getElementById(id);
  const L = (zh, en) => (window.LP_I18N && window.LP_I18N.isEn()) ? en : zh;
  const isEnLang = () => Boolean(window.LP_I18N && window.LP_I18N.isEn());

  // ================= Helpers =================
  function escapeHtml(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function safeHttpUrl(raw) {
    try {
      const s = String(raw || '').trim();
      if (!s) return '';
      const u = new URL(s);
      if (u.protocol === 'http:' || u.protocol === 'https:') return u.href;
    } catch {}
    return '';
  }

  function safeImageDataUrl(raw) {
    const s = String(raw || '').trim();
    if (/^data:image\/(png|jpe?g|gif|webp|bmp);base64,[A-Za-z0-9+/=\s]+$/i.test(s)) {
      return escapeHtml(s);
    }
    return '';
  }

  function b64Encode(str) {
    return btoa(unescape(encodeURIComponent(str)));
  }

  function b64Decode(b64) {
    return decodeURIComponent(escape(atob(b64)));
  }

  function fmtK(n) {
    n = Number(n) || 0;
    if (n >= 1000) return (n / 1000).toFixed(1) + 'K';
    return String(n);
  }

  function basenameNoExt(p) {
    if (!p) return '';
    const name = String(p).split(/[\\/]/).pop();
    return name.replace(/-00001-of-\d{5}\.gguf$/i, '').replace(/\.gguf$/i, '');
  }

  // Extract clean primary name & quant tag (e.g. "Qwen4-35B-A3B-UD-IQ4_XS" -> { shortName: "Qwen4-35B-A3B", quant: "UD-IQ4_XS" })
  function parseModelName(raw) {
    const base = basenameNoExt(raw);
    if (!base) return { shortName: '选择模型', quant: '' };
    const quantRegex = /[-_]((UD[-_])?(IQ\d[_A-Z0-9]*|Q\d[_A-Z0-9]*|BF16|FP16|F16|F32|FP8|INT[48]|MXFP4|NVFP4))([-_]GGUF)?$/i;
    const m = base.match(quantRegex);
    if (m && m.index > 0) {
      return {
        shortName: base.slice(0, m.index).replace(/[-_]+$/, ''),
        quant: m[1].toUpperCase()
      };
    }
    return { shortName: base.replace(/[-_]GGUF$/i, ''), quant: '' };
  }

  async function postJson(url, body) {
    const r = await fetch(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body || {})
    });
    return r.json().catch(() => ({}));
  }

  // ================= Markdown Renderer (with collapsible code & clickable citations) =================
  function renderMarkdown(md, foldKeyPrefix = '', streaming = false, searchResults = null) {
    if (!md) return '';
    const codeBlocks = [];

    let text = String(md).replace(/```([^\n`]*)\r?\n([\s\S]*?)```/g, (_, lang, code) => {
      const idx = codeBlocks.length;
      codeBlocks.push({ lang: (lang || '').trim() || 'code', code: code.replace(/\n$/, ''), closed: true });
      return `\n@@CODEBLOCK_${idx}@@\n`;
    });

    // Raw unfenced <svg>...</svg>
    text = text.replace(/(<svg[\s\S]*?<\/svg>)/gi, (svgRaw) => {
      const idx = codeBlocks.length;
      codeBlocks.push({ lang: 'svg', code: svgRaw, closed: true });
      return `\n@@CODEBLOCK_${idx}@@\n`;
    });

    // Unclosed fence while streaming
    const openFenceIdx = text.indexOf('```');
    if (openFenceIdx !== -1) {
      const rest = text.slice(openFenceIdx + 3);
      const nl = rest.indexOf('\n');
      const lang = nl !== -1 ? rest.slice(0, nl).trim() : '';
      const code = nl !== -1 ? rest.slice(nl + 1) : '';
      const idx = codeBlocks.length;
      codeBlocks.push({ lang: lang || 'code', code, closed: false });
      text = text.slice(0, openFenceIdx) + `\n@@CODEBLOCK_${idx}@@\n`;
    }

    text = escapeHtml(text);
    text = text.replace(/`([^`\n]+)`/g, '<code class="inline-code">$1</code>');
    // Standard Markdown links [label](https://...)
    text = text.replace(/\[([^\]]+)\]\((https?:\/\/[^\s)]+)\)/g, (full, label, url) => {
      const safe = safeHttpUrl(url);
      if (!safe) return full;
      return `<a class="md-link" href="${escapeHtml(safe)}" target="_blank" rel="noopener noreferrer">${label}</a>`;
    });
    // Clickable inline search citations: [来源 1], [来源1, 2], 【来源 3】, [1], [1][2]
    if (Array.isArray(searchResults) && searchResults.length > 0) {
      const makeCitePill = (num) => {
        const item = searchResults[num - 1];
        if (!item || !item.url) return null;
        const safeUrl = safeHttpUrl(item.url);
        if (!safeUrl) return null;
        let host = '';
        let shortPath = '';
        try {
          const u = new URL(safeUrl);
          host = u.hostname.replace(/^www\./, '');
          shortPath = (u.pathname && u.pathname !== '/') ? u.pathname : '';
        } catch {}
        let cleanTitle = String(item.title || host || safeUrl).trim();
        const pipes = cleanTitle.split('|');
        if (pipes.length > 2 && pipes[0].trim()) {
          cleanTitle = pipes[0].trim();
        }
        const datePart = item.pubDate ? String(item.pubDate).trim().slice(0, 16) : '';
        return `<a class="cite-pill" href="${escapeHtml(safeUrl)}" target="_blank" rel="noopener noreferrer" data-tip="1" data-tip-title="${escapeHtml(cleanTitle)}" data-tip-host="${escapeHtml(host)}" data-tip-url="${escapeHtml(host + shortPath)}" data-tip-date="${escapeHtml(datePart)}">来源 ${num} ↗</a>`;
      };
      // Match [来源 1], [来源1、2], 【来源 1, 来源 2】, or [1], [1, 2]
      text = text.replace(/(?:\[|【)\s*(?:来源\s*)?(\d+(?:\s*[,，、/]\s*(?:来源\s*)?\d+)*)\s*(?:\]|】)/g, (full, numsStr) => {
        const nums = numsStr.match(/\d+/g) || [];
        const pills = nums.map((n) => makeCitePill(Number(n))).filter(Boolean);
        return pills.length > 0 ? pills.join('') : full;
      });
    }
    text = text.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
    text = text.replace(/(^|[^*])\*([^*\n]+)\*/g, '$1<em>$2</em>');

    const lines = text.split(/\r?\n/);
    const out = [];
    let inList = false;
    let listType = 'ul';
    const closeList = () => {
      if (inList) { out.push(`</${listType}>`); inList = false; }
    };

    for (let i = 0; i < lines.length; i++) {
      const line = lines[i];
      const t = line.trim();
      if (/^@@CODEBLOCK_\d+@@$/.test(t)) { closeList(); out.push(t); continue; }
      if (!t) { closeList(); continue; }

      // GFM Pipe Table detection
      if (t.startsWith('|') && t.endsWith('|') && i + 1 < lines.length && /^\|[\s:|-]+\|$/.test(lines[i + 1].trim())) {
        closeList();
        const parseCells = (rowStr) => rowStr.trim().replace(/^\||\|$/g, '').split('|').map(c => c.trim());
        const headers = parseCells(t);
        i += 2; // skip header & separator
        const bodyRows = [];
        while (i < lines.length && lines[i].trim().startsWith('|') && lines[i].trim().endsWith('|')) {
          bodyRows.push(parseCells(lines[i]));
          i++;
        }
        i--; // step back one for outer loop increment
        const thHtml = headers.map(h => `<th>${h}</th>`).join('');
        const tbHtml = bodyRows.map(r => `<tr>${r.map(c => `<td>${c}</td>`).join('')}</tr>`).join('');
        out.push(`<table><thead><tr>${thHtml}</tr></thead><tbody>${tbHtml}</tbody></table>`);
        continue;
      }

      if (t.startsWith('#### ')) { closeList(); out.push(`<h4>${t.slice(5)}</h4>`); continue; }
      if (t.startsWith('### ')) { closeList(); out.push(`<h3>${t.slice(4)}</h3>`); continue; }
      if (t.startsWith('## ')) { closeList(); out.push(`<h2>${t.slice(3)}</h2>`); continue; }
      if (t.startsWith('# ')) { closeList(); out.push(`<h1>${t.slice(2)}</h1>`); continue; }
      if (t.startsWith('&gt; ')) { closeList(); out.push(`<blockquote>${t.slice(5)}</blockquote>`); continue; }
      const ul = t.match(/^[-*]\s+(.+)/);
      if (ul) {
        if (!inList || listType !== 'ul') { closeList(); out.push('<ul>'); inList = true; listType = 'ul'; }
        out.push(`<li>${ul[1]}</li>`);
        continue;
      }
      const ol = t.match(/^\d+\.\s+(.+)/);
      if (ol) {
        if (!inList || listType !== 'ol') { closeList(); out.push('<ol>'); inList = true; listType = 'ol'; }
        out.push(`<li>${ol[1]}</li>`);
        continue;
      }
      closeList();
      out.push(`<p>${line}</p>`);
    }
    closeList();

    let html = out.join('\n');
    const threshold = Number(appConfig?.autoCollapseCodeLines ?? 18);

    html = html.replace(/@@CODEBLOCK_(\d+)@@/g, (_, idxStr) => {
      const idx = Number(idxStr);
      const blk = codeBlocks[idx];
      const lineCount = blk.code ? blk.code.split('\n').length : 0;
      const langLow = (blk.lang || '').toLowerCase();
      const svgMatch = blk.code.match(/<svg[\s\S]*?<\/svg>/i);
      const isHtml = langLow === 'html' || /<!doctype html|<canvas/i.test(blk.code);
      const isVisual = Boolean(svgMatch) || isHtml;

      let previewHtml = '';
      if (blk.closed && isVisual) {
        if (streaming) {
          previewHtml = `<div class="visual-preview-card"><div class="visual-preview-bar"><span>${svgMatch ? '🎨 SVG 预览' : '🕹️ HTML 预览'} · 生成完成后自动渲染</span></div></div>`;
        } else if (svgMatch) {
          let svgStr = svgMatch[0];
          if (!/xmlns=/i.test(svgStr)) {
            svgStr = svgStr.replace(/<svg/i, '<svg xmlns="http://www.w3.org/2000/svg"');
          }
          const svgB64 = b64Encode(svgStr);
          const wrapper = `<!DOCTYPE html><html><head><meta charset="utf-8">${IFRAME_SANDBOX_CSP}<style>html,body{margin:0;padding:0;width:100%;height:100%;display:flex;align-items:center;justify-content:center;background:transparent;overflow:hidden;}svg{max-width:100%;max-height:100%;width:auto;height:auto;border-radius:6px;}</style></head><body>${svgStr}</body></html>`;
          previewHtml = `<div class="visual-preview-card">
            <div class="visual-preview-bar">
              <span>🎨 SVG 矢量图 / 动画实时预览</span>
              <button class="btn-copy-code btn-dl-svg" data-svg="${svgB64}">⬇ 下载 SVG</button>
            </div>
            <div class="visual-preview-stage">
              <iframe class="svg-render-frame" sandbox="allow-scripts" data-srcdoc="${b64Encode(wrapper)}"></iframe>
            </div>
          </div>`;
        } else {
          previewHtml = `<div class="visual-preview-card">
            <div class="visual-preview-bar">
              <span>🕹️ HTML 可交互应用 / 画布</span>
              <button class="btn-copy-code btn-run-html" data-html="${b64Encode(blk.code)}">▶ 在气泡内运行预览</button>
            </div>
            <div class="html-stage-holder hidden"></div>
          </div>`;
        }
      }

      const foldKey = `${foldKeyPrefix}#${idx}:${langLow || 'txt'}`;
      let collapsed = false;
      if (threshold === 1) collapsed = true;
      else if (threshold > 1 && lineCount > threshold) collapsed = true;
      if (threshold !== 0 && isVisual && blk.closed) collapsed = true; // source hidden when preview exists
      if (foldOverrides.has(foldKey)) collapsed = foldOverrides.get(foldKey);

      const totalLines = Math.max(1, lineCount);
      const lineNums = [];
      for (let ln = 1; ln <= totalLines; ln++) lineNums.push(ln);

      return `${previewHtml}<div class="code-block-wrap ${collapsed ? 'collapsed' : ''}" data-fold-key="${escapeHtml(foldKey)}">
        <div class="code-block-bar" title="${L('点击展开或收起代码', 'Click to expand or collapse code')}">
          <div class="code-bar-left">
            <span class="code-chevron">▾</span>
            <span class="code-lang-tag">${escapeHtml(blk.lang)}</span>
            <span class="code-lines-badge">${lineCount} ${L('行', 'lines')}${blk.closed ? '' : (streaming ? L(' · 生成中…', ' · streaming…') : L(' · 未闭合', ' · open'))}</span>
          </div>
          <button class="btn-copy-code" data-code="${b64Encode(blk.code)}">${L('复制代码', 'Copy')}</button>
        </div>
        <div class="code-body">
          <div class="code-gutter" aria-hidden="true">${lineNums.join('\n')}</div>
          <pre><code>${escapeHtml(blk.code)}</code></pre>
        </div>
        <div class="code-expand-fade">
          <span class="code-expand-pill">${L(`▾ 展开全部代码 (共 ${lineCount} 行)`, `▾ Expand all (${lineCount} lines)`)}</span>
        </div>
      </div>`;
    });

    return html;
  }

  function extractStreamingTrailingCode(md) {
    let closedCount = 0;
    const stripped = String(md || '').replace(/```([^\n`]*)\r?\n([\s\S]*?)```/g, () => {
      closedCount++;
      return `\n@@CB_${closedCount}@@\n`;
    });
    const openIdx = stripped.indexOf('```');
    if (openIdx === -1) return null;
    const rest = stripped.slice(openIdx + 3);
    const nl = rest.indexOf('\n');
    if (nl === -1) return null;
    const lang = rest.slice(0, nl).trim() || 'code';
    const code = rest.slice(nl + 1);
    return {
      prefixSig: `${closedCount}|${openIdx}|${lang}`,
      code
    };
  }

  function setMarkdownContent(el, md, foldKeyPrefix, streaming = false, searchResults = null) {
    const trail = streaming ? extractStreamingTrailingCode(md) : null;
    const trailSig = trail ? `${foldKeyPrefix}|${trail.prefixSig}` : '';

    // Fast in-place patch while streaming inside an unclosed code block:
    // avoids destroying DOM nodes every 60ms so hover pills & scroll never flicker!
    if (trail && el.dataset.streamTrailSig === trailSig) {
      const wraps = el.querySelectorAll('.code-block-wrap');
      const wrap = wraps.length ? wraps[wraps.length - 1] : null;
      if (wrap) {
        const lineCount = trail.code ? trail.code.split('\n').length : 0;
        const body = wrap.querySelector('.code-body');
        const wasExpanded = !wrap.classList.contains('collapsed');
        const atBottom = body && wasExpanded
          ? (body.scrollHeight - body.scrollTop - body.clientHeight < 36)
          : false;

        const badge = wrap.querySelector('.code-lines-badge');
        if (badge) badge.textContent = L(`${lineCount} 行 · 生成中…`, `${lineCount} lines · streaming…`);
        const pill = wrap.querySelector('.code-expand-pill');
        if (pill) pill.textContent = L(`▾ 展开全部代码 (共 ${lineCount} 行)`, `▾ Expand all (${lineCount} lines)`);
        const copyBtn = wrap.querySelector('.btn-copy-code');
        if (copyBtn) copyBtn.dataset.code = b64Encode(trail.code);
        const codeEl = wrap.querySelector('pre code');
        if (codeEl) codeEl.textContent = trail.code;

        const prevLines = Number(wrap.dataset.lineCount || 0);
        const totalLines = Math.max(1, lineCount);
        if (totalLines !== prevLines) {
          const gutter = wrap.querySelector('.code-gutter');
          if (gutter) {
            const nums = [];
            for (let ln = 1; ln <= totalLines; ln++) nums.push(ln);
            gutter.textContent = nums.join('\n');
          }
          wrap.dataset.lineCount = String(totalLines);
        }

        const threshold = Number(appConfig?.autoCollapseCodeLines ?? 18);
        const fKey = wrap.dataset.foldKey;
        if (!foldOverrides.has(fKey) && threshold > 1 && lineCount > threshold) {
          wrap.classList.add('collapsed');
        }
        if (body && !wrap.classList.contains('collapsed') && atBottom) {
          body.scrollTop = body.scrollHeight;
        }
        return;
      }
    }

    const scrollSnapshots = new Map();
    el.querySelectorAll('.code-block-wrap:not(.collapsed)').forEach((wrap) => {
      const key = wrap.dataset.foldKey;
      const body = wrap.querySelector('.code-body');
      if (key && body) {
        const atBottom = body.scrollHeight - body.scrollTop - body.clientHeight < 36;
        scrollSnapshots.set(key, { scrollTop: body.scrollTop, atBottom });
      }
    });

    el.innerHTML = renderMarkdown(md, foldKeyPrefix, streaming, searchResults);
    el.dataset.streamTrailSig = trailSig;
    if (scrollSnapshots.size > 0) {
      el.querySelectorAll('.code-block-wrap:not(.collapsed)').forEach((wrap) => {
        const snap = scrollSnapshots.get(wrap.dataset.foldKey);
        const body = wrap.querySelector('.code-body');
        if (snap && body) {
          body.scrollTop = (streaming && snap.atBottom) ? body.scrollHeight : snap.scrollTop;
        }
      });
    }
    el.querySelectorAll('iframe.svg-render-frame[data-srcdoc]').forEach((frame) => {
      try {
        frame.srcdoc = b64Decode(frame.dataset.srcdoc);
        frame.removeAttribute('data-srcdoc');
      } catch {}
    });
  }

  // Trigger code fold/copy on mousedown so 60ms streaming innerHTML updates cannot swallow clicks
  document.addEventListener('mousedown', (e) => {
    if (e.button !== 0) return;
    const copyBtn = e.target.closest('.btn-copy-code');
    if (copyBtn && copyBtn.dataset.code !== undefined) {
      e.preventDefault();
      try {
        navigator.clipboard.writeText(b64Decode(copyBtn.dataset.code));
        const old = copyBtn.textContent;
        copyBtn.textContent = L('✓ 已复制', '✓ Copied');
        setTimeout(() => (copyBtn.textContent = old), 1300);
      } catch {}
      return;
    }

    const codeTrigger = e.target.closest('.code-block-bar') || e.target.closest('.code-expand-fade');
    if (codeTrigger) {
      e.preventDefault();
      const wrap = codeTrigger.closest('.code-block-wrap');
      if (!wrap) return;
      wrap.classList.toggle('collapsed');
      foldOverrides.set(wrap.dataset.foldKey, wrap.classList.contains('collapsed'));
    }
  });

  // ================= Global click delegation =================
  document.addEventListener('click', (e) => {
    const dlSvg = e.target.closest('.btn-dl-svg');
    if (dlSvg) {
      try {
        const blob = new Blob([b64Decode(dlSvg.dataset.svg)], { type: 'image/svg+xml;charset=utf-8' });
        const a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = `llamapulse-${Date.now()}.svg`;
        a.click();
      } catch {}
      return;
    }

    const runHtml = e.target.closest('.btn-run-html');
    if (runHtml) {
      const holder = runHtml.closest('.visual-preview-card').querySelector('.html-stage-holder');
      if (holder.classList.contains('hidden')) {
        const iframe = document.createElement('iframe');
        iframe.className = 'html-preview-frame';
        iframe.setAttribute('sandbox', 'allow-scripts');
        iframe.srcdoc = injectSandboxCsp(b64Decode(runHtml.dataset.html));
        holder.innerHTML = '';
        holder.appendChild(iframe);
        holder.classList.remove('hidden');
        runHtml.textContent = '■ 关闭预览';
      } else {
        holder.innerHTML = '';
        holder.classList.add('hidden');
        runHtml.textContent = '▶ 在气泡内运行预览';
      }
      return;
    }

    if (e.target.tagName === 'IMG' && e.target.closest('.msg-images')) {
      $('lightboxImg').src = e.target.src;
      $('lightbox').classList.remove('hidden');
    }
  });

  $('lightbox').addEventListener('click', () => $('lightbox').classList.add('hidden'));

  // ================= Sparklines =================
  function drawSparkline(canvasId, series1, color1, series2, color2, maxOverride = null) {
    const canvas = $(canvasId);
    if (!canvas) return;
    const ctx = canvas.getContext('2d');
    const w = canvas.width;
    const h = canvas.height;
    ctx.clearRect(0, 0, w, h);
    ctx.strokeStyle = 'rgba(148,163,184,0.1)';
    ctx.lineWidth = 1;
    for (let g = 1; g <= 3; g++) {
      const y = (h / 4) * g;
      ctx.beginPath(); ctx.moveTo(0, y); ctx.lineTo(w, y); ctx.stroke();
    }
    const all = [...series1, ...(series2 || [])].filter((v) => typeof v === 'number');
    if (!all.length) return;
    const maxV = maxOverride || Math.max(20, ...all) * 1.15;
    const plot = (arr, stroke, fill) => {
      if (!arr || !arr.length) return;
      const pts = arr.slice(-28);
      const stepX = pts.length > 1 ? (w - 12) / (pts.length - 1) : 0;
      ctx.beginPath();
      pts.forEach((v, i) => {
        const x = 6 + i * stepX;
        const y = h - 7 - Math.min(1, Math.max(0, v / maxV)) * (h - 14);
        i === 0 ? ctx.moveTo(x, y) : ctx.lineTo(x, y);
      });
      ctx.strokeStyle = stroke;
      ctx.lineWidth = 1.8;
      ctx.stroke();
      if (fill && pts.length > 1) {
        ctx.lineTo(6 + (pts.length - 1) * stepX, h - 3);
        ctx.lineTo(6, h - 3);
        ctx.closePath();
        ctx.fillStyle = fill;
        ctx.fill();
      }
    };
    if (series2) plot(series2, color2, null);
    plot(series1, color1, color1.replace('rgb(', 'rgba(').replace(')', ', 0.12)'));
  }

  // ================= Engine & Hardware UI =================
  function selectedModelIsLoaded() {
    return (
      engineStatus.state === 'running' &&
      engineStatus.loadedModelPath &&
      appConfig?.modelPath &&
      engineStatus.loadedModelPath.toLowerCase() === appConfig.modelPath.toLowerCase()
    );
  }

  function updateModelDot() {
    const dot = $('composerModelDot');
    if (engineStatus.state === 'loading') dot.dataset.loaded = 'loading';
    else dot.dataset.loaded = selectedModelIsLoaded() ? 'true' : 'false';
  }

  function updateEngineUI(eng) {
    if (!eng) return;
    engineStatus = eng;
    const pill = $('enginePill');
    pill.dataset.state = eng.state;
    const loadedName = parseModelName(eng.loadedModelPath || eng.modelAlias).shortName;

    let text = L('待命 · 未加载模型', 'Idle · No model loaded');
    if (eng.llamaInstalled === false && eng.state === 'stopped') {
      text = L('未检测到引擎 · 点击配置', 'Engine missing · Configure');
    } else if (eng.state === 'running') text = L(`运行中 · ${loadedName || eng.modelAlias}`, `Running · ${loadedName || eng.modelAlias}`);
    else if (eng.state === 'loading') text = L(`正在加载 ${eng.modelAlias} · ${eng.loadElapsedSec || 0}s`, `Loading ${eng.modelAlias} · ${eng.loadElapsedSec || 0}s`);
    else if (eng.state === 'sleeping') text = L('已休眠 · 0 显存占用', 'Sleeping · 0 VRAM');
    else if (eng.state === 'error') text = L(`引擎异常: ${eng.error || '未知错误'}`, `Engine error: ${eng.error || 'Unknown error'}`);
    $('engineStatusText').textContent = text;

    const missingCard = $('engineMissingBanner');
    if (missingCard) {
      const showMissing = eng.llamaInstalled === false;
      missingCard.classList.toggle('hidden', !showMissing);
      if (showMissing && $('heroMissingDirDesc')) {
        const curDir = eng.llamaDir || appConfig?.llamaDir || L('默认目录', 'default directory');
        $('heroMissingDirDesc').textContent = L(
          `未在「${curDir}」找到 llama-server.exe。你可以点击下方按钮一键在线下载官方 Windows 构建版，或在设置中选择已有目录。`,
          `llama-server.exe was not found in "${curDir}". Click below to download the official Windows build or select an existing folder in Settings.`
        );
      }
      if (showMissing && $('btnQuickDownloadEngine') && !$('btnQuickDownloadEngine').disabled) {
        const rec = getRecommendedEngineBackend();
        const qLbl = $('btnQuickDownloadEngine').querySelector('.btn-lbl') || $('btnQuickDownloadEngine');
        qLbl.textContent = rec === 'cuda13'
          ? L('一键下载 llama-server.exe (CUDA 13)', 'Download llama-server.exe (CUDA 13)')
          : L('一键下载 llama-server.exe (Vulkan)', 'Download llama-server.exe (Vulkan)');
      }
    }

    $('btnSleepEngine').classList.toggle('hidden', !(eng.state === 'running' || eng.state === 'loading'));
    const canClickLoad = eng.llamaInstalled === false
      ? eng.state !== 'loading'
      : (Boolean(appConfig?.modelPath || eng.modelPath) && eng.state !== 'loading' && (eng.state !== 'running' || !selectedModelIsLoaded()));
    pill.classList.toggle('is-clickable', canClickLoad);
    if (eng.llamaInstalled === false) {
      pill.title = L('未检测到 llama-server.exe，点击打开设置配置或下载引擎', 'llama-server.exe not found — click to open Settings');
    } else if (eng.state === 'running' && !selectedModelIsLoaded()) {
      pill.title = L('点击立即切换加载当前所选模型', 'Click to switch and load the selected model');
    } else if (canClickLoad) {
      pill.title = L('点击立即加载当前所选模型到显存', 'Click to load the selected model into VRAM now');
    } else if (eng.state === 'loading') {
      pill.title = L('正在加载模型到显存...', 'Loading model into VRAM...');
    } else {
      pill.title = L('模型已加载就绪', 'Model loaded and ready');
    }
    $('btnCopyApi').textContent = `API: 127.0.0.1:${eng.llamaPort || 8088}/v1`;
    $('infoLoadedModel').textContent = eng.state === 'running' ? (loadedName || eng.modelAlias) : L('无 (0 显存)', 'None (0 VRAM)');
    if ($('sidebarDirHint')) $('sidebarDirHint').textContent = eng.modelsRoot || appConfig?.modelsRoot || '';

    if (Number(eng.idleSleepMinutes) > 0 && eng.state === 'running') {
      const remain = Math.max(0, Number(eng.idleSleepMinutes) * 60 - (eng.idleSec || 0));
      const mm = Math.floor(remain / 60);
      const ss = String(remain % 60).padStart(2, '0');
      $('infoIdleTimer').textContent = L(`${mm}分${ss}秒后自动释放`, `Unloads in ${mm}m ${ss}s`);
    } else if (Number(eng.idleSleepMinutes) > 0) {
      $('infoIdleTimer').textContent = L(`闲置 ${eng.idleSleepMinutes} 分钟自动释放`, `Unload after ${eng.idleSleepMinutes} min idle`);
    } else {
      $('infoIdleTimer').textContent = L('已关闭自动休眠', 'Auto-sleep disabled');
    }

    if (!isStreaming) {
      const hero = $('heroSubHint');
      if (eng.state === 'running') {
        hero.textContent = selectedModelIsLoaded()
          ? L(`${loadedName} 已就绪，可直接开始对话`, `${loadedName} is ready — start chatting`)
          : L(`已选择新模型，发送消息时将自动切换加载`, `New model selected — it will load when you send a message`);
      } else if (eng.state === 'loading') {
        hero.textContent = L(`正在加载 ${eng.modelAlias} 到 GPU 显存...`, `Loading ${eng.modelAlias} into GPU VRAM...`);
      } else {
        hero.textContent = L('当前处于零显存待命状态 · 在下方选择模型并发送第一条消息即可自动加载', 'Standby with zero VRAM used · Select a model below and send a message to load it');
      }
    }
    updateModelDot();
  }

  let latestHardware = null;

  function computeDynamicThinkingBudgets(ctxSize, maxTokens) {
    const ctx = Math.max(4096, Number(ctxSize || 65536));
    const maxOut = Math.max(1024, Number(maxTokens || 16384));
    const effectivePool = Math.min(maxOut, Math.floor(ctx * 0.45));
    const answerReserve = Math.max(512, Math.min(2048, Math.round(maxOut * 0.25)));
    const maxAllowed = Math.max(512, maxOut - answerReserve);

    const curve = (bMin, bMax, k) => {
      const raw = bMin + (bMax - bMin) * (effectivePool / (effectivePool + k));
      const snapped = Math.round(raw / 256) * 256;
      return Math.min(maxAllowed, Math.max(256, snapped));
    };

    return {
      off: 0,
      low: curve(512, 2048, 12000),
      medium: curve(1536, 6144, 16000),
      high: curve(3072, 14336, 24000)
    };
  }

  function updateDynamicThinkingLabels(ctxOverride = null, maxTokOverride = null) {
    const ctx = ctxOverride ?? (appConfig?.ctxSize || 65536);
    const maxOut = maxTokOverride ?? (appConfig?.sampling?.maxTokens || 16384);
    const b = computeDynamicThinkingBudgets(ctx, maxOut);
    if ($('optBudgetLow')) $('optBudgetLow').textContent = fmtK(b.low);
    if ($('optBudgetMedium')) $('optBudgetMedium').textContent = fmtK(b.medium);
    if ($('optBudgetHigh')) $('optBudgetHigh').textContent = fmtK(b.high);
    if ($('dynamicBudgetPreview')) {
      $('dynamicBudgetPreview').textContent = L(
        `快速 ${fmtK(b.low)} · 标准 ${fmtK(b.medium)} · 深度 ${fmtK(b.high)}（随单次输出与上下文非线性收敛）`,
        `Fast ${fmtK(b.low)} · Std ${fmtK(b.medium)} · Deep ${fmtK(b.high)} (scales nonlinearly with context)`
      );
    }
  }

  function updateHardwareUI(hw) {
    if (!hw) return;
    latestHardware = hw;
    const gpuShort = hw.gpuShortName || 'GPU';
    const gpuFull = hw.gpuName || gpuShort;
    const pwrLimit = hw.powerLimitW || 0;

    $('gpuShortLabel').textContent = 'GPU';
    $('gpuChartTitle').textContent = L('GPU 显存与功耗实时监控', 'GPU VRAM & Power Monitor');
    $('gpuPowerLegend').innerHTML = pwrLimit > 0
      ? `<i class="dot dot-amber"></i>${L(`功耗 (% of ${escapeHtml(String(Number(pwrLimit) || 0))}W)`, `Power (% of ${escapeHtml(String(Number(pwrLimit) || 0))}W)`)}`
      : `<i class="dot dot-amber"></i>${L('功耗 (%)', 'Power (%)')}`;
    if ($('vramChip')) $('vramChip').title = L(`${gpuFull}\n专用显存实时占用`, `${gpuFull}\nDedicated VRAM usage`);
    if ($('gpuCoreChip')) $('gpuCoreChip').title = L(`${gpuFull}\n核心温度 / 实时功耗 / 利用率`, `${gpuFull}\nTemp / Power / Utilization`);
    if ($('gpuChartTitle')) $('gpuChartTitle').title = L(`当前显卡型号：${gpuFull}`, `GPU: ${gpuFull}`);

    const vTotG = hw.vramTotalMiB > 0 ? (hw.vramTotalMiB / 1024).toFixed(1) : '--';
    const vUsedG = hw.vramTotalMiB > 0 ? (hw.vramUsedMiB / 1024).toFixed(1) : '--';
    const vPct = hw.vramTotalMiB > 0 ? Math.min(100, Math.round((hw.vramUsedMiB / hw.vramTotalMiB) * 100)) : 0;
    $('vramText').textContent = `${vUsedG} / ${vTotG}G`;
    $('vramBar').style.width = `${vPct}%`;
    $('vramBar').classList.toggle('fill-danger', vPct >= 97);

    $('gpuCoreText').textContent = `${hw.gpuTemp}°C · ${hw.powerDrawW}W`;
    $('gpuUtilBar').style.width = `${Math.min(100, hw.gpuUtil)}%`;
    $('latestPowerBadge').textContent = `${hw.gpuUtil}% · ${hw.powerDrawW} W`;

    const rPct = Math.min(100, Math.round((hw.ramUsedGB / Math.max(1, hw.ramTotalGB)) * 100));
    $('ramText').textContent = `${hw.ramUsedGB} / ${hw.ramTotalGB}G`;
    $('ramBar').style.width = `${rPct}%`;

    const slot0 = hw.slots?.[0];
    const nPast = slot0?.nPast || 0;
    const nCtx = slot0?.nCtx || appConfig?.ctxSize || 65536;
    const kvPct = Math.min(100, Math.round((nPast / Math.max(1, nCtx)) * 1000) / 10);
    $('kvSlotText').textContent = `${fmtK(nPast)} / ${Math.round(nCtx / 1024)}K`;
    $('kvSlotBar').style.width = `${nPast > 0 ? Math.max(3, kvPct) : 0}%`;
    $('infoSlotPast').textContent = `${nPast.toLocaleString()} tokens (${kvPct}%)`;
    $('slotStateBadge').textContent = slot0 ? (slot0.isProcessing ? '推理计算中' : '待命就绪') : '未加载';

    const pwrPct = pwrLimit > 0 ? Math.min(100, Math.round((hw.powerDrawW / pwrLimit) * 100)) : 0;
    gpuHistory.push({ v: vPct, p: pwrPct });
    if (gpuHistory.length > 40) gpuHistory.shift();
    drawSparkline('gpuChart', gpuHistory.map((x) => x.v), 'rgb(129, 140, 248)', gpuHistory.map((x) => x.p), 'rgb(251, 191, 36)', 100);
  }

  // ================= Quota (context remaining) =================
  function estimateTextTokens(str) {
    if (!str) return 0;
    return Math.ceil(String(str).length / 2.2);
  }

  function hasValidCompaction(chat) {
    const comp = chat?.compaction;
    return Boolean(comp && comp.summary && Number(comp.upToIndex) > 0 && Number(comp.upToIndex) < (chat.messages?.length || 0));
  }

  function clearCompactionIfInvalid(chat) {
    if (!chat?.compaction) return;
    if ((chat.messages?.length || 0) <= Number(chat.compaction.upToIndex || 0)) {
      delete chat.compaction;
    }
  }

  function computeChatQuota(chat) {
    const limit = Number(appConfig?.ctxSize || 65536);
    let used = 0;
    let sessionOut = 0;
    let rounds = 0;
    if (chat) {
      for (const m of chat.messages) {
        if (m.role === 'assistant') {
          if (m.telemetry) {
            rounds++;
            sessionOut += m.telemetry.completionTokens || 0;
          } else if (m._liveQuota) {
            rounds++;
            sessionOut += m._liveQuota.completionTokens || 0;
          }
        }
      }
      const lastWithData = [...chat.messages].reverse().find((m) => m.role === 'assistant' && (m._liveQuota || m.telemetry));
      const compTs = hasValidCompaction(chat) ? Number(chat.compaction.compactedAt || 0) : 0;
      const lastTs = lastWithData && !lastWithData._liveQuota ? Number(lastWithData.telemetry?.completedAt || lastWithData.ts || 0) : 0;

      if (hasValidCompaction(chat) && !lastWithData?._liveQuota && compTs >= lastTs) {
        const tailMsgs = chat.messages.slice(Number(chat.compaction.upToIndex));
        let tailEst = 0;
        for (const tm of tailMsgs) {
          tailEst += estimateTextTokens(tm.text || '');
          if (tm.docs?.length) tm.docs.forEach((d) => { tailEst += Number(d.estTokens || 0); });
          if (tm.images?.length) tailEst += tm.images.length * 1024;
        }
        used = Number(chat.compaction.summaryTokens || estimateTextTokens(chat.compaction.summary)) + tailEst;
      } else if (lastWithData) {
        if (lastWithData._liveQuota) {
          used = lastWithData._liveQuota.ctxUsed || 0;
        } else {
          const t = lastWithData.telemetry;
          used = t.ctxUsedTokens ?? ((t.promptTokensTotal || 0) + (t.completionTokens || 0));
        }
      }
    }
    const remain = Math.max(0, limit - used);
    const pct = Math.max(0, Math.round((remain / Math.max(1, limit)) * 1000) / 10);
    return { limit, used, remain, pct, sessionOut, rounds };
  }

  async function refreshQuotaNow() {
    const btns = [$('btnRefreshQuota'), $('btnRefreshQuotaPanel')].filter(Boolean);
    btns.forEach((b) => b.classList.add('spinning'));
    try {
      const state = await fetch('/api/state').then((r) => r.json());
      if (state.config) appConfig = state.config;
      if (state.engine) updateEngineUI(state.engine);
      if (state.hardware) updateHardwareUI(state.hardware);
      if (!isStreaming) {
        const chatsResp = await fetch('/api/chats').then((r) => r.json());
        if (Array.isArray(chatsResp.chats)) {
          chats = chatsResp.chats;
          renderChatList();
        }
      }
      updateQuotaUI();
    } catch (err) {
      console.error('refreshQuotaNow failed', err);
    } finally {
      setTimeout(() => btns.forEach((b) => b.classList.remove('spinning')), 320);
    }
  }

  function updateQuotaUI() {
    const q = computeChatQuota(getCurrentChat());
    const circ = 56.55;
    const arc = $('composerQuotaArc');
    arc.style.strokeDashoffset = String(circ * (1 - q.pct / 100));
    arc.classList.toggle('warn', q.pct < 30 && q.pct >= 10);
    arc.classList.toggle('danger', q.pct < 10);
    $('composerQuotaText').innerHTML = `<span class="quota-prefix">${L('剩余 ', 'Left ')}</span>${Number(q.pct) || 0}%`;
    const quotaTip = L(
      `剩余额度：${q.remain.toLocaleString()} tokens (${fmtK(q.remain)})\n当前已用：${q.used.toLocaleString()} / ${q.limit.toLocaleString()} tokens`,
      `Remaining: ${q.remain.toLocaleString()} tokens (${fmtK(q.remain)})\nUsed: ${q.used.toLocaleString()} / ${q.limit.toLocaleString()} tokens`
    );
    $('composerQuotaPill').setAttribute('data-tip', quotaTip);
    $('composerQuotaPill').removeAttribute('title');

    $('panelQuotaPct').textContent = L(`${q.pct}% 剩余`, `${q.pct}% left`);
    $('panelQuotaUsedBar').style.width = `${Math.min(100, 100 - q.pct)}%`;
    $('panelQuotaRemain').textContent = `${q.remain.toLocaleString()} tokens`;
    $('panelQuotaUsed').textContent = `${q.used.toLocaleString()} / ${q.limit.toLocaleString()} tokens`;
    $('panelSessionOut').textContent = L(`${q.sessionOut.toLocaleString()} tokens (${q.rounds} 轮)`, `${q.sessionOut.toLocaleString()} tokens (${q.rounds} turns)`);
  }

  // ================= Turn Inspector =================
  function resetTurnInspector() {
    ['tGenSpeed', 'tPromptSpeed', 'tTtft', 'tMtpRate'].forEach((id) => ($(id).textContent = '--'));
    $('lastTurnTimeBadge').textContent = L('等待推理', 'Waiting');
    $('tCacheRateText').textContent = '--% (0 / 0 tok)';
    $('barCacheHit').style.width = '0%';
    $('barPromptNew').style.width = '0%';
    $('tLcpText').textContent = L('前缀匹配相似度 (LCP): --', 'Prefix similarity (LCP): --');
    $('tOutTotalText').textContent = '0 tok';
    $('barThinkTok').style.width = '0%';
    $('barAnswerTok').style.width = '0%';
    $('tOutSplitText').textContent = L('思考: 0 tok · 正文: 0 tok · 图复用: --', 'Think: 0 tok · Answer: 0 tok · Reused: --');
  }

  function updateTurnInspector(t, pushHistory = false) {
    if (!t) return resetTurnInspector();
    $('latestSpeedBadge').textContent = `${t.predictedPerSec} tok/s`;
    $('lastTurnTimeBadge').textContent = L(`总耗时 ${(t.totalMs / 1000).toFixed(2)}s`, `Total ${(t.totalMs / 1000).toFixed(2)}s`);
    $('tGenSpeed').textContent = `${t.predictedPerSec} tok/s`;
    $('tPromptSpeed').textContent = `${t.promptPerSec} tok/s`;
    $('tTtft').textContent = t.ttftMs >= 1000 ? `${(t.ttftMs / 1000).toFixed(2)} s` : `${t.ttftMs} ms`;
    $('tMtpRate').textContent = t.mtpAcceptance !== null && t.mtpAcceptance !== undefined ? `${t.mtpAcceptance}% (${t.mtpMeanLen}x)` : L('未启用', 'Off');

    const totalIn = Math.max(1, (t.cacheHitTokens || 0) + (t.promptNewTokens || 0));
    const hitPct = Math.round(((t.cacheHitTokens || 0) / totalIn) * 1000) / 10;
    $('tCacheRateText').textContent = `${t.cacheHitRate ?? hitPct}% (${t.cacheHitTokens || 0} / ${t.promptTokensTotal || totalIn})`;
    $('barCacheHit').style.width = `${hitPct}%`;
    $('barPromptNew').style.width = `${Math.max(0, 100 - hitPct)}%`;
    $('tLcpText').textContent = t.lcpSimilarity !== null && t.lcpSimilarity !== undefined
      ? L(`LCP 前缀相似度 ${(t.lcpSimilarity * 100).toFixed(1)}% · 新计算 ${t.promptNewTokens} tok`, `LCP similarity ${(t.lcpSimilarity * 100).toFixed(1)}% · New ${t.promptNewTokens} tok`)
      : L(`本轮新计算输入 ${t.promptNewTokens} tok`, `Newly evaluated prompt ${t.promptNewTokens} tok`);

    const outTot = Math.max(1, t.completionTokens || 0);
    const thinkPct = Math.round(((t.reasoningTokens || 0) / outTot) * 100);
    $('tOutTotalText').textContent = `${t.completionTokens || 0} tok`;
    $('barThinkTok').style.width = `${thinkPct}%`;
    $('barAnswerTok').style.width = `${Math.max(0, 100 - thinkPct)}%`;
    $('tOutSplitText').textContent = L(
      `思考: ${t.reasoningTokens || 0} tok · 正文: ${t.answerTokens || 0} tok${t.graphsReused ? ` · 图复用: ${t.graphsReused}` : ''}`,
      `Think: ${t.reasoningTokens || 0} tok · Answer: ${t.answerTokens || 0} tok${t.graphsReused ? ` · Reused: ${t.graphsReused}` : ''}`
    );

    if (pushHistory) {
      speedHistory.push({ g: t.predictedPerSec || 0, p: t.promptPerSec || 0 });
      if (speedHistory.length > 30) speedHistory.shift();
      drawSparkline('speedChart', speedHistory.map((x) => x.g), 'rgb(52, 211, 153)', speedHistory.map((x) => x.p), 'rgb(129, 140, 248)');
    }
  }

  function buildTelemetryFooterHtml(t, canContinue = false) {
    if (!t) return '';
    const num = (v) => {
      const n = Number(v);
      return Number.isFinite(n) ? n : 0;
    };
    const ttftMs = num(t.ttftMs);
    const ttft = ttftMs >= 1000 ? `${(ttftMs / 1000).toFixed(2)}s` : `${ttftMs}ms`;
    const limit = num(t.ctxLimit) || num(appConfig?.ctxSize || 65536);
    const promptTotal = num(t.promptTokensTotal);
    const compTokens = num(t.completionTokens);
    const used = t.ctxUsedTokens !== undefined && t.ctxUsedTokens !== null ? num(t.ctxUsedTokens) : (promptTotal + compTokens);
    const remain = t.ctxRemainingTokens !== undefined && t.ctxRemainingTokens !== null ? num(t.ctxRemainingTokens) : Math.max(0, limit - used);
    const remainPct = t.ctxRemainingPct !== undefined && t.ctxRemainingPct !== null ? num(t.ctxRemainingPct) : Math.round((remain / Math.max(1, limit)) * 1000) / 10;
    const maxTokLim = num(t.maxTokensLimit) || compTokens;
    const genSpd = num(t.predictedPerSec);
    const prefSpd = num(t.promptPerSec);
    const cacheRate = num(t.cacheHitRate);
    const cacheHits = num(t.cacheHitTokens);
    const totalSec = (num(t.totalMs) / 1000).toFixed(2);
    const mtp = t.mtpAcceptance !== null && t.mtpAcceptance !== undefined
      ? `<span class="t-pill t-pill-mtp" title="${L(`MTP 投机解码接受率 (${num(t.mtpAccepted)}/${num(t.mtpGenerated)})`, `MTP acceptance rate (${num(t.mtpAccepted)}/${num(t.mtpGenerated)})`)}">MTP ${num(t.mtpAcceptance)}% · ${num(t.mtpMeanLen)}x</span>`
      : '';
    const truncWarn = t.finishReason === 'length'
      ? `<span class="t-pill t-pill-warn" title="${L(`思考+正文合计已达到单次最大输出上限 (${maxTokLim} tok) 被截断；可直接点击「继续生成」，或在设置中调大单次最大输出`, `Output reached the max token limit (${maxTokLim} tok). Click Continue or raise Max Output in Settings.`)}">${L(`⚠️ 已达单次输出上限 (${maxTokLim} tok)`, `⚠️ Output limit reached (${maxTokLim} tok)`)}</span>${canContinue ? `<button type="button" class="btn-continue-gen" title="${L('紧接上一句无缝继续生成', 'Seamlessly continue from the end of this reply')}">${L('▶ 继续生成', '▶ Continue')}</button>` : ''}`
      : '';
    return `
      ${truncWarn}
      <span class="t-pill t-pill-speed" title="${L('生成速度', 'Decode speed')}">⚡ ${genSpd} tok/s</span>
      <span class="t-pill" title="${L('预填充速度', 'Prefill speed')}">${L('预填充', 'Prefill')} ${prefSpd} tok/s</span>
      <span class="t-pill t-pill-cache" title="${L('KV 前缀缓存命中', 'KV prefix cache hit')}">${L('缓存命中', 'Cache')} ${cacheRate}% (${cacheHits}/${promptTotal})</span>
      ${mtp}
      <span class="t-pill" title="${L('输入 / 输出 Token', 'Prompt / Output tokens')}">${L('输入', 'In')} ${promptTotal} · ${L('输出', 'Out')} ${compTokens} tok</span>
      <span class="t-pill t-pill-quota" title="${L('本轮结束后上下文剩余额度', 'Remaining context quota after this turn')}">${L('剩余额度', 'Left')} ${remainPct}% (${escapeHtml(fmtK(remain))})</span>
      <span class="t-pill" title="${L('首字延迟 / 总耗时', 'TTFT / Total time')}">${L('首字', 'TTFT')} ${ttft} · ${L('总', 'Total')} ${totalSec}s</span>
    `;
  }

  // ================= Logs =================
  function logPassesFilter(e) {
    if (logFilter === 'all') return true;
    if (logFilter === 'warn') return e.level === 'warn' || e.level === 'error';
    return e.level === logFilter;
  }

  function appendLogUI(entry) {
    logEntries.push(entry);
    if (logEntries.length > 500) logEntries.shift();
    if (!logPassesFilter(entry)) return;
    const con = $('logConsole');
    const div = document.createElement('div');
    div.className = `log-line ${entry.level}`;
    div.innerHTML = `<span class="log-ts">[${escapeHtml(entry.ts)}]</span>${escapeHtml(entry.text)}`;
    const atBottom = con.scrollHeight - con.scrollTop - con.clientHeight < 60;
    con.appendChild(div);
    while (con.childNodes.length > 400) con.removeChild(con.firstChild);
    if (atBottom) con.scrollTop = con.scrollHeight;
  }

  function rerenderLogs() {
    const con = $('logConsole');
    con.innerHTML = '';
    for (const e of logEntries.filter(logPassesFilter).slice(-350)) {
      const div = document.createElement('div');
      div.className = `log-line ${e.level}`;
      div.innerHTML = `<span class="log-ts">[${escapeHtml(e.ts)}]</span>${escapeHtml(e.text)}`;
      con.appendChild(div);
    }
    con.scrollTop = con.scrollHeight;
  }

  // ================= Composer: model picker, thinking effort & web search =================
  const THINK_LABELS = {
    off: '思考 · 关',
    low: '思考 · 快速',
    medium: '思考 · 标准',
    high: '思考 · 深度'
  };

  function getCurrentThinkLevel() {
    const s = appConfig?.sampling || {};
    if (s.thinkingLevel) return s.thinkingLevel;
    return s.enableThinking === false ? 'off' : 'medium';
  }

  function getThinkLabel(lvl) {
    if (isEnLang()) {
      return ({ off: 'Think · Off', low: 'Think · Fast', medium: 'Think · Std', high: 'Think · Deep' })[lvl] || 'Think · Std';
    }
    return THINK_LABELS[lvl] || '思考 · 标准';
  }

  function applyComposerFromConfig() {
    if (!appConfig) return;
    const lvl = getCurrentThinkLevel();
    const thinkOn = lvl !== 'off';
    $('btnThinkTrigger').classList.toggle('active', thinkOn);
    $('thinkTriggerLabel').textContent = getThinkLabel(lvl);
    document.querySelectorAll('.ag-think-option').forEach((opt) => {
      const sel = opt.dataset.level === lvl;
      opt.classList.toggle('selected', sel);
      opt.querySelector('.ag-opt-check').textContent = sel ? '✓' : '';
    });

    const webOn = Boolean(appConfig.enableWebSearch);
    $('btnToggleWeb').classList.toggle('active', webOn);
    $('btnToggleWeb').querySelector('span').textContent = L('联网', 'Web');
    $('btnToggleWeb').setAttribute('data-tip', webOn
      ? L('实时联网：已开启（提问时自动检索网页 · 点击关闭）', 'Web search: ON (auto-searches the web · click to disable)')
      : L('实时联网：已关闭（点击开启）', 'Web search: OFF (click to enable)'));
    $('btnToggleWeb').removeAttribute('title');

    if ($('sidebarDirHint')) $('sidebarDirHint').textContent = appConfig.modelsRoot || '';
    const useShiftSend = (appConfig.sendShortcut || 'enter') === 'shift_enter';
    $('chatInput').placeholder = useShiftSend
      ? L('输入消息，Enter 换行 / Shift+Enter 发送（支持 Ctrl+V 粘贴截图）...', 'Message... Enter for newline / Shift+Enter to send (Ctrl+V for images)')
      : L('输入消息，Enter 发送 / Shift+Enter 换行（支持 Ctrl+V 粘贴截图）...', 'Message... Enter to send / Shift+Enter for newline (Ctrl+V for images)');
    $('btnSend').title = useShiftSend ? L('发送 (Shift+Enter)', 'Send (Shift+Enter)') : L('发送 (Enter)', 'Send (Enter)');
    updateDynamicThinkingLabels();
    updateQuotaUI();
  }

  function updateComposerModelLabel() {
    const labelEl = $('composerModelLabel');
    if (!availableModels.length) {
      labelEl.textContent = L('选择模型', 'Select Model');
      return;
    }
    const active = availableModels.find((m) => appConfig && m.path.toLowerCase() === (appConfig.modelPath || '').toLowerCase()) || availableModels[0];
    const parsed = parseModelName(active.name);
    // Check if multiple models share the same shortName; if so, append quant subtly
    const sameShortCount = availableModels.filter((m) => parseModelName(m.name).shortName === parsed.shortName).length;
    labelEl.textContent = (sameShortCount > 1 && parsed.quant)
      ? `${parsed.shortName} (${parsed.quant})`
      : parsed.shortName;
  }

  function closeModelPopover() {
    $('modelPopover').classList.add('hidden');
    $('modelDropdown').classList.remove('open');
  }

  function populateModels(models) {
    availableModels = models || [];
    if ($('mhLocalCountBadge')) $('mhLocalCountBadge').textContent = String(availableModels.length);
    const listEl = $('modelPopoverList');
    listEl.innerHTML = '';

    if (!availableModels.length) {
      listEl.innerHTML = `<div style="padding:12px 10px;color:var(--text-muted);font-size:12px;text-align:center;">${L('当前目录未找到 .gguf 模型', 'No .gguf models found in this directory')}</div>`;
      updateComposerModelLabel();
      updateModelDot();
      return;
    }

    let matched = availableModels.find((m) => appConfig && m.path.toLowerCase() === (appConfig.modelPath || '').toLowerCase());
    if (!matched) {
      matched = availableModels[0];
      selectModel(matched, true);
    }

    for (const m of availableModels) {
      const parsed = parseModelName(m.name);
      const isSel = matched && m.path.toLowerCase() === matched.path.toLowerCase();
      const row = document.createElement('div');
      row.className = `ag-model-option ${isSel ? 'selected' : ''}`;
      row.innerHTML = `
        <div class="ag-opt-main">
          <span class="ag-opt-title">${escapeHtml(parsed.shortName)}</span>
          <div class="ag-opt-meta">
            ${parsed.quant ? `<span class="ag-opt-tag">${escapeHtml(parsed.quant)}</span>` : ''}
            <span>${escapeHtml(String(Number(m.sizeGB) || 0))} GB</span>
            ${m.mmprojPath ? `<span class="ag-opt-tag">${L('视觉', 'Vision')}</span>` : ''}
          </div>
        </div>
        <span class="ag-opt-check">${isSel ? '✓' : ''}</span>
      `;
      row.addEventListener('click', () => {
        selectModel(m);
        closeModelPopover();
      });
      listEl.appendChild(row);
    }

    updateComposerModelLabel();
    updateModelDot();
  }

  async function selectModel(m, silent = false) {
    if (!m) return;
    const parsed = parseModelName(m.name);
    const r = await postJson('/api/select-model', {
      modelPath: m.path,
      modelAlias: parsed.shortName,
      mmprojPath: m.mmprojPath || ''
    });
    if (r.config) {
      appConfig = r.config;
      applyComposerFromConfig();
      updateQuotaUI();
    }
    if (r.engine) updateEngineUI(r.engine);
    populateModels(availableModels);
    if (!$('settingsModal')?.classList.contains('hidden')) {
      fillSettingsForm();
    }
    if (!silent) {
      const profNote = r.profileSummary ? ` · ${r.profileSummary}` : '';
      $('liveStreamHint').textContent = selectedModelIsLoaded()
        ? `${parsed.shortName} 已就绪${profNote}`
        : `已选择 ${parsed.shortName}${profNote} · 发送消息时自动加载`;
    }
    updateModelDot();
  }

  $('btnModelTrigger').addEventListener('click', (e) => {
    e.stopPropagation();
    const pop = $('modelPopover');
    const isOpen = !pop.classList.contains('hidden');
    if (isOpen) {
      closeModelPopover();
    } else {
      pop.classList.remove('hidden');
      $('modelDropdown').classList.add('open');
    }
  });

  $('btnPopoverSettings').addEventListener('click', () => {
    closeModelPopover();
    openSettings('models');
  });

  document.addEventListener('click', (e) => {
    if (!e.target.closest('#modelDropdown')) {
      closeModelPopover();
    }
  });

  $('btnRescanModels').addEventListener('click', async (e) => {
    e.stopPropagation();
    const r = await fetch('/api/models').then((x) => x.json());
    populateModels(r.models);
    $('liveStreamHint').textContent = `已刷新，识别到 ${r.models.length} 个模型`;
  });

  function closeThinkPopover() {
    $('thinkPopover').classList.add('hidden');
    $('thinkDropdown').classList.remove('open');
  }

  $('btnThinkTrigger').addEventListener('click', (e) => {
    e.stopPropagation();
    closeModelPopover();
    const pop = $('thinkPopover');
    const isOpen = !pop.classList.contains('hidden');
    if (isOpen) closeThinkPopover();
    else {
      pop.classList.remove('hidden');
      $('thinkDropdown').classList.add('open');
    }
  });

  document.querySelectorAll('.ag-think-option').forEach((opt) => {
    opt.addEventListener('click', async () => {
      const level = opt.dataset.level;
      const b = computeDynamicThinkingBudgets(appConfig?.ctxSize, appConfig?.sampling?.maxTokens);
      appConfig.sampling = {
        ...appConfig.sampling,
        thinkingLevel: level,
        enableThinking: level !== 'off',
        reasoningBudget: b[level] ?? b.medium
      };
      applyComposerFromConfig();
      closeThinkPopover();
      $('liveStreamHint').textContent = level === 'off'
        ? '已关闭深度思考（最快首字响应）'
        : `思考强度已切换为「${THINK_LABELS[level]}」(动态配额 ${fmtK(b[level])})`;
      await postJson('/api/config', { sampling: appConfig.sampling });
    });
  });

  document.addEventListener('click', (e) => {
    if (!e.target.closest('#thinkDropdown')) closeThinkPopover();
  });

  $('btnToggleWeb').addEventListener('click', async () => {
    const next = !Boolean(appConfig?.enableWebSearch);
    appConfig.enableWebSearch = next;
    applyComposerFromConfig();
    $('liveStreamHint').textContent = next
      ? '🌐 实时联网已开启 · 提问时将自动检索最新网页'
      : '已切回纯离线本地模式';
    await postJson('/api/config', { enableWebSearch: next });
  });

  // ================= Conversations =================
  function getCurrentChat() {
    return chats.find((c) => c.id === currentChatId) || null;
  }

  async function persistChats() {
    try {
      const r = await fetch('/api/chats', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ chats })
      });
      if (!r.ok) {
        console.warn('[LlamaPulse] persistChats failed with HTTP', r.status);
        const hint = $('liveStreamHint');
        if (hint) hint.textContent = `历史记录保存失败 (HTTP ${r.status})`;
      }
    } catch (err) {
      console.warn('[LlamaPulse] persistChats error:', err);
      const hint = $('liveStreamHint');
      if (hint) hint.textContent = '历史记录保存异常，请检查本地服务状态';
    }
  }

  function startDraftChat() {
    if (isStreaming) return;
    setCenterView('chat');
    currentChatId = null;
    renderChatList();
    renderCurrentChat();
    $('chatInput').focus();
  }

  function renderChatList() {
    const list = $('chatList');
    list.innerHTML = '';
    if (!chats.length) {
      list.innerHTML = `<div class="chat-empty-hint">${L('暂无历史对话', 'No conversations yet')}</div>`;
      return;
    }
    for (const c of chats) {
      const item = document.createElement('div');
      item.className = `chat-item ${c.id === currentChatId && centerView === 'chat' ? 'active' : ''}`;
      item.dataset.chatId = c.id;
      item.innerHTML = `<span class="chat-item-title">${escapeHtml(c.title || L('新对话', 'New Chat'))}</span><button class="chat-item-del" title="${L('删除', 'Delete')}">×</button>`;
      item.addEventListener('click', (e) => {
        if (isStreaming) return;
        if (e.target.closest('.chat-item-del')) {
          e.stopPropagation();
          chats = chats.filter((x) => x.id !== c.id);
          if (currentChatId === c.id) currentChatId = null;
          persistChats();
          renderChatList();
          renderCurrentChat();
          if (centerView === 'stats') renderTokenStats();
          return;
        }
        setCenterView('chat');
        currentChatId = c.id;
        renderChatList();
        renderCurrentChat();
      });
      list.appendChild(item);
    }
  }

  function renderSearchItemsHtml(search) {
    if (!search || !Array.isArray(search.results) || !search.results.length) return '';
    return search.results.map((r, i) => {
      const safeUrl = safeHttpUrl(r.url);
      const titleHtml = safeUrl
        ? `<a href="${escapeHtml(safeUrl)}" target="_blank" rel="noopener noreferrer">[${i + 1}] ${escapeHtml(r.title)}</a>`
        : `<span>[${i + 1}] ${escapeHtml(r.title)}</span>`;
      return `
      <div class="search-item">
        ${titleHtml}
        <div class="search-item-url">${escapeHtml(r.url)}</div>
        ${r.snippet ? `<div class="search-item-snip">${escapeHtml(r.snippet)}</div>` : ''}
      </div>
    `;
    }).join('');
  }

  function buildAssistantCard(m, idx, foldPrefix, canContinue = false) {
    const row = document.createElement('div');
    row.className = 'msg-row assistant';
    row.dataset.msgIdx = String(idx);
    row.dataset.msgRole = 'assistant';
    const hasSearch = Boolean(m.search && m.search.results && m.search.results.length);
    const searchTitleText = hasSearch
      ? L(`🌐 已联网检索 ${m.search.results.length} 条网页来源 · "${(m.search.queries || []).join(' / ')}"`, `🌐 Searched ${m.search.results.length} web sources · "${(m.search.queries || []).join(' / ')}"`)
      : '';
    const hasThink = Boolean(m.reasoning && m.reasoning.trim());
    const thinkSec = m.telemetry?.thinkMs ? ` · ${(m.telemetry.thinkMs / 1000).toFixed(1)}s` : '';
    row.innerHTML = `
      <div class="msg-assistant-card">
        <div class="msg-assistant-header">
          <span class="assistant-name">⚡ ${escapeHtml(m.model || appConfig?.modelAlias || 'Assistant')}</span>
          <span class="live-tag">#${Math.ceil((idx + 1) / 2)}</span>
        </div>
        <div class="search-box collapsed ${hasSearch ? '' : 'hidden'}">
          <div class="search-header"><span class="search-title">${escapeHtml(searchTitleText)}</span><span>${L('来源 ▾', 'Sources ▾')}</span></div>
          <div class="search-body">${renderSearchItemsHtml(m.search)}</div>
        </div>
        <div class="think-box collapsed ${hasThink ? '' : 'hidden'}">
          <div class="think-header"><span class="think-title">${L('已深度思考', 'Thought process')}${thinkSec}</span><span>${L('展开 ▾', 'Expand ▾')}</span></div>
          <div class="think-body">${escapeHtml(m.reasoning || '')}</div>
        </div>
        <div class="md-content"></div>
        <div class="msg-telemetry-bar ${m.telemetry ? '' : 'hidden'}">${buildTelemetryFooterHtml(m.telemetry, canContinue)}</div>
      </div>`;
    row.querySelector('.search-header').addEventListener('click', (e) => e.currentTarget.parentElement.classList.toggle('collapsed'));
    row.querySelector('.think-header').addEventListener('click', (e) => e.currentTarget.parentElement.classList.toggle('collapsed'));
    setMarkdownContent(row.querySelector('.md-content'), m.text, foldPrefix, false, m.search?.results || null);
    return row;
  }

  function buildCompactionCard(comp) {
    const el = document.createElement('div');
    el.className = 'compaction-divider-card collapsed';
    const rounds = Math.max(1, Math.round((comp.originalTurns || Math.ceil((comp.upToIndex || 0) / 2))));
    const tokLabel = fmtK(comp.summaryTokens || estimateTextTokens(comp.summary || ''));
    el.innerHTML = `
      <div class="compaction-header" title="${L('点击展开或收起早期对话压缩摘要', 'Click to expand or collapse summary')}">
        <span>${L(`🗜️ 已压缩更早 ${rounds} 轮对话 · 重算上下文 (~${tokLabel} tok)`, `🗜️ Compacted ${rounds} earlier turns · context recalculated (~${tokLabel} tok)`)}</span>
        <span>${L('查看摘要 ▾', 'View Summary ▾')}</span>
      </div>
      <div class="compaction-body">${escapeHtml(comp.summary || '')}</div>
    `;
    el.querySelector('.compaction-header').addEventListener('click', () => el.classList.toggle('collapsed'));
    return el;
  }

  function renderDocChipsHtml(docs, removable = false) {
    if (!docs || !docs.length) return '';
    return docs.map((d, i) => {
      const isProj = d.kind === 'project';
      const ico = isProj ? '📁' : '📄';
      const sub = isProj
        ? `${d.includedCount}/${d.totalDiscovered} ${L('文件', 'files')} · ~${fmtK(d.estTokens)} tok`
        : `~${fmtK(d.estTokens)} tok${d.truncated ? L(' · 已截断', ' · truncated') : ''}`;
      const titleTip = isProj && d.includedFiles
        ? `${L('已打包文件:', 'Bundled files:')}\n${d.includedFiles.join('\n')}`
        : d.name;
      return `<div class="att-doc-chip ${isProj ? 'is-project' : ''}" title="${escapeHtml(titleTip)}">
        <span>${ico}</span>
        <div class="att-doc-meta">
          <span class="att-doc-name">${escapeHtml(d.name)}</span>
          <span class="att-doc-sub">${escapeHtml(sub)}</span>
        </div>
        ${removable ? `<button type="button" class="att-chip-del" data-doc-idx="${i}">×</button>` : ''}
      </div>`;
    }).join('');
  }

  function buildUserRow(m, idx) {
    const row = document.createElement('div');
    row.className = 'msg-row user';
    row.dataset.msgIdx = String(idx);
    row.dataset.msgRole = 'user';
    const imgs = m.images?.length ? `<div class="msg-images">${m.images.map((s) => { const src = safeImageDataUrl(s); return src ? `<img src="${src}" alt="img" />` : ''; }).join('')}</div>` : '';
    const docsHtml = m.docs?.length ? `<div class="msg-att-chips">${renderDocChipsHtml(m.docs, false)}</div>` : '';
    row.innerHTML = `${imgs}${docsHtml}<div class="msg-user-bubble">${escapeHtml(m.text)}</div>`;
    return row;
  }

  function renderCurrentChat() {
    const chat = getCurrentChat();
    const list = $('messagesList');
    list.innerHTML = '';
    if (!chat || !chat.messages.length) {
      $('welcomeHero').classList.remove('hidden');
      resetTurnInspector();
      updateQuotaUI();
      return;
    }
    $('welcomeHero').classList.add('hidden');
    let lastAssistantIdx = -1;
    for (let i = chat.messages.length - 1; i >= 0; i--) {
      if (chat.messages[i].role === 'assistant') { lastAssistantIdx = i; break; }
    }
    const compIdx = hasValidCompaction(chat) ? Number(chat.compaction.upToIndex) : -1;
    chat.messages.forEach((m, idx) => {
      if (idx === compIdx) list.appendChild(buildCompactionCard(chat.compaction));
      if (m.role === 'user') list.appendChild(buildUserRow(m, idx));
      else list.appendChild(buildAssistantCard(m, idx, getMsgFoldPrefix(chat.id, m), idx === lastAssistantIdx));
    });
    const last = [...chat.messages].reverse().find((x) => x.role === 'assistant' && x.telemetry);
    updateTurnInspector(last?.telemetry || null);
    updateQuotaUI();
    $('messagesViewport').scrollTop = $('messagesViewport').scrollHeight;
  }

  // ================= Custom Message Right-Click Menu (Copy & Rollback) =================
  const ctxMenu = $('msgContextMenu');

  function closeContextMenu() {
    ctxMenu.classList.add('hidden');
    ctxMenu.innerHTML = '';
  }

  async function regenerateAtUserIndex(userIdx) {
    if (isStreaming) return;
    const chat = getCurrentChat();
    if (!chat || !chat.messages[userIdx] || chat.messages[userIdx].role !== 'user') return;
    const targetMsg = chat.messages[userIdx];
    const savedText = targetMsg.text;
    const savedImages = [...(targetMsg.images || [])];
    const savedDocs = [...(targetMsg.docs || [])];
    // Rollback to right before this user turn and resend cleanly
    chat.messages = chat.messages.slice(0, userIdx);
    clearCompactionIfInvalid(chat);
    persistChats();
    renderCurrentChat();
    pendingImages = savedImages;
    pendingDocs = savedDocs;
    renderAttachmentStrip();
    await sendMessage(savedText);
  }

  const CTX_ICONS = {
    copy: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg>',
    cut: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><circle cx="6" cy="6" r="3"/><circle cx="6" cy="18" r="3"/><line x1="20" y1="4" x2="8.12" y2="15.88"/><line x1="14.47" y1="14.48" x2="20" y2="20"/><line x1="8.12" y1="8.12" x2="12" y2="12"/></svg>',
    paste: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2"/><rect x="8" y="2" width="8" height="4" rx="1"/></svg>',
    selectAll: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><path d="M8 3H5a2 2 0 0 0-2 2v3m18 0V5a2 2 0 0 0-2-2h-3m0 18h3a2 2 0 0 0 2-2v-3M3 16v3a2 2 0 0 0 2 2h3"/><rect x="8" y="8" width="8" height="8" rx="1"/></svg>',
    regen: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><polyline points="23 4 23 10 17 10"/><path d="M20.49 15a9 9 0 1 1-2.12-9.36L23 10"/></svg>',
    rollback: '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"><polyline points="9 14 4 9 9 4"/><path d="M20 20v-7a4 4 0 0 0-4-4H4"/></svg>'
  };

  function showContextMenuAt(x, y, items) {
    ctxMenu.innerHTML = '';
    for (const it of items) {
      if (it.sep) {
        const s = document.createElement('div');
        s.className = 'ag-ctx-sep';
        ctxMenu.appendChild(s);
      } else {
        const b = document.createElement('button');
        b.className = `ag-ctx-item ${it.danger ? 'danger' : ''} ${it.disabled ? 'disabled' : ''}`;
        b.innerHTML = `<span class="ag-ctx-left">${it.icon || ''}<span>${escapeHtml(it.label)}</span></span>${it.kbd ? `<span class="ag-ctx-kbd">${escapeHtml(it.kbd)}</span>` : ''}`;
        b.addEventListener('click', (ev) => {
          ev.stopPropagation();
          if (it.disabled) return;
          closeContextMenu();
          it.action();
        });
        ctxMenu.appendChild(b);
      }
    }
    ctxMenu.classList.remove('hidden');
    const mw = ctxMenu.offsetWidth || 168;
    const mh = ctxMenu.offsetHeight || 130;
    const left = Math.min(x, window.innerWidth - mw - 10);
    const top = Math.min(y, window.innerHeight - mh - 10);
    ctxMenu.style.left = `${Math.max(8, left)}px`;
    ctxMenu.style.top = `${Math.max(8, top)}px`;
  }

  // Universal minimalist Antigravity context menu for ALL text inputs, textareas, chats, logs & selected text
  function openInputEditMenu(e, inp) {
    e.preventDefault();
    e.stopPropagation();
    closeModelPopover();
    closeThinkPopover();

    const sStart = inp.selectionStart ?? 0;
    const sEnd = inp.selectionEnd ?? 0;
    const hasSel = sEnd > sStart;
    const hasText = (inp.value || '').length > 0;
    const selected = hasSel ? inp.value.slice(sStart, sEnd) : '';

    showContextMenuAt(e.clientX, e.clientY, [
      {
        icon: CTX_ICONS.cut,
        label: '剪切',
        kbd: 'Ctrl+X',
        disabled: !hasSel,
        action: () => {
          navigator.clipboard.writeText(selected).catch(() => {});
          inp.focus();
          inp.setRangeText('', sStart, sEnd, 'end');
          inp.dispatchEvent(new Event('input'));
        }
      },
      {
        icon: CTX_ICONS.copy,
        label: '复制',
        kbd: 'Ctrl+C',
        disabled: !hasSel,
        action: () => {
          navigator.clipboard.writeText(selected).catch(() => {});
          inp.focus();
          inp.setSelectionRange(sStart, sEnd);
        }
      },
      {
        icon: CTX_ICONS.paste,
        label: L('粘贴', 'Paste'),
        kbd: 'Ctrl+V',
        action: async () => {
          inp.focus();
          let handledImage = false;
          if (inp.id === 'chatInput') {
            try {
              if (navigator.clipboard.read) {
                const clipItems = await navigator.clipboard.read();
                const imgFiles = [];
                for (const ci of clipItems) {
                  const imgType = ci.types.find((t) => t.startsWith('image/'));
                  if (imgType) imgFiles.push(await ci.getType(imgType));
                }
                if (imgFiles.length > 0) {
                  addImageFiles(imgFiles);
                  handledImage = true;
                }
              }
            } catch {}
          }
          if (!handledImage) {
            try {
              const txt = await navigator.clipboard.readText();
              if (txt) {
                inp.setRangeText(txt, sStart, sEnd, 'end');
                inp.dispatchEvent(new Event('input'));
              }
            } catch {}
          }
        }
      },
      { sep: true },
      {
        icon: CTX_ICONS.selectAll,
        label: L('全选', 'Select All'),
        kbd: 'Ctrl+A',
        disabled: !hasText,
        action: () => {
          inp.focus();
          inp.setSelectionRange(0, inp.value.length);
        }
      }
    ]);
  }

  document.addEventListener('contextmenu', (e) => {
    // 1. Inside #messagesList message row -> handled by #messagesList listener
    if (e.target.closest('#messagesList .msg-row')) return;

    // 2. Any editable text input or textarea (#chatInput, system prompt, model root, etc.)
    const editable = e.target.closest('textarea, input[type="text"], input[type="number"], input:not([type])');
    if (editable && !editable.disabled && !editable.readOnly) {
      openInputEditMenu(e, editable);
      return;
    }

    // 3. Everywhere else: suppress browser native context menu completely!
    e.preventDefault();
    closeModelPopover();
    closeThinkPopover();

    // If user right-clicked a sidebar chat item, offer clean Open / Delete menu
    const chatItem = e.target.closest('.chat-item');
    if (chatItem) {
      const chatTitle = chatItem.querySelector('.chat-item-title')?.textContent || '对话';
      const targetChat = chats.find((c) => c.title === chatTitle || chatItem.dataset.chatId === c.id);
      if (targetChat && !isStreaming) {
        showContextMenuAt(e.clientX, e.clientY, [
          {
            icon: CTX_ICONS.copy,
            label: L('打开此对话', 'Open Chat'),
            action: () => {
              setCenterView('chat');
              currentChatId = targetChat.id;
              renderChatList();
              renderCurrentChat();
            }
          },
          { sep: true },
          {
            icon: CTX_ICONS.rollback,
            label: L('删除对话', 'Delete Chat'),
            danger: true,
            action: () => {
              chats = chats.filter((x) => x.id !== targetChat.id);
              if (currentChatId === targetChat.id) currentChatId = null;
              persistChats();
              renderChatList();
              renderCurrentChat();
              if (centerView === 'stats') renderTokenStats();
            }
          }
        ]);
        return;
      }
    }

    // If user selected any text on the page (e.g. logs, telemetry, tables), offer sleek Copy
    const selText = (window.getSelection()?.toString() || '').trim();
    if (selText) {
      showContextMenuAt(e.clientX, e.clientY, [
        {
          icon: CTX_ICONS.copy,
          label: L('复制', 'Copy'),
          kbd: 'Ctrl+C',
          action: () => {
            navigator.clipboard.writeText(selText).catch(() => {});
            $('liveStreamHint').textContent = L('已复制到剪贴板', 'Copied to clipboard');
          }
        }
      ]);
      return;
    }

    closeContextMenu();
  });

  $('messagesList').addEventListener('contextmenu', (e) => {
    const row = e.target.closest('.msg-row');
    if (!row) return;
    e.preventDefault();
    closeModelPopover();
    closeThinkPopover();

    const chat = getCurrentChat();
    if (!chat) return;
    const idx = Number(row.dataset.msgIdx);
    const msg = chat.messages[idx];
    if (!msg) return;

    const selectedText = (window.getSelection()?.toString() || '').trim();
    const items = [];

    items.push({
      icon: CTX_ICONS.copy,
      label: selectedText ? L('复制选中', 'Copy Selection') : L('复制', 'Copy'),
      action: () => {
        navigator.clipboard.writeText(selectedText || msg.text || '');
        $('liveStreamHint').textContent = L('已复制到剪贴板', 'Copied to clipboard');
      }
    });

    if (!isStreaming) {
      if (msg.role === 'user') {
        items.push({
          icon: CTX_ICONS.regen,
          label: L('重新生成', 'Regenerate'),
          action: () => regenerateAtUserIndex(idx)
        });
        items.push({ sep: true });
        items.push({
          icon: CTX_ICONS.rollback,
          label: L('回退到此处', 'Revert here'),
          danger: true,
          action: () => {
            const txt = msg.text || '';
            const imgs = [...(msg.images || [])];
            const docs = [...(msg.docs || [])];
            chat.messages = chat.messages.slice(0, idx);
            clearCompactionIfInvalid(chat);
            if (!chat.messages.length) {
              chats = chats.filter((c) => c.id !== chat.id);
              currentChatId = null;
            }
            persistChats();
            renderChatList();
            renderCurrentChat();
            $('chatInput').value = txt;
            $('chatInput').style.height = 'auto';
            $('chatInput').style.height = Math.min(160, $('chatInput').scrollHeight) + 'px';
            pendingImages = imgs;
            pendingDocs = docs;
            renderAttachmentStrip();
            $('chatInput').focus();
            $('liveStreamHint').textContent = L('已回退到此处', 'Reverted to this point');
          }
        });
      } else {
        if (idx > 0 && chat.messages[idx - 1]?.role === 'user') {
          items.push({
            icon: CTX_ICONS.regen,
            label: L('重新生成', 'Regenerate'),
            action: () => regenerateAtUserIndex(idx - 1)
          });
        }
        items.push({ sep: true });
        items.push({
          icon: CTX_ICONS.rollback,
          label: L('回退到此处', 'Revert here'),
          danger: true,
          action: () => {
            if (idx < chat.messages.length - 1) {
              chat.messages = chat.messages.slice(0, idx + 1);
            } else {
              const startIdx = (idx > 0 && chat.messages[idx - 1]?.role === 'user') ? idx - 1 : idx;
              chat.messages = chat.messages.slice(0, startIdx);
            }
            clearCompactionIfInvalid(chat);
            if (!chat.messages.length) {
              chats = chats.filter((c) => c.id !== chat.id);
              currentChatId = null;
            }
            persistChats();
            renderChatList();
            renderCurrentChat();
            $('liveStreamHint').textContent = L('已回退到此处', 'Reverted to this point');
          }
        });
      }
    }

    showContextMenuAt(e.clientX, e.clientY, items);
  });

  document.addEventListener('click', (e) => {
    if (!e.target.closest('#msgContextMenu')) closeContextMenu();
  });
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') closeContextMenu();
  });

  // ================= Image, File & Code Project Attachments =================
  function closeAttachPopover() {
    $('attachPopover').classList.add('hidden');
  }

  $('btnAttachTrigger').addEventListener('click', (e) => {
    e.stopPropagation();
    closeModelPopover();
    closeThinkPopover();
    $('attachPopover').classList.toggle('hidden');
  });

  document.addEventListener('click', (e) => {
    if (!e.target.closest('#attachDropdown')) closeAttachPopover();
  });

  $('btnPickImages').addEventListener('click', () => {
    closeAttachPopover();
    $('fileInput').click();
  });

  $('btnPickFiles').addEventListener('click', () => {
    closeAttachPopover();
    $('docFileInput').click();
  });

  const pendingFolderPicks = new Map();
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (ev) => {
      const msg = ev && ev.data;
      if (!msg || msg.type !== 'browseFolderResult' || !msg.requestId) return;
      const resolver = pendingFolderPicks.get(msg.requestId);
      if (resolver) {
        pendingFolderPicks.delete(msg.requestId);
        resolver({ cancelled: !!msg.cancelled, path: msg.path || '' });
      }
    });
  }

  async function pickFolderViaHost(purpose, initialDir = '') {
    if (window.chrome && window.chrome.webview) {
      const requestId = `fld_${Date.now()}_${Math.random().toString(36).slice(2, 7)}`;
      const nativeRes = await new Promise((resolve) => {
        pendingFolderPicks.set(requestId, resolve);
        window.chrome.webview.postMessage({ type: 'browseFolder', requestId, purpose, initialDir });
      });
      if (nativeRes.cancelled || !nativeRes.path) {
        return { cancelled: true };
      }
      if (purpose === 'project') {
        const scanRes = await postJson('/api/scan-project', { folderPath: nativeRes.path });
        if (!scanRes.ok || !scanRes.project || scanRes.project.error) {
          throw new Error(scanRes.project?.error || '扫描工程目录失败');
        }
        return { cancelled: false, path: nativeRes.path, project: scanRes.project };
      }
      const modelsRes = await fetch(`/api/models?root=${encodeURIComponent(nativeRes.path)}`).then((x) => x.json());
      return { cancelled: false, path: nativeRes.path, models: modelsRes.models || [] };
    }
    return postJson('/api/browse-folder', { purpose, initialDir });
  }

  $('btnPickProject').addEventListener('click', async () => {
    closeAttachPopover();
    $('liveStreamHint').textContent = '请选择要导入的代码工程或文件夹...';
    try {
      const r = await pickFolderViaHost('project', '');
      if (!r.cancelled && r.project) {
        pendingDocs.push(r.project);
        renderAttachmentStrip();
        $('liveStreamHint').textContent = `已添加工程「${r.project.name}」(${r.project.includedCount} 个文件，约 ${fmtK(r.project.estTokens)} tokens)`;
      } else {
        $('liveStreamHint').textContent = '已取消选择工程目录';
      }
    } catch (err) {
      $('liveStreamHint').textContent = `导入工程失败: ${err.message}`;
    }
  });

  function readFileAsBase64(file) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => {
        const res = String(reader.result || '');
        const comma = res.indexOf(',');
        resolve(comma >= 0 ? res.slice(comma + 1) : res);
      };
      reader.onerror = reject;
      reader.readAsDataURL(file);
    });
  }

  async function addMixedFiles(files) {
    for (const f of files) {
      if (f.type && f.type.startsWith('image/')) {
        const reader = new FileReader();
        reader.onload = (ev) => { pendingImages.push(ev.target.result); renderAttachmentStrip(); };
        reader.readAsDataURL(f);
      } else {
        $('liveStreamHint').textContent = `正在解析文件 ${f.name}...`;
        try {
          const b64 = await readFileAsBase64(f);
          const r = await postJson('/api/parse-file', { name: f.name, base64: b64 });
          if (r.ok && r.file) {
            pendingDocs.push(r.file);
            renderAttachmentStrip();
            $('liveStreamHint').textContent = `已添加文件「${r.file.name}」(约 ${fmtK(r.file.estTokens)} tokens)`;
          } else {
            $('liveStreamHint').textContent = r.error || `无法解析文件 ${f.name}`;
          }
        } catch (err) {
          $('liveStreamHint').textContent = `读取文件失败: ${err.message}`;
        }
      }
    }
  }

  function addImageFiles(files) {
    return addMixedFiles(files);
  }

  function renderAttachmentStrip() {
    const strip = $('attachmentStrip');
    if (!pendingImages.length && !pendingDocs.length) {
      strip.classList.add('hidden');
      strip.innerHTML = '';
      return;
    }
    strip.classList.remove('hidden');
    const imgHtml = pendingImages.map((s, i) => { const src = safeImageDataUrl(s); return src ? `<div class="att-thumb"><img src="${src}" alt="attachment" /><button class="att-remove" data-idx="${i}">×</button></div>` : ''; }).join('');
    const docHtml = renderDocChipsHtml(pendingDocs, true);
    strip.innerHTML = imgHtml + docHtml;

    strip.querySelectorAll('.att-remove').forEach((b) => b.addEventListener('click', () => {
      pendingImages.splice(Number(b.dataset.idx), 1);
      renderAttachmentStrip();
    }));
    strip.querySelectorAll('.att-chip-del').forEach((b) => b.addEventListener('click', () => {
      pendingDocs.splice(Number(b.dataset.docIdx), 1);
      renderAttachmentStrip();
    }));
  }

  $('fileInput').addEventListener('change', () => {
    if ($('fileInput').files?.length) addMixedFiles($('fileInput').files);
    $('fileInput').value = '';
  });

  $('docFileInput').addEventListener('change', () => {
    if ($('docFileInput').files?.length) addMixedFiles($('docFileInput').files);
    $('docFileInput').value = '';
  });

  $('chatInput').addEventListener('paste', (e) => {
    const files = [];
    for (const it of e.clipboardData?.items || []) {
      if (it.type.startsWith('image/')) { const f = it.getAsFile(); if (f) files.push(f); }
    }
    if (files.length) addMixedFiles(files);
  });

  const stage = $('chatStage');
  stage.addEventListener('dragover', (e) => { e.preventDefault(); $('dropOverlay').classList.remove('hidden'); });
  $('dropOverlay').addEventListener('dragleave', () => $('dropOverlay').classList.add('hidden'));
  stage.addEventListener('drop', (e) => {
    e.preventDefault();
    $('dropOverlay').classList.add('hidden');
    if (e.dataTransfer?.files?.length) addMixedFiles(e.dataTransfer.files);
  });

  function buildApiMessages(msgs, chat = null) {
    let sliced = msgs;
    if (chat && chat.compaction && chat.compaction.summary && Number(chat.compaction.upToIndex) > 0 && Number(chat.compaction.upToIndex) < msgs.length) {
      sliced = msgs.slice(Number(chat.compaction.upToIndex));
    }
    const limitRounds = Number(appConfig?.historyRoundsLimit || 0);
    if (limitRounds > 0 && sliced.length > limitRounds * 2 + 1) {
      sliced = sliced.slice(-(limitRounds * 2 + 1));
    }
    return sliced.map((m) => {
      if (m.role === 'user') {
        const docsBlock = m.docs?.length
          ? m.docs.map((d) => d.text).join('\n\n')
          : '';
        const combinedText = docsBlock
          ? `${docsBlock}\n\n---\n用户问题: ${m.text || '请分析以上文件/代码工程'}`
          : (m.text || '');

        if (m.images?.length) {
          const arr = m.images.map((url) => ({ type: 'image_url', image_url: { url } }));
          arr.push({ type: 'text', text: combinedText || '请分析这张图片' });
          return { role: 'user', content: arr };
        }
        return { role: 'user', content: combinedText };
      }
      return { role: 'assistant', content: m.text || '' };
    });
  }

  let isCompacting = false;
  async function compactCurrentChat({ auto = false, keepTailCount = 2 } = {}) {
    if (isCompacting) return false;
    const chat = getCurrentChat();
    if (!chat || !chat.messages || chat.messages.length < keepTailCount + 2) {
      if (!auto) $('liveStreamHint').textContent = '当前对话轮数较少，暂无需压缩上下文';
      return false;
    }
    if (!appConfig?.modelPath || !availableModels.length) {
      if (!auto) $('liveStreamHint').textContent = '请先选择本地模型后再压缩上下文';
      return false;
    }

    const startIdx = hasValidCompaction(chat) ? Number(chat.compaction.upToIndex) : 0;
    const endIdx = chat.messages.length - keepTailCount;
    if (endIdx <= startIdx) {
      if (!auto) $('liveStreamHint').textContent = '没有新增的早期对话可供压缩';
      return false;
    }

    const toSummarize = buildApiMessages(chat.messages.slice(startIdx, endIdx), null);
    const existingSummary = hasValidCompaction(chat) ? chat.compaction.summary : '';
    const btn = $('btnCompactContext');
    isCompacting = true;
    if (btn) { btn.disabled = true; btn.textContent = '🗜️ 正在压缩重算…'; }
    $('liveStreamHint').textContent = auto
      ? '🗜️ 上下文已接近上限 (≥85%)，正在自动压缩早期对话并重算额度...'
      : '🗜️ 正在将早期对话压缩为结构化摘要...';

    try {
      const r = await postJson('/api/chat/compact', {
        messages: toSummarize,
        existingSummary
      });
      if (!r || !r.ok || !r.summary) {
        throw new Error((r && r.error) || '压缩失败');
      }
      chat.compaction = {
        upToIndex: endIdx,
        summary: r.summary,
        summaryTokens: Number(r.summaryTokens || estimateTextTokens(r.summary)),
        originalTurns: Math.max(1, Math.ceil(endIdx / 2)),
        compactedAt: Date.now()
      };
      persistChats();
      if (!isStreaming) renderCurrentChat();
      else updateQuotaUI();
      $('liveStreamHint').textContent = `✓ 已压缩前 ${chat.compaction.originalTurns} 轮对话 (~${fmtK(chat.compaction.summaryTokens)} tok)，上下文额度已重新计算`;
      return true;
    } catch (err) {
      $('liveStreamHint').textContent = `上下文压缩失败：${err.message}`;
      return false;
    } finally {
      isCompacting = false;
      if (btn) { btn.disabled = false; btn.textContent = '🗜️ 压缩上下文重算'; }
    }
  }

  $('btnCompactContext')?.addEventListener('click', () => {
    if (isStreaming) return;
    compactCurrentChat({ auto: false, keepTailCount: 2 });
  });

  async function maybeAutoCompactBeforeSend(chat, newText, docs, images) {
    if (appConfig?.autoCompactContext === false || !chat || !chat.messages || chat.messages.length < 6) return;
    const q = computeChatQuota(chat);
    let extraEst = estimateTextTokens(newText || '');
    (docs || []).forEach((d) => { extraEst += Number(d.estTokens || 0); });
    extraEst += (images?.length || 0) * 1024;
    const projectedRatio = (q.used + extraEst) / Math.max(1, q.limit);
    if (projectedRatio >= 0.85) {
      await compactCurrentChat({ auto: true, keepTailCount: 4 });
    }
  }

  async function continueLastAssistantMessage() {
    if (isStreaming) return;
    const chat = getCurrentChat();
    if (!chat || !chat.messages.length) return;
    const lastIdx = chat.messages.length - 1;
    const assistantMsg = chat.messages[lastIdx];
    if (!assistantMsg || assistantMsg.role !== 'assistant') return;

    const list = $('messagesList');
    const row = list.querySelector(`.msg-row.assistant[data-msg-idx="${lastIdx}"]`);
    if (!row) return;

    const foldPrefix = getMsgFoldPrefix(chat.id, assistantMsg);
    const liveTag = row.querySelector('.live-tag');
    const md = row.querySelector('.md-content');
    const teleBar = row.querySelector('.msg-telemetry-bar');
    const viewport = $('messagesViewport');
    const prevText = assistantMsg.text || '';
    const prevTelemetry = assistantMsg.telemetry || null;
    const tailSnippet = prevText.slice(-180);

    const apiMsgs = buildApiMessages(chat.messages, chat);
    apiMsgs.push({
      role: 'user',
      content: `你上一条回复因达到单次输出上限被截断，末尾停在：\n"""\n${tailSnippet}\n"""\n请不要重复已经输出过的内容，直接紧接上面的末尾无缝继续输出剩余内容。`
    });

    isStreaming = true;
    $('btnSend').classList.add('hidden');
    $('btnStopGen').classList.remove('hidden');
    liveTag.textContent = L('继续生成中…', 'Continuing…');
    liveTag.style.color = '';
    teleBar.querySelector('.btn-continue-gen')?.setAttribute('disabled', 'disabled');

    let lastRender = 0;
    let streamFinished = false;
    let addedText = '';

    try {
      const resp = await fetch('/api/chat', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          chatId: chat.id,
          chatTitle: chat.title,
          continueMode: true,
          contextSummary: hasValidCompaction(chat) ? chat.compaction.summary : '',
          messages: apiMsgs,
          sampling: appConfig.sampling,
          enableWebSearch: false
        })
      });
      const reader = resp.body.getReader();
      const decoder = new TextDecoder('utf-8');
      let buf = '';
      let ev = 'message';

      while (!streamFinished) {
        const { done, value } = await reader.read();
        if (done) break;
        buf += decoder.decode(value, { stream: true });
        const lines = buf.split(/\r?\n/);
        buf = lines.pop();
        for (const line of lines) {
          if (line.startsWith('event:')) { ev = line.slice(6).trim(); continue; }
          if (!line.startsWith('data:')) continue;
          let p;
          try { p = JSON.parse(line.slice(5).trim()); } catch { continue; }

          if (ev === 'status') {
            liveTag.textContent = p.message || '准备续写…';
            $('liveStreamHint').textContent = p.message || '准备续写…';
          } else if (ev === 'compacted' && p.summary) {
            const keepN = Number(p.keptRecentCount || 3);
            const upTo = Math.max(1, chat.messages.length - keepN);
            chat.compaction = {
              upToIndex: upTo,
              summary: p.summary,
              summaryTokens: Number(p.summaryTokens || estimateTextTokens(p.summary)),
              originalTurns: Math.max(1, Math.ceil(upTo / 2)),
              compactedAt: Date.now()
            };
            persistChats();
          } else if (ev === 'delta') {
            if (p.liveTokPerSec) {
              liveTag.textContent = `⚡ ${p.liveTokPerSec} tok/s (续写)`;
              $('liveStreamHint').textContent = L(`继续生成中 · ${p.liveTokPerSec} tok/s`, `Continuing · ${p.liveTokPerSec} tok/s`);
            }
            if (p.liveCtxUsed !== undefined || p.liveCompletionTokens !== undefined) {
              assistantMsg._liveQuota = {
                ctxUsed: p.liveCtxUsed ?? assistantMsg._liveQuota?.ctxUsed ?? 0,
                completionTokens: (prevTelemetry?.completionTokens || 0) + (p.liveCompletionTokens || 0)
              };
              updateQuotaUI();
            }
            if (p.content) {
              addedText += p.content;
              assistantMsg.text = prevText + addedText;
              const now = performance.now();
              if (now - lastRender > 60) {
                setMarkdownContent(md, assistantMsg.text, foldPrefix, true, assistantMsg.search?.results || null);
                lastRender = now;
              }
            }
            if (viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight < 160) {
              viewport.scrollTop = viewport.scrollHeight;
            }
          } else if (ev === 'done') {
            streamFinished = true;
            delete assistantMsg._liveQuota;
            const t = p.telemetry || {};
            const merged = {
              ...t,
              completedAt: Date.now(),
              completionTokens: (prevTelemetry?.completionTokens || 0) + (t.completionTokens || 0),
              totalMs: (prevTelemetry?.totalMs || 0) + (t.totalMs || 0)
            };
            assistantMsg.telemetry = merged;
            setMarkdownContent(md, assistantMsg.text, foldPrefix, false, assistantMsg.search?.results || null);
            const hitLimit = merged.finishReason === 'length';
            liveTag.textContent = hitLimit
              ? `⚠️ 已达输出上限 (${merged.maxTokensLimit || merged.completionTokens} tok)`
              : '✓ 已续写完成';
            liveTag.style.color = hitLimit ? 'var(--amber)' : '';
            teleBar.innerHTML = buildTelemetryFooterHtml(merged, true);
            teleBar.classList.remove('hidden');
            $('liveStreamHint').textContent = hitLimit
              ? '续写再次达到单次输出上限，可继续点击「继续生成」'
              : `✓ 已无缝续写完成 · ${merged.predictedPerSec} tok/s`;
            persistChats();
            updateTurnInspector(merged, true);
            updateQuotaUI();
            reader.cancel().catch(() => {});
            break;
          } else if (ev === 'aborted') {
            streamFinished = true;
            delete assistantMsg._liveQuota;
            setMarkdownContent(md, assistantMsg.text, foldPrefix, false, assistantMsg.search?.results || null);
            liveTag.textContent = '■ 已停止';
            $('liveStreamHint').textContent = '已停止续写';
            persistChats();
            updateQuotaUI();
            reader.cancel().catch(() => {});
            break;
          } else if (ev === 'error') {
            streamFinished = true;
            delete assistantMsg._liveQuota;
            liveTag.textContent = '续写出错';
            $('liveStreamHint').textContent = p.message || '续写失败';
            teleBar.querySelector('.btn-continue-gen')?.removeAttribute('disabled');
            updateQuotaUI();
            reader.cancel().catch(() => {});
            break;
          }
        }
      }
    } catch (err) {
      $('liveStreamHint').textContent = `续写请求失败：${err.message}`;
      teleBar.querySelector('.btn-continue-gen')?.removeAttribute('disabled');
    } finally {
      isStreaming = false;
      $('btnSend').classList.remove('hidden');
      $('btnStopGen').classList.add('hidden');
      updateQuotaUI();
    }
  }

  $('messagesList')?.addEventListener('click', (e) => {
    const contBtn = e.target.closest('.btn-continue-gen');
    if (contBtn) {
      e.preventDefault();
      continueLastAssistantMessage();
    }
  });

  // ================= Send & Stream =================
  async function sendMessage(overrideText = null) {
    if (isStreaming) return;
    if (!appConfig?.modelPath || !availableModels.length) {
      $('liveStreamHint').textContent = '请先在设置中配置模型目录并选择模型';
      openSettings('models');
      return;
    }
    const input = $('chatInput');
    const text = (overrideText !== null ? overrideText : input.value).trim();
    if (!text && !pendingImages.length && !pendingDocs.length) return;

    const defaultTitle = text || (pendingDocs[0]?.name ? `分析 ${pendingDocs[0].name}` : '图片分析');
    let chat = getCurrentChat();
    if (!chat) {
      chat = { id: 'chat_' + Date.now(), title: defaultTitle.slice(0, 24), createdAt: Date.now(), messages: [] };
      chats.unshift(chat);
      currentChatId = chat.id;
    }

    await maybeAutoCompactBeforeSend(chat, text, pendingDocs, pendingImages);

    const fallbackPrompt = pendingDocs.length
      ? (pendingDocs[0].kind === 'project' ? '请梳理这个代码工程的架构、核心模块与关键问题' : '请分析并总结以上文件内容')
      : '请分析这张图片';

    const userMsg = {
      role: 'user',
      text: text || fallbackPrompt,
      images: [...pendingImages],
      docs: [...pendingDocs]
    };
    chat.messages.push(userMsg);
    input.value = '';
    input.style.height = 'auto';
    pendingImages = [];
    pendingDocs = [];
    renderAttachmentStrip();
    $('welcomeHero').classList.add('hidden');
    renderChatList();

    const list = $('messagesList');
    list.appendChild(buildUserRow(userMsg, chat.messages.length - 1));

    const assistantMsg = { role: 'assistant', model: appConfig.modelAlias, search: null, reasoning: '', text: '', telemetry: null };
    chat.messages.push(assistantMsg);
    const msgIdx = chat.messages.length - 1;
    const foldPrefix = getMsgFoldPrefix(chat.id, assistantMsg);

    const row = buildAssistantCard(assistantMsg, msgIdx, foldPrefix);
    list.appendChild(row);
    const viewport = $('messagesViewport');
    viewport.scrollTop = viewport.scrollHeight;

    const liveTag = row.querySelector('.live-tag');
    const searchBox = row.querySelector('.search-box');
    const searchTitle = row.querySelector('.search-title');
    const searchBody = row.querySelector('.search-body');
    const thinkBox = row.querySelector('.think-box');
    const thinkTitle = row.querySelector('.think-title');
    const thinkBody = row.querySelector('.think-body');
    const md = row.querySelector('.md-content');
    const teleBar = row.querySelector('.msg-telemetry-bar');
    liveTag.textContent = '准备中…';

    isStreaming = true;
    $('btnSend').classList.add('hidden');
    $('btnStopGen').classList.remove('hidden');

    let thinkCollapsedAuto = false;
    let lastRender = 0;
    let lastQuotaRender = 0;
    let streamFinished = false;

    try {
      const resp = await fetch('/api/chat', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          chatId: chat.id,
          chatTitle: chat.title,
          userMessage: userMsg,
          baseMessages: chat.messages.slice(0, -2),
          contextSummary: hasValidCompaction(chat) ? chat.compaction.summary : '',
          messages: buildApiMessages(chat.messages.slice(0, -1), chat),
          sampling: appConfig.sampling,
          enableWebSearch: Boolean(appConfig.enableWebSearch)
        })
      });
      const reader = resp.body.getReader();
      const decoder = new TextDecoder('utf-8');
      let buf = '';
      let ev = 'message';

      while (!streamFinished) {
        const { done, value } = await reader.read();
        if (done) break;
        buf += decoder.decode(value, { stream: true });
        const lines = buf.split(/\r?\n/);
        buf = lines.pop();
        for (const line of lines) {
          if (line.startsWith('event:')) { ev = line.slice(6).trim(); continue; }
          if (!line.startsWith('data:')) continue;
          let p;
          try { p = JSON.parse(line.slice(5).trim()); } catch { continue; }

          if (ev === 'status') {
            liveTag.textContent = p.message || '';
            $('liveStreamHint').textContent = p.message || '';
            if (p.estPromptTokens !== undefined) {
              assistantMsg._liveQuota = {
                ctxUsed: Number(p.estPromptTokens) || 0,
                completionTokens: 0
              };
              updateQuotaUI();
            }
          } else if (ev === 'search') {
            assistantMsg.search = p;
            if (p.results && p.results.length > 0) {
              searchTitle.textContent = `🌐 已联网检索 ${p.results.length} 条网页来源 · "${(p.queries || []).join(' / ')}"`;
              searchBody.innerHTML = renderSearchItemsHtml(p);
              searchBox.classList.remove('hidden');
            }
          } else if (ev === 'delta') {
            if (p.liveTokPerSec) {
              liveTag.textContent = `⚡ ${p.liveTokPerSec} tok/s`;
              $('liveStreamHint').textContent = `生成中 · ${p.liveTokPerSec} tok/s`;
            }
            if (p.liveCtxUsed !== undefined || p.liveCompletionTokens !== undefined) {
              assistantMsg._liveQuota = {
                ctxUsed: p.liveCtxUsed ?? assistantMsg._liveQuota?.ctxUsed ?? 0,
                completionTokens: p.liveCompletionTokens ?? assistantMsg._liveQuota?.completionTokens ?? 0
              };
              const qNow = performance.now();
              if (qNow - lastQuotaRender > 120) {
                updateQuotaUI();
                lastQuotaRender = qNow;
              }
            }
            if (p.reasoning) {
              assistantMsg.reasoning += p.reasoning;
              thinkBox.classList.remove('hidden');
              if (!thinkCollapsedAuto) thinkBox.classList.remove('collapsed');
              thinkTitle.textContent = '正在深度思考…';
              thinkBody.textContent = assistantMsg.reasoning;
              thinkBody.scrollTop = thinkBody.scrollHeight;
            }
            if (p.content) {
              if (assistantMsg.reasoning && !thinkCollapsedAuto) {
                thinkCollapsedAuto = true;
                thinkBox.classList.add('collapsed');
                thinkTitle.textContent = '已深度思考';
              }
              assistantMsg.text += p.content;
              const now = performance.now();
              if (now - lastRender > 60) {
                setMarkdownContent(md, assistantMsg.text, foldPrefix, true, assistantMsg.search?.results || null);
                lastRender = now;
              }
            }
            if (viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight < 160) {
              viewport.scrollTop = viewport.scrollHeight;
            }
          } else if (ev === 'compacted' && p.summary) {
            const keepN = Number(p.keptRecentCount || 3);
            const upTo = Math.max(1, chat.messages.length - 1 - keepN);
            chat.compaction = {
              upToIndex: upTo,
              summary: p.summary,
              summaryTokens: Number(p.summaryTokens || estimateTextTokens(p.summary)),
              originalTurns: Math.max(1, Math.ceil(upTo / 2)),
              compactedAt: Date.now()
            };
            persistChats();
            updateQuotaUI();
          } else if (ev === 'done') {
            streamFinished = true;
            delete assistantMsg._liveQuota;
            if (p.telemetry) p.telemetry.completedAt = Date.now();
            assistantMsg.telemetry = p.telemetry;
            setMarkdownContent(md, assistantMsg.text, foldPrefix, false, assistantMsg.search?.results || null);
            if (assistantMsg.reasoning) {
              thinkTitle.textContent = `已深度思考 · ${((p.telemetry?.thinkMs || 0) / 1000).toFixed(1)}s`;
            }
            const hitLimit = p.telemetry?.finishReason === 'length';
            liveTag.textContent = hitLimit
              ? `⚠️ 已达输出上限 (${p.telemetry.maxTokensLimit || p.telemetry.completionTokens} tok)`
              : '✓ 完成';
            liveTag.style.color = hitLimit ? 'var(--amber)' : '';
            list.querySelectorAll('.btn-continue-gen').forEach((b) => b.remove());
            teleBar.innerHTML = buildTelemetryFooterHtml(p.telemetry, true);
            teleBar.classList.remove('hidden');
            $('liveStreamHint').textContent = hitLimit
              ? `已达单次最大输出上限 (${p.telemetry.maxTokensLimit || p.telemetry.completionTokens} tok)，可点击「▶ 继续生成」无缝续写`
              : `上次推理 ${p.telemetry.predictedPerSec} tok/s · 缓存命中 ${p.telemetry.cacheHitRate}% · 剩余额度 ${p.telemetry.ctxRemainingPct ?? '--'}%`;
            updateTurnInspector(p.telemetry, true);
            updateQuotaUI();
            reader.cancel().catch(() => {});
            break;
          } else if (ev === 'aborted') {
            streamFinished = true;
            delete assistantMsg._liveQuota;
            updateQuotaUI();
            setMarkdownContent(md, assistantMsg.text || '*[已手动停止生成]*', foldPrefix, false, assistantMsg.search?.results || null);
            liveTag.textContent = '■ 已停止';
            $('liveStreamHint').textContent = '已停止生成';
            reader.cancel().catch(() => {});
            break;
          } else if (ev === 'error') {
            streamFinished = true;
            delete assistantMsg._liveQuota;
            updateQuotaUI();
            md.innerHTML = `<p style="color:var(--rose);font-weight:600;">请求出错：${escapeHtml(p.message)}</p>`;
            liveTag.textContent = '出错';
            $('liveStreamHint').textContent = p.message;
            reader.cancel().catch(() => {});
            break;
          }
        }
      }
    } catch (err) {
      // Ignore trailing socket-close errors once done/aborted was already received cleanly!
      if (!streamFinished) {
        delete assistantMsg._liveQuota;
        updateQuotaUI();
        if (assistantMsg.text) {
          setMarkdownContent(md, assistantMsg.text + `\n\n> ⚠️ 连接中断：${err.message}`, foldPrefix, false);
        } else {
          md.innerHTML = `<p style="color:var(--rose);">连接失败：${escapeHtml(err.message)}</p>`;
        }
      }
    } finally {
      isStreaming = false;
      $('btnSend').classList.remove('hidden');
      $('btnStopGen').classList.add('hidden');
      updateModelDot();
      persistChats();
    }
  }

  $('btnSend').addEventListener('click', () => sendMessage());
  $('btnStopGen').addEventListener('click', () => postJson('/api/chat/abort'));
  $('chatInput').addEventListener('keydown', (e) => {
    if (e.key !== 'Enter' || e.isComposing) return;
    const useShiftSend = (appConfig?.sendShortcut || 'enter') === 'shift_enter';
    if (useShiftSend) {
      if (e.shiftKey) {
        e.preventDefault();
        sendMessage();
      }
    } else {
      if (!e.shiftKey) {
        e.preventDefault();
        sendMessage();
      }
    }
  });
  $('chatInput').addEventListener('input', (e) => {
    e.target.style.height = 'auto';
    e.target.style.height = Math.min(160, e.target.scrollHeight) + 'px';
  });

  document.querySelectorAll('.ag-chip').forEach((chip) => {
    chip.addEventListener('click', () => {
      const p = chip.dataset.prompt;
      if (p === '__IMAGE_DEMO__') {
        $('fileInput').click();
        $('chatInput').value = '请详细描述这张图片的内容并提取关键信息。';
        $('chatInput').focus();
      } else {
        sendMessage(p);
      }
    });
  });

  // ================= Layout toggles & Token Statistics View =================
  let centerView = 'chat'; // 'chat' | 'stats'
  let inspectorWasCollapsed = false;
  let tsRange = '30'; // 'today' | '7' | '30' | '90' | 'all'
  let tsMetric = 'total'; // 'total' | 'net' | 'calls'
  let tsChartMode = 'grid'; // 'grid' | 'bars'
  let tsBreakdownTab = 'models'; // 'models' | 'chats' | 'modes'
  let tsSelectedDate = null;

  function setCenterView(view) {
    if (view === centerView) {
      if (view === 'stats') renderTokenStats();
      else if (view === 'hub') refreshHubHwHint();
      return;
    }
    const prevWasChat = centerView === 'chat';
    centerView = view;
    const inStats = view === 'stats';
    const inHub = view === 'hub';
    const inFull = inStats || inHub;
    $('chatStage').classList.toggle('hidden', inFull);
    $('tokenStatsView').classList.toggle('hidden', !inStats);
    if ($('modelHubView')) $('modelHubView').classList.toggle('hidden', !inHub);
    $('btnTokenStatsNav').classList.toggle('active', inStats);
    if ($('btnModelHubNav')) $('btnModelHubNav').classList.toggle('active', inHub);

    if (inFull) {
      if (prevWasChat) inspectorWasCollapsed = $('inspector').classList.contains('collapsed');
      $('inspector').classList.add('collapsed');
      $('btnToggleInspector').classList.remove('active');
      renderChatList();
      if (inStats) renderTokenStats();
      if (inHub) {
        refreshHubHwHint();
        if (!hubLoadedOnce) {
          hubLoadedOnce = true;
          runHubSearch();
        }
      }
    } else {
      $('inspector').classList.toggle('collapsed', inspectorWasCollapsed);
      $('btnToggleInspector').classList.toggle('active', !inspectorWasCollapsed);
      renderChatList();
    }
  }

  function dateKeyOf(ms) {
    const d = new Date(ms || Date.now());
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, '0');
    const day = String(d.getDate()).padStart(2, '0');
    return `${y}-${m}-${day}`;
  }

  function fmtCompactTok(n) {
    n = Number(n) || 0;
    if (n >= 1000000) return (n / 1000000).toFixed(2) + 'M';
    if (n >= 1000) return (n / 1000).toFixed(1) + 'K';
    return String(Math.round(n));
  }

  function collectTurnEvents() {
    const events = [];
    for (const c of chats) {
      const chatCreated = Number(c.createdAt || Date.now());
      let offsetIdx = 0;
      for (const m of (c.messages || [])) {
        if (m.role === 'assistant' && m.telemetry) {
          const t = m.telemetry;
          const ts = Number(t.ts || (chatCreated + offsetIdx * 60000));
          const promptTotal = Number(t.promptTokensTotal || 0);
          const cacheHit = Number(t.cacheHitTokens || 0);
          const newIn = t.promptNewTokens !== undefined ? Number(t.promptNewTokens) : Math.max(0, promptTotal - cacheHit);
          const out = Number(t.completionTokens || 0);
          const think = Number(t.reasoningTokens || 0);
          const answer = t.answerTokens !== undefined ? Number(t.answerTokens) : Math.max(0, out - think);
          events.push({
            chatId: c.id,
            chatTitle: c.title || '新对话',
            model: parseModelName(m.model || appConfig?.modelAlias || 'Qwen4-35B-A3B').shortName,
            ts,
            dateKey: dateKeyOf(ts),
            newIn,
            cacheHit,
            promptTotal,
            out,
            think,
            answer,
            total: newIn + cacheHit + out,
            net: newIn + out,
            predSpeed: Number(t.predictedPerSec || 0),
            mtpAcc: t.mtpAcceptance,
            hasSearch: Boolean(m.search && m.search.results && m.search.results.length),
            thinkLevel: t.thinkLevel || (think > 0 ? 'medium' : 'off')
          });
          offsetIdx++;
        }
      }
    }
    return events;
  }

  function metricValOf(ev) {
    if (tsMetric === 'net') return ev.net;
    if (tsMetric === 'calls') return 1;
    return ev.total;
  }

  function renderTokenStats() {
    const allEvents = collectTurnEvents();
    const todayKey = dateKeyOf(Date.now());
    const nowStart = new Date();
    nowStart.setHours(0, 0, 0, 0);

    let windowDays = 30;
    let cutoffMs = 0;
    if (tsRange === 'today') {
      windowDays = 1;
      cutoffMs = nowStart.getTime();
    } else if (tsRange === '7') {
      windowDays = 7;
      cutoffMs = nowStart.getTime() - 6 * 86400000;
    } else if (tsRange === '30') {
      windowDays = 30;
      cutoffMs = nowStart.getTime() - 29 * 86400000;
    } else if (tsRange === '90') {
      windowDays = 90;
      cutoffMs = nowStart.getTime() - 89 * 86400000;
    } else {
      windowDays = Math.max(1, new Set(allEvents.map((e) => e.dateKey)).size);
      cutoffMs = 0;
    }

    const rangeEvents = allEvents.filter((e) => e.ts >= cutoffMs);
    const activeEvents = tsSelectedDate
      ? allEvents.filter((e) => e.dateKey === tsSelectedDate)
      : rangeEvents;

    // Chip for single-day filter
    const chip = $('tsDateFilterChip');
    if (tsSelectedDate) {
      chip.textContent = L(`筛选日期: ${tsSelectedDate} ×`, `Date filter: ${tsSelectedDate} ×`);
      chip.classList.remove('hidden');
    } else {
      chip.classList.add('hidden');
    }

    // Aggregate KPIs
    let sumNew = 0, sumCache = 0, sumOut = 0, sumThink = 0, sumAns = 0, sumSpeed = 0, speedCnt = 0, sumMtp = 0, mtpCnt = 0;
    const chatSet = new Set();
    const dayMetricMap = new Map();
    for (const e of activeEvents) {
      sumNew += e.newIn;
      sumCache += e.cacheHit;
      sumOut += e.out;
      sumThink += e.think;
      sumAns += e.answer;
      if (e.predSpeed > 0) { sumSpeed += e.predSpeed; speedCnt++; }
      if (e.mtpAcc !== null && e.mtpAcc !== undefined) { sumMtp += Number(e.mtpAcc); mtpCnt++; }
      chatSet.add(e.chatId);
      dayMetricMap.set(e.dateKey, (dayMetricMap.get(e.dateKey) || 0) + metricValOf(e));
    }

    const sumTotal = sumNew + sumCache + sumOut;
    const sumPrompt = sumNew + sumCache;
    const cachePct = sumPrompt > 0 ? ((sumCache / sumPrompt) * 100).toFixed(1) : '0.0';
    const avgSpeed = speedCnt > 0 ? (sumSpeed / speedCnt).toFixed(1) : '--';
    const avgMtp = mtpCnt > 0 ? (sumMtp / mtpCnt).toFixed(1) : '--';

    // Peak day
    let peakVal = 0, peakDay = '';
    for (const [dk, v] of dayMetricMap.entries()) {
      if (v > peakVal) { peakVal = v; peakDay = dk; }
    }

    const mainKpiDisplay = tsMetric === 'calls'
      ? L(`${activeEvents.length} 次`, `${activeEvents.length}`)
      : (tsMetric === 'net' ? fmtCompactTok(sumNew + sumOut) : fmtCompactTok(sumTotal));

    $('tsKpiTotal').textContent = mainKpiDisplay;
    $('tsKpiSpeedTag').textContent = `${avgSpeed} tok/s`;
    $('tsKpiTotalSub').textContent = L(
      `新输入 ${fmtCompactTok(sumNew)} · 缓存 ${fmtCompactTok(sumCache)} · 输出 ${fmtCompactTok(sumOut)}`,
      `New ${fmtCompactTok(sumNew)} · Cached ${fmtCompactTok(sumCache)} · Out ${fmtCompactTok(sumOut)}`
    );

    $('tsKpiCachePct').textContent = `${cachePct}%`;
    $('tsKpiCacheSub').textContent = L(
      `总输入 ${fmtCompactTok(sumPrompt)} · 思考 ${fmtCompactTok(sumThink)} · 正文 ${fmtCompactTok(sumAns)}`,
      `Prompt ${fmtCompactTok(sumPrompt)} · Think ${fmtCompactTok(sumThink)} · Answer ${fmtCompactTok(sumAns)}`
    );

    $('tsKpiActiveDays').textContent = String(dayMetricMap.size);
    $('tsKpiDaysWindow').textContent = tsRange === 'all' ? L('/ 全部天数', '/ all days') : L(`/ ${windowDays} 天`, `/ ${windowDays} days`);
    $('tsKpiPeakSub').textContent = peakDay
      ? L(`峰值 ${tsMetric === 'calls' ? peakVal + ' 次' : fmtCompactTok(peakVal)} (${peakDay})`, `Peak ${tsMetric === 'calls' ? peakVal + ' calls' : fmtCompactTok(peakVal)} (${peakDay})`)
      : L('暂无活跃记录', 'No activity yet');

    $('tsKpiChats').textContent = String(chatSet.size);
    $('tsKpiScopeSub').textContent = L(`共 ${activeEvents.length} 次推理 · MTP 平均 ${avgMtp}%`, `${activeEvents.length} calls · MTP avg ${avgMtp}%`);

    // Build 26-week (182 days) full map from allEvents
    const allDayMap = new Map();
    for (const e of allEvents) {
      allDayMap.set(e.dateKey, (allDayMap.get(e.dateKey) || 0) + metricValOf(e));
    }

    // 26 weeks aligned to Monday
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const dow = (today.getDay() + 6) % 7; // Mon=0..Sun=6
    const thisWeekMon = new Date(today.getTime() - dow * 86400000);
    const gridStart = new Date(thisWeekMon.getTime() - 25 * 7 * 86400000);

    let maxGridVal = 0;
    let active26w = 0;
    const gridDays = [];
    for (let i = 0; i < 26 * 7; i++) {
      const d = new Date(gridStart.getTime() + i * 86400000);
      const dk = dateKeyOf(d.getTime());
      const isFuture = d.getTime() > today.getTime();
      const val = isFuture ? 0 : (allDayMap.get(dk) || 0);
      if (!isFuture && val > 0) {
        active26w++;
        if (val > maxGridVal) maxGridVal = val;
      }
      gridDays.push({ d, dk, val, isFuture });
    }

    // Streak calculation ending today or yesterday
    let streak = 0;
    for (let back = 0; back < 182; back++) {
      const d = new Date(today.getTime() - back * 86400000);
      const dk = dateKeyOf(d.getTime());
      if ((allDayMap.get(dk) || 0) > 0) streak++;
      else if (back > 0) break;
    }

    $('tsTrendSub').textContent = L(
      `近 26 周共活跃 ${active26w} 天（点击方格可筛选单日统计）`,
      `${active26w} active days in the last 26 weeks (click a cell to filter)`
    );
    $('tsStreakText').textContent = L(
      `连续活跃 ${streak} 天 · 26周峰值 ${tsMetric === 'calls' ? maxGridVal + ' 次' : fmtCompactTok(maxGridVal)}`,
      `${streak}-day streak · 26W peak ${tsMetric === 'calls' ? maxGridVal + ' calls' : fmtCompactTok(maxGridVal)}`
    );

    // Render Heatmap Grid
    const hmWrap = $('tsHeatmapWrap');
    const barsWrap = $('tsBarsWrap');
    hmWrap.classList.toggle('hidden', tsChartMode !== 'grid');
    barsWrap.classList.toggle('hidden', tsChartMode !== 'bars');

    if (tsChartMode === 'grid') {
      const monthLabels = new Array(26).fill('');
      let lastMonth = -1;
      for (let w = 0; w < 26; w++) {
        const m = gridDays[w * 7].d.getMonth() + 1;
        if (m !== lastMonth) {
          monthLabels[w] = isEnLang()
            ? ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'][m - 1]
            : `${m}月`;
          lastMonth = m;
        }
      }
      const monthsHtml = `<div></div>${monthLabels.map((lbl) => `<div>${lbl}</div>`).join('')}`;
      const cellsHtml = gridDays.map((item) => {
        let lvl = 0;
        if (item.val > 0 && maxGridVal > 0) {
          const r = item.val / maxGridVal;
          if (r > 0.75) lvl = 4;
          else if (r > 0.45) lvl = 3;
          else if (r > 0.18) lvl = 2;
          else lvl = 1;
        }
        const cls = `hm-cell lvl-${lvl}${item.isFuture ? ' future' : ''}${tsSelectedDate === item.dk ? ' selected' : ''}`;
        const valText = tsMetric === 'calls' ? L(`${item.val} 次`, `${item.val} calls`) : `${fmtCompactTok(item.val)} tokens`;
        return `<i class="${cls}" data-date="${item.dk}" data-future="${item.isFuture ? '1' : '0'}" title="${item.dk} · ${valText}"></i>`;
      }).join('');

      hmWrap.innerHTML = `
        <div class="hm-months">${monthsHtml}</div>
        <div class="hm-grid-row">
          <div class="hm-weekdays"><span>${L('一', 'Mon')}</span><span></span><span>${L('三', 'Wed')}</span><span></span><span>${L('五', 'Fri')}</span><span></span><span></span></div>
          <div class="hm-cells">${cellsHtml}</div>
        </div>`;

      hmWrap.querySelectorAll('.hm-cell[data-future="0"]').forEach((cell) => {
        cell.addEventListener('click', () => {
          const dk = cell.dataset.date;
          tsSelectedDate = tsSelectedDate === dk ? null : dk;
          renderTokenStats();
        });
      });
    } else {
      // 14-day bars
      const bars = [];
      let maxBar = 1;
      for (let i = 13; i >= 0; i--) {
        const d = new Date(today.getTime() - i * 86400000);
        const dk = dateKeyOf(d.getTime());
        const v = allDayMap.get(dk) || 0;
        if (v > maxBar) maxBar = v;
        bars.push({ dk, lbl: `${d.getMonth() + 1}/${d.getDate()}`, v });
      }
      barsWrap.innerHTML = bars.map((b) => {
        const hPct = b.v > 0 ? Math.max(6, Math.round((b.v / maxBar) * 100)) : 0;
        const valText = tsMetric === 'calls' ? L(`${b.v} 次`, `${b.v} calls`) : `${fmtCompactTok(b.v)} tokens`;
        return `<div class="ts-bar-col" data-date="${b.dk}" title="${b.dk} · ${valText}">
          <div class="ts-bar-track"><div class="ts-bar-fill" style="height:${hPct}%"></div></div>
          <span class="ts-bar-lbl">${b.lbl}</span>
        </div>`;
      }).join('');
      barsWrap.querySelectorAll('.ts-bar-col').forEach((col) => {
        col.addEventListener('click', () => {
          const dk = col.dataset.date;
          tsSelectedDate = tsSelectedDate === dk ? null : dk;
          renderTokenStats();
        });
      });
    }

    // Breakdown list
    const listEl = $('tsBreakdownList');
    const groups = new Map();
    for (const e of activeEvents) {
      let key = e.model;
      let label = e.model;
      let chatId = null;
      if (tsBreakdownTab === 'chats') {
        key = e.chatId;
        label = e.chatTitle;
        chatId = e.chatId;
      } else if (tsBreakdownTab === 'modes') {
        const thinkNames = isEnLang()
          ? { off: 'Thinking Off', low: 'Fast (low)', medium: 'Standard (high)', high: 'Deep (xhigh)' }
          : { off: '关闭思考 (直出)', low: '快速思考 (low)', medium: '标准思考 (high)', high: '深度思考 (xhigh)' };
        key = `${e.thinkLevel}|${e.hasSearch ? 'web' : 'local'}`;
        label = `${thinkNames[e.thinkLevel] || L('标准思考', 'Standard')} · ${e.hasSearch ? L('🌐 联网模式', '🌐 Web Search') : L('💻 纯离线', '💻 Offline')}`;
      }
      if (!groups.has(key)) {
        groups.set(key, { label, chatId, newIn: 0, cacheHit: 0, out: 0, think: 0, calls: 0, speedSum: 0, speedCnt: 0 });
      }
      const g = groups.get(key);
      g.newIn += e.newIn;
      g.cacheHit += e.cacheHit;
      g.out += e.out;
      g.think += e.think;
      g.calls += 1;
      if (e.predSpeed > 0) { g.speedSum += e.predSpeed; g.speedCnt++; }
    }

    const sorted = [...groups.values()].sort((a, b) => {
      const va = tsMetric === 'calls' ? a.calls : (tsMetric === 'net' ? a.newIn + a.out : a.newIn + a.cacheHit + a.out);
      const vb = tsMetric === 'calls' ? b.calls : (tsMetric === 'net' ? b.newIn + b.out : b.newIn + b.cacheHit + b.out);
      return vb - va;
    });

    if (!sorted.length) {
      listEl.innerHTML = `<div style="padding:24px;text-align:center;color:var(--text-muted);font-size:12.5px;">${L('当前时间范围内暂无推理记录', 'No inference records in this time range')}</div>`;
      return;
    }

    const grandTotal = sorted.reduce((acc, g) => acc + (tsMetric === 'calls' ? g.calls : (tsMetric === 'net' ? g.newIn + g.out : g.newIn + g.cacheHit + g.out)), 0);

    listEl.innerHTML = sorted.map((g) => {
      const tot = g.newIn + g.cacheHit + g.out;
      const val = tsMetric === 'calls' ? g.calls : (tsMetric === 'net' ? g.newIn + g.out : tot);
      const sharePct = grandTotal > 0 ? ((val / grandTotal) * 100).toFixed(1) : '0.0';
      const barBase = Math.max(1, tot);
      const pNew = (g.newIn / barBase) * 100;
      const pCache = (g.cacheHit / barBase) * 100;
      const pOut = (g.out / barBase) * 100;
      const hitRate = (g.newIn + g.cacheHit) > 0 ? ((g.cacheHit / (g.newIn + g.cacheHit)) * 100).toFixed(1) : '0.0';
      const avgSpd = g.speedCnt > 0 ? (g.speedSum / g.speedCnt).toFixed(1) : '--';
      const mainStr = tsMetric === 'calls' ? L(`${g.calls} 次`, `${g.calls} calls`) : fmtCompactTok(val);

      return `<div class="ts-row-item ${g.chatId ? 'clickable' : ''}" ${g.chatId ? `data-chat-id="${escapeHtml(g.chatId)}"` : ''}>
        <div class="ts-row-top">
          <div class="ts-row-name"><span>${escapeHtml(g.label)}</span></div>
          <div class="ts-row-total">${mainStr}<span class="ts-row-pct">${sharePct}%</span></div>
        </div>
        <div class="ts-row-bar">
          <div class="seg seg-indigo" style="width:${pNew.toFixed(2)}%"></div>
          <div class="seg seg-emerald" style="width:${pCache.toFixed(2)}%"></div>
          <div class="seg seg-amber" style="width:${pOut.toFixed(2)}%"></div>
        </div>
        <div class="ts-row-sub">
          <span>${L(`${g.calls} 次调用 · 缓存命中 ${hitRate}% · 均速 ${avgSpd} tok/s`, `${g.calls} calls · Cache hit ${hitRate}% · Avg ${avgSpd} tok/s`)}</span>
          <span>${L(`入 ${fmtCompactTok(g.newIn)} / 缓 ${fmtCompactTok(g.cacheHit)} / 出 ${fmtCompactTok(g.out)} (思考 ${fmtCompactTok(g.think)})`, `In ${fmtCompactTok(g.newIn)} / Cache ${fmtCompactTok(g.cacheHit)} / Out ${fmtCompactTok(g.out)} (Think ${fmtCompactTok(g.think)})`)}</span>
        </div>
      </div>`;
    }).join('');

    if (tsBreakdownTab === 'chats') {
      listEl.querySelectorAll('.ts-row-item[data-chat-id]').forEach((el) => {
        el.addEventListener('click', () => {
          setCenterView('chat');
          currentChatId = el.dataset.chatId;
          renderChatList();
          renderCurrentChat();
        });
      });
    }
  }

  $('btnTokenStatsNav').addEventListener('click', () => setCenterView('stats'));
  $('btnBackToChat').addEventListener('click', () => setCenterView('chat'));
  $('tsDateFilterChip').addEventListener('click', () => {
    tsSelectedDate = null;
    renderTokenStats();
  });

  $('tsRangeGroup').querySelectorAll('.ts-pill').forEach((btn) => {
    btn.addEventListener('click', () => {
      $('tsRangeGroup').querySelectorAll('.ts-pill').forEach((b) => b.classList.remove('active'));
      btn.classList.add('active');
      tsRange = btn.dataset.range;
      tsSelectedDate = null;
      renderTokenStats();
    });
  });

  $('tsMetricGroup').querySelectorAll('.ts-pill').forEach((btn) => {
    btn.addEventListener('click', () => {
      $('tsMetricGroup').querySelectorAll('.ts-pill').forEach((b) => b.classList.remove('active'));
      btn.classList.add('active');
      tsMetric = btn.dataset.metric;
      renderTokenStats();
    });
  });

  $('tsChartModeGroup').querySelectorAll('.ts-pill').forEach((btn) => {
    btn.addEventListener('click', () => {
      $('tsChartModeGroup').querySelectorAll('.ts-pill').forEach((b) => b.classList.remove('active'));
      btn.classList.add('active');
      tsChartMode = btn.dataset.cmode;
      renderTokenStats();
    });
  });

  $('tsBreakdownTabs').querySelectorAll('.ts-tab').forEach((btn) => {
    btn.addEventListener('click', () => {
      $('tsBreakdownTabs').querySelectorAll('.ts-tab').forEach((b) => b.classList.remove('active'));
      btn.classList.add('active');
      tsBreakdownTab = btn.dataset.btab;
      renderTokenStats();
    });
  });

  // ================= Layout toggles =================
  $('btnNewChat').addEventListener('click', startDraftChat);
  $('btnToggleSidebar').addEventListener('click', () => $('sidebar').classList.toggle('collapsed'));
  $('btnToggleInspector').addEventListener('click', (e) => {
    if (centerView === 'stats') setCenterView('chat');
    $('inspector').classList.toggle('collapsed');
    e.currentTarget.classList.toggle('active', !$('inspector').classList.contains('collapsed'));
  });
  const APP_THEMES = [
    // Signature Style Themes (material, typography, geometry & canvas texture)
    { id: 'aurora-glass', name: '极光毛玻璃', sub: 'Aurora Glass', group: 'style', styleClass: 'mini-style-glass', styleTagZh: '毛玻璃', styleTagEn: 'Glass', isDark: true, bg: '#070b18', panel: '#121a36', card: '#1a264a', accent: '#60a5fa', text: '#eef6ff', titlebar: '#0b1024' },
    { id: 'cyber-terminal', name: '赛博终端', sub: 'Cyber Terminal', group: 'style', styleClass: 'mini-style-crt', styleTagZh: 'CRT 终端', styleTagEn: 'CRT', isDark: true, bg: '#040907', panel: '#07110c', card: '#091711', accent: '#00f5a0', text: '#d8ffe9', titlebar: '#050b08' },
    { id: 'neo-brutal', name: '新粗野主义', sub: 'Neo-Brutalism', group: 'style', styleClass: 'mini-style-brutal', styleTagZh: '粗野主义', styleTagEn: 'Brutal', isDark: false, bg: '#f6f0e1', panel: '#efe6cf', card: '#fffdf7', accent: '#2563eb', text: '#141414', titlebar: '#f6f0e1' },
    { id: 'editorial-serif', name: '社论杂志', sub: 'Editorial Print', group: 'style', styleClass: 'mini-style-serif', styleTagZh: '杂志衬线', styleTagEn: 'Serif', isDark: false, bg: '#f8f5ee', panel: '#f1ece1', card: '#fcfaf5', accent: '#9f1239', text: '#1f1b16', titlebar: '#f3eee4' },
    { id: 'liquid-frost', name: '液态晴空', sub: 'Liquid Frost', group: 'style', styleClass: 'mini-style-frost', styleTagZh: '液态亚克力', styleTagEn: 'Acrylic', isDark: false, bg: '#edf3fc', panel: '#ffffff', card: '#f8fbff', accent: '#2563eb', text: '#0f172a', titlebar: '#e8effa' },
    { id: 'blueprint-cad', name: '工程蓝图', sub: 'Blueprint CAD', group: 'style', styleClass: 'mini-style-cad', styleTagZh: '工程蓝图', styleTagEn: 'CAD', isDark: true, bg: '#091d3a', panel: '#07172f', card: '#0b2142', accent: '#38bdf8', text: '#e6f2ff', titlebar: '#081830' },
    // Classic Dark Palettes
    { id: 'dark', name: '极夜深空', sub: 'Midnight Dark', group: 'dark', isDark: true, bg: '#0d0e12', panel: '#12141a', card: '#171a22', accent: '#818cf8', text: '#eceff4', titlebar: '#12141a' },
    { id: 'tokyo', name: '东京夜幕', sub: 'Tokyo Night', group: 'dark', isDark: true, bg: '#16161e', panel: '#1a1b26', card: '#1f2335', accent: '#7aa2f7', text: '#c0caf5', titlebar: '#1a1b26' },
    { id: 'catppuccin', name: '猫布奇诺', sub: 'Catppuccin Mocha', group: 'dark', isDark: true, bg: '#181825', panel: '#1e1e2e', card: '#24273a', accent: '#b4befe', text: '#cdd6f4', titlebar: '#1e1e2e' },
    { id: 'nord', name: '北欧极光', sub: 'Nord Polar', group: 'dark', isDark: true, bg: '#242933', panel: '#2e3440', card: '#353c4a', accent: '#88c0d0', text: '#eceff4', titlebar: '#2e3440' },
    { id: 'forest', name: '翡翠深林', sub: 'Forest Graphite', group: 'dark', isDark: true, bg: '#0d1210', panel: '#121916', card: '#17211d', accent: '#34d399', text: '#e7f3ee', titlebar: '#121916' },
    // Classic Light Palettes
    { id: 'light', name: '纯净晨雾', sub: 'Pure Mist', group: 'light', isDark: false, bg: '#f7f8fa', panel: '#f0f2f6', card: '#ffffff', accent: '#4f46e5', text: '#111827', titlebar: '#f0f2f6' },
    { id: 'warm-paper', name: '暖纸米白', sub: 'Warm Paper', group: 'light', isDark: false, bg: '#f8f4ec', panel: '#efe9dc', card: '#fdfbf7', accent: '#c26a2b', text: '#2b241c', titlebar: '#efe9dc' },
    { id: 'ice-sky', name: '冰川晴蓝', sub: 'Glacier Light', group: 'light', isDark: false, bg: '#f2f6fb', panel: '#e7eff8', card: '#ffffff', accent: '#0284c7', text: '#0f1f38', titlebar: '#e7eff8' }
  ];

  function getThemeMeta(id) {
    return APP_THEMES.find((t) => t.id === id) || APP_THEMES[0];
  }

  function syncNativeTitlebarTheme(themeMeta) {
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage({
          type: 'theme',
          theme: themeMeta.id,
          isDark: themeMeta.isDark,
          titlebarBg: themeMeta.titlebar
        });
      }
    } catch {}
  }

  function getThemeDisplayName(meta) {
    return isEnLang() ? meta.sub : meta.name;
  }

  function applyTheme(themeId, persist = true) {
    const meta = getThemeMeta(themeId);
    const html = document.documentElement;
    html.dataset.theme = meta.id;
    html.dataset.themeMode = meta.isDark ? 'dark' : 'light';
    if (persist) localStorage.setItem('lp-theme', meta.id);
    syncNativeTitlebarTheme(meta);
    document.querySelectorAll('[data-theme-pick]').forEach((el) => {
      el.classList.toggle('active', el.dataset.themePick === meta.id);
    });
    const displayName = getThemeDisplayName(meta);
    if ($('settingsThemeBadge')) $('settingsThemeBadge').textContent = displayName;
    if ($('settingsThemeSwatch')) {
      $('settingsThemeSwatch').innerHTML = `<i style="flex:1;background:${meta.bg}"></i><i style="width:9px;background:${meta.panel}"></i><i style="width:7px;background:${meta.accent}"></i>`;
    }
    if ($('btnThemeToggle')) {
      $('btnThemeToggle').setAttribute('data-tip', L(`外观主题：${displayName} (点击切换)`, `Theme: ${displayName} (click to switch)`));
    }
  }

  function renderThemePickers() {
    const styleThemes = APP_THEMES.filter((t) => t.group === 'style');
    const darkThemes = APP_THEMES.filter((t) => t.group === 'dark');
    const lightThemes = APP_THEMES.filter((t) => t.group === 'light');
    const classicThemes = APP_THEMES.filter((t) => t.group !== 'style');

    const pop = $('themePopover');
    if (pop) {
      const makeItems = (list) => list.map((t) => {
        const badge = t.group === 'style'
          ? `<span class="theme-mini-badge">${escapeHtml(isEnLang() ? t.styleTagEn : t.styleTagZh)}</span>`
          : '';
        return `
        <button type="button" class="theme-pop-item" data-theme-pick="${t.id}">
          <span class="theme-swatch">
            <span class="theme-swatch-bg" style="background:${t.bg}"></span>
            <span class="theme-swatch-panel" style="background:${t.panel}"></span>
            <span class="theme-swatch-accent" style="background:${t.accent}"></span>
          </span>
          <span class="theme-pop-info">
            <span class="theme-pop-name">${escapeHtml(getThemeDisplayName(t))}</span>
            <span class="theme-pop-sub">${escapeHtml(isEnLang() ? (t.isDark ? 'Dark' : 'Light') : t.sub)}</span>
          </span>
          ${badge}
          <span class="theme-pop-check">✓</span>
        </button>`;
      }).join('');
      pop.innerHTML = `
        <div class="theme-pop-header"><span>${L('外观主题', 'Themes')}</span><span>${L(`${APP_THEMES.length} 套`, `${APP_THEMES.length} presets`)}</span></div>
        <div class="theme-pop-group-label">${L('风格主题 · 材质与形态', 'Signature Styles')}</div>
        <div class="theme-pop-list">${makeItems(styleThemes)}</div>
        <div class="theme-pop-group-label">${L('经典深色', 'Classic Dark')}</div>
        <div class="theme-pop-list">${makeItems(darkThemes)}</div>
        <div class="theme-pop-group-label">${L('经典浅色', 'Classic Light')}</div>
        <div class="theme-pop-list">${makeItems(lightThemes)}</div>`;
      pop.querySelectorAll('[data-theme-pick]').forEach((btn) => {
        btn.addEventListener('click', () => {
          applyTheme(btn.dataset.themePick, true);
          pop.classList.add('hidden');
          $('btnThemeToggle')?.classList.remove('active');
        });
      });
    }

    const grid = $('settingsThemeGrid');
    if (grid) {
      grid.className = 'theme-gallery-stack';
      const makeCards = (list) => list.map((t) => {
        const tag = t.group === 'style'
          ? (isEnLang() ? t.styleTagEn : t.styleTagZh)
          : (t.isDark ? L('深', 'Dark') : L('浅', 'Light'));
        const miniCls = t.styleClass ? `theme-mini-ui ${t.styleClass}` : 'theme-mini-ui';
        return `
        <button type="button" class="theme-card" data-theme-pick="${t.id}" title="${escapeHtml(getThemeDisplayName(t))} · ${escapeHtml(t.sub)}">
          <div class="${miniCls}" style="background:${t.bg}">
            <div class="theme-mini-side" style="background:${t.panel}">
              <div class="theme-mini-bar" style="background:${t.accent};width:80%;"></div>
              <div class="theme-mini-bar" style="background:${t.text};width:62%;opacity:0.28;"></div>
              <div class="theme-mini-bar" style="background:${t.text};width:74%;opacity:0.22;"></div>
            </div>
            <div class="theme-mini-main">
              <div class="theme-mini-pill" style="background:${t.accent};opacity:0.85;"></div>
              <div class="theme-mini-line" style="background:${t.text};"></div>
              <div class="theme-mini-line" style="background:${t.text};width:58%;"></div>
            </div>
          </div>
          <div class="theme-card-meta">
            <span class="theme-card-name">${escapeHtml(getThemeDisplayName(t))}</span>
            <span class="theme-card-tag">${escapeHtml(tag)}</span>
          </div>
        </button>`;
      }).join('');
      grid.innerHTML = `
        <div>
          <div class="theme-section-heading">${L('✨ 风格主题（材质 · 字体 · 形态）', '✨ Signature Styles (Material · Font · Shape)')}</div>
          <div class="theme-gallery-grid">${makeCards(styleThemes)}</div>
        </div>
        <div>
          <div class="theme-section-heading">${L('🎨 经典配色', '🎨 Classic Color Palettes')}</div>
          <div class="theme-gallery-grid">${makeCards(classicThemes)}</div>
        </div>`;
      grid.querySelectorAll('[data-theme-pick]').forEach((btn) => {
        btn.addEventListener('click', () => applyTheme(btn.dataset.themePick, false));
      });
    }
  }

  function closeThemePopover() {
    $('themePopover')?.classList.add('hidden');
    $('btnThemeToggle')?.classList.remove('active');
  }

  function syncThemeGalleryToggleBtn() {
    const wrap = $('themeGalleryCollapse');
    const btn = $('btnToggleThemeGallery');
    if (!wrap || !btn) return;
    const isCollapsed = wrap.classList.contains('collapsed');
    btn.textContent = isCollapsed
      ? L(`展开全部 (${APP_THEMES.length} 套) ▾`, `Expand all (${APP_THEMES.length}) ▾`)
      : L('收起 ▴', 'Collapse ▴');
  }

  $('themeCardToggleHead')?.addEventListener('click', (e) => {
    const wrap = $('themeGalleryCollapse');
    if (!wrap) return;
    wrap.classList.toggle('collapsed');
    syncThemeGalleryToggleBtn();
    e.stopPropagation();
  });

  renderThemePickers();
  syncThemeGalleryToggleBtn();
  $('btnThemeToggle').addEventListener('click', (e) => {
    e.stopPropagation();
    const pop = $('themePopover');
    if (!pop) return;
    const willOpen = pop.classList.contains('hidden');
    if (willOpen) {
      const rect = $('btnThemeToggle').getBoundingClientRect();
      pop.style.top = `${Math.round(rect.bottom + 8)}px`;
      pop.style.right = `${Math.max(12, Math.round(window.innerWidth - rect.right))}px`;
      pop.classList.remove('hidden');
      $('btnThemeToggle').classList.add('active');
    } else {
      closeThemePopover();
    }
  });
  document.addEventListener('mousedown', (e) => {
    const pop = $('themePopover');
    if (pop && !pop.classList.contains('hidden') && !pop.contains(e.target) && !e.target.closest('#btnThemeToggle')) {
      closeThemePopover();
    }
  });
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') closeThemePopover();
  });

  const savedTheme = localStorage.getItem('lp-theme') || document.documentElement.dataset.theme || 'dark';
  applyTheme(savedTheme, false);

  $('enginePill').addEventListener('click', () => {
    if (!$('enginePill').classList.contains('is-clickable')) return;
    if (engineStatus.llamaInstalled === false) {
      openSettings('models');
      return;
    }
    $('liveStreamHint').textContent = '正在手动加载所选模型到显存...';
    postJson('/api/engine/start', {});
  });
  $('btnSleepEngine').addEventListener('click', () => postJson('/api/engine/stop', { reason: 'idle' }));
  $('btnRefreshQuota')?.addEventListener('click', refreshQuotaNow);
  $('btnRefreshQuotaPanel')?.addEventListener('click', refreshQuotaNow);
  $('btnCopyApi').addEventListener('click', () => {
    const port = engineStatus?.llamaPort || appConfig?.llamaPort || 8088;
    const exposed = Boolean(appConfig?.exposeLocalApi);
    navigator.clipboard.writeText(`http://127.0.0.1:${port}/v1`);
    const el = $('btnCopyApi');
    const old = el.textContent;
    el.textContent = exposed
      ? L('✓ 已复制 API 地址 (已启用固定 Key)', '✓ Copied API URL (API Key enabled)')
      : L('✓ 已复制 API 地址 (如需外部调用请在设置开启 Key)', '✓ Copied API URL (enable API Key in Settings for external apps)');
    setTimeout(() => (el.textContent = old), 1600);
  });

  document.querySelectorAll('.tab-btn').forEach((btn) => {
    btn.addEventListener('click', () => {
      document.querySelectorAll('.tab-btn').forEach((b) => b.classList.remove('active'));
      document.querySelectorAll('.tab-pane').forEach((p) => p.classList.remove('active'));
      btn.classList.add('active');
      $(`tab-${btn.dataset.tab}`).classList.add('active');
    });
  });

  document.querySelectorAll('.filter-pill').forEach((pill) => {
    pill.addEventListener('click', () => {
      document.querySelectorAll('.filter-pill').forEach((p) => p.classList.remove('active'));
      pill.classList.add('active');
      logFilter = pill.dataset.filter;
      rerenderLogs();
    });
  });
  $('btnClearLogs').addEventListener('click', () => {
    logEntries = [];
    $('logConsole').innerHTML = '';
    postJson('/api/logs/clear');
  });

  // ================= Settings Modal =================
  function getPaneTitle(name) {
    const enMap = {
      models: 'Models & Engine',
      engine: 'Hardware & Inference',
      sampling: 'Chat & Sampling',
      appearance: 'Appearance & Layout',
      system: 'Interaction & Data',
      about: 'About'
    };
    const zhMap = {
      models: '模型与引擎',
      engine: '硬件与推理',
      sampling: '对话与采样',
      appearance: '外观与布局',
      system: '交互与数据',
      about: '关于 LlamaPulse Studio'
    };
    return isEnLang() ? (enMap[name] || 'Settings') : (zhMap[name] || '设置');
  }

  // ================= v1.5.0: Customizable UI Layout & Display Items =================
  const TELE_CARD_IDS = ['quota', 'lastTurn', 'speedChart', 'gpuChart', 'engineInfo'];
  const DEFAULT_UI_LAYOUT = {
    sidebarPos: 'left',
    inspectorPos: 'right',
    hwMonitorPos: 'topbar',
    engineBadgePos: 'topbar-left',
    quotaPos: 'both',
    subbarMode: 'both',
    hwShowVram: true,
    hwShowGpu: true,
    hwShowRam: true,
    hwShowKv: true,
    showTopThemeBtn: true,
    showTokenStatsNav: true,
    showModelHubNav: true,
    showStarterChips: true,
    showThinkToggle: true,
    showWebToggle: true,
    showMsgTelemetry: true,
    telemetryOrder: ['quota', 'lastTurn', 'speedChart', 'gpuChart', 'engineInfo'],
    telemetryVisible: { quota: true, lastTurn: true, speedChart: true, gpuChart: true, engineInfo: true }
  };

  const UI_LAYOUT_PRESETS = {
    standard: { ...DEFAULT_UI_LAYOUT, telemetryVisible: { ...DEFAULT_UI_LAYOUT.telemetryVisible }, telemetryOrder: [...DEFAULT_UI_LAYOUT.telemetryOrder] },
    focus: {
      ...DEFAULT_UI_LAYOUT,
      sidebarPos: 'hidden',
      inspectorPos: 'hidden',
      hwMonitorPos: 'hidden',
      engineBadgePos: 'topbar-left',
      quotaPos: 'composer',
      subbarMode: 'hidden',
      showStarterChips: false,
      showMsgTelemetry: false,
      telemetryVisible: { ...DEFAULT_UI_LAYOUT.telemetryVisible },
      telemetryOrder: [...DEFAULT_UI_LAYOUT.telemetryOrder]
    },
    monitor: {
      ...DEFAULT_UI_LAYOUT,
      sidebarPos: 'left',
      inspectorPos: 'right',
      hwMonitorPos: 'bottom',
      engineBadgePos: 'topbar-left',
      quotaPos: 'both',
      subbarMode: 'both',
      telemetryOrder: ['gpuChart', 'speedChart', 'lastTurn', 'quota', 'engineInfo'],
      telemetryVisible: { quota: true, lastTurn: true, speedChart: true, gpuChart: true, engineInfo: true }
    }
  };

  let currentUiLayout = normalizeUiLayout(loadCachedUiLayout());

  function loadCachedUiLayout() {
    try {
      const raw = localStorage.getItem('lp-ui-layout');
      return raw ? JSON.parse(raw) : null;
    } catch {
      return null;
    }
  }

  function normalizeUiLayout(raw) {
    const src = raw && typeof raw === 'object' ? raw : {};
    const pick = (val, allowed, fallback) => allowed.includes(val) ? val : fallback;
    const rawOrder = Array.isArray(src.telemetryOrder) ? src.telemetryOrder : [];
    const seen = new Set();
    const order = [];
    rawOrder.forEach((id) => {
      if (TELE_CARD_IDS.includes(id) && !seen.has(id)) {
        seen.add(id);
        order.push(id);
      }
    });
    TELE_CARD_IDS.forEach((id) => {
      if (!seen.has(id)) order.push(id);
    });
    const rawVis = (src.telemetryVisible && typeof src.telemetryVisible === 'object') ? src.telemetryVisible : {};
    const vis = {};
    TELE_CARD_IDS.forEach((id) => {
      vis[id] = rawVis[id] !== false;
    });
    return {
      sidebarPos: pick(src.sidebarPos, ['left', 'right', 'hidden'], 'left'),
      inspectorPos: pick(src.inspectorPos, ['right', 'left', 'hidden'], 'right'),
      hwMonitorPos: pick(src.hwMonitorPos, ['topbar', 'bottom', 'hidden'], 'topbar'),
      engineBadgePos: pick(src.engineBadgePos, ['topbar-left', 'topbar-right', 'hidden'], 'topbar-left'),
      quotaPos: pick(src.quotaPos, ['both', 'composer', 'inspector', 'hidden'], 'both'),
      subbarMode: pick(src.subbarMode, ['both', 'hint', 'hidden'], 'both'),
      hwShowVram: src.hwShowVram !== false,
      hwShowGpu: src.hwShowGpu !== false,
      hwShowRam: src.hwShowRam !== false,
      hwShowKv: src.hwShowKv !== false,
      showTopThemeBtn: src.showTopThemeBtn !== false,
      showTokenStatsNav: src.showTokenStatsNav !== false,
      showModelHubNav: src.showModelHubNav !== false,
      showStarterChips: src.showStarterChips !== false,
      showThinkToggle: src.showThinkToggle !== false,
      showWebToggle: src.showWebToggle !== false,
      showMsgTelemetry: src.showMsgTelemetry !== false,
      telemetryOrder: order,
      telemetryVisible: vis
    };
  }

  function getTeleCardLabel(id) {
    const zh = {
      quota: '上下文剩余额度与压缩',
      lastTurn: '最新一轮推理剖析',
      speedChart: '吞吐速度曲线 (tok/s)',
      gpuChart: 'GPU 显存与功耗曲线',
      engineInfo: '引擎实例与休眠计时'
    };
    const en = {
      quota: 'Context Quota & Compaction',
      lastTurn: 'Latest Inference Breakdown',
      speedChart: 'Throughput Curve (tok/s)',
      gpuChart: 'GPU VRAM & Power Chart',
      engineInfo: 'Engine & Idle Timer'
    };
    return isEnLang() ? (en[id] || id) : (zh[id] || id);
  }

  function applyUiLayout(layout, persist = false) {
    const l = normalizeUiLayout(layout);
    currentUiLayout = l;
    if (persist) {
      try { localStorage.setItem('lp-ui-layout', JSON.stringify(l)); } catch {}
      if (appConfig) appConfig.uiLayout = l;
    }

    const wb = document.querySelector('.workbench');
    if (wb) {
      wb.dataset.sidebarPos = l.sidebarPos;
      wb.dataset.inspectorPos = l.inspectorPos;
    }

    const sidebar = $('sidebar');
    const btnSide = $('btnToggleSidebar');
    if (sidebar) sidebar.classList.toggle('layout-hidden', l.sidebarPos === 'hidden');
    if (btnSide) btnSide.classList.toggle('layout-hidden', l.sidebarPos === 'hidden');

    const inspector = $('inspector');
    const btnInsp = $('btnToggleInspector');
    if (inspector) inspector.classList.toggle('layout-hidden', l.inspectorPos === 'hidden');
    if (btnInsp) btnInsp.classList.toggle('layout-hidden', l.inspectorPos === 'hidden');

    const hwStrip = $('hwStrip');
    const topbarHwSlot = $('topbarHwSlot');
    const bottomHwBar = $('bottomHwBar');
    if (hwStrip) {
      if (l.hwMonitorPos === 'bottom' && bottomHwBar) {
        if (hwStrip.parentElement !== bottomHwBar) bottomHwBar.appendChild(hwStrip);
        hwStrip.classList.remove('layout-hidden');
        bottomHwBar.classList.remove('hidden');
      } else if (l.hwMonitorPos === 'topbar' && topbarHwSlot) {
        if (hwStrip.parentElement !== topbarHwSlot) topbarHwSlot.appendChild(hwStrip);
        hwStrip.classList.remove('layout-hidden');
        bottomHwBar?.classList.add('hidden');
      } else {
        hwStrip.classList.add('layout-hidden');
        bottomHwBar?.classList.add('hidden');
      }
    }

    const engGroup = $('engineStatusGroup');
    const engLeftSlot = $('topbarEngineLeftSlot');
    const engRightSlot = $('topbarEngineRightSlot');
    if (engGroup) {
      if (l.engineBadgePos === 'topbar-right' && engRightSlot) {
        if (engGroup.parentElement !== engRightSlot) engRightSlot.appendChild(engGroup);
        engGroup.classList.remove('layout-hidden');
      } else if (l.engineBadgePos === 'topbar-left' && engLeftSlot) {
        if (engGroup.parentElement !== engLeftSlot) engLeftSlot.appendChild(engGroup);
        engGroup.classList.remove('layout-hidden');
      } else {
        engGroup.classList.add('layout-hidden');
      }
    }

    $('vramChip')?.classList.toggle('layout-hidden', !l.hwShowVram);
    $('gpuCoreChip')?.classList.toggle('layout-hidden', !l.hwShowGpu);
    $('ramChip')?.classList.toggle('layout-hidden', !l.hwShowRam);
    $('kvSlotChip')?.classList.toggle('layout-hidden', !l.hwShowKv);

    $('btnThemeToggle')?.classList.toggle('layout-hidden', !l.showTopThemeBtn);
    $('btnTokenStatsNav')?.classList.toggle('layout-hidden', !l.showTokenStatsNav);
    $('btnModelHubNav')?.classList.toggle('layout-hidden', !l.showModelHubNav);
    $('starterRow')?.classList.toggle('layout-hidden', !l.showStarterChips);
    $('thinkDropdown')?.classList.toggle('layout-hidden', !l.showThinkToggle);
    $('btnToggleWeb')?.classList.toggle('layout-hidden', !l.showWebToggle);

    const showComposerQuota = l.quotaPos === 'both' || l.quotaPos === 'composer';
    const showInspectorQuota = l.quotaPos === 'both' || l.quotaPos === 'inspector';
    $('composerQuotaPill')?.classList.toggle('layout-hidden', !showComposerQuota);

    const subbar = $('composerSubbar');
    if (subbar) {
      subbar.classList.toggle('layout-hidden', l.subbarMode === 'hidden');
      $('btnCopyApi')?.classList.toggle('layout-hidden', l.subbarMode !== 'both');
    }

    document.documentElement.dataset.hideMsgTelemetry = l.showMsgTelemetry ? 'false' : 'true';

    const telePane = $('tab-telemetry');
    if (telePane) {
      l.telemetryOrder.forEach((id) => {
        const card = telePane.querySelector(`[data-tele-card="${id}"]`);
        if (!card) return;
        telePane.appendChild(card);
        const visible = l.telemetryVisible[id] !== false && (id !== 'quota' || showInspectorQuota);
        card.classList.toggle('layout-hidden', !visible);
      });
    }

    if (persist) {
      postJson('/api/config', { uiLayout: l }).catch(() => {});
    }
  }

  function renderTeleOrderList() {
    const listEl = $('teleCardOrderList');
    if (!listEl) return;
    const order = currentUiLayout.telemetryOrder;
    listEl.innerHTML = order.map((id, idx) => {
      const checked = currentUiLayout.telemetryVisible[id] !== false ? 'checked' : '';
      return `<div class="tele-order-row" data-tele-id="${id}">
        <label class="tele-order-label">
          <input type="checkbox" class="chk-tele-vis" data-tele-id="${id}" ${checked} />
          <span>${escapeHtml(getTeleCardLabel(id))}</span>
        </label>
        <div class="tele-order-btns">
          <button type="button" class="tele-move-btn" data-dir="-1" data-idx="${idx}" ${idx === 0 ? 'disabled' : ''} title="${L('上移', 'Move up')}">↑</button>
          <button type="button" class="tele-move-btn" data-dir="1" data-idx="${idx}" ${idx === order.length - 1 ? 'disabled' : ''} title="${L('下移', 'Move down')}">↓</button>
        </div>
      </div>`;
    }).join('');

    listEl.querySelectorAll('.chk-tele-vis').forEach((chk) => {
      chk.addEventListener('change', () => {
        const id = chk.dataset.teleId;
        const next = normalizeUiLayout(currentUiLayout);
        next.telemetryVisible[id] = chk.checked;
        applyUiLayout(next, false);
      });
    });

    listEl.querySelectorAll('.tele-move-btn').forEach((btn) => {
      btn.addEventListener('click', () => {
        const idx = Number(btn.dataset.idx);
        const dir = Number(btn.dataset.dir);
        const target = idx + dir;
        if (target < 0 || target >= currentUiLayout.telemetryOrder.length) return;
        const next = normalizeUiLayout(currentUiLayout);
        const tmp = next.telemetryOrder[idx];
        next.telemetryOrder[idx] = next.telemetryOrder[target];
        next.telemetryOrder[target] = tmp;
        applyUiLayout(next, false);
        renderTeleOrderList();
      });
    });
  }

  function fillUiLayoutForm() {
    const l = currentUiLayout;
    if ($('selSidebarPos')) $('selSidebarPos').value = l.sidebarPos;
    if ($('selInspectorPos')) $('selInspectorPos').value = l.inspectorPos;
    if ($('selHwMonitorPos')) $('selHwMonitorPos').value = l.hwMonitorPos;
    if ($('selEngineBadgePos')) $('selEngineBadgePos').value = l.engineBadgePos;
    if ($('selQuotaPos')) $('selQuotaPos').value = l.quotaPos;
    if ($('selSubbarMode')) $('selSubbarMode').value = l.subbarMode;

    if ($('chkHwVram')) $('chkHwVram').checked = Boolean(l.hwShowVram);
    if ($('chkHwGpu')) $('chkHwGpu').checked = Boolean(l.hwShowGpu);
    if ($('chkHwRam')) $('chkHwRam').checked = Boolean(l.hwShowRam);
    if ($('chkHwKv')) $('chkHwKv').checked = Boolean(l.hwShowKv);

    if ($('chkTopThemeBtn')) $('chkTopThemeBtn').checked = Boolean(l.showTopThemeBtn);
    if ($('chkNavStats')) $('chkNavStats').checked = Boolean(l.showTokenStatsNav);
    if ($('chkNavHub')) $('chkNavHub').checked = Boolean(l.showModelHubNav);
    if ($('chkStarterChips')) $('chkStarterChips').checked = Boolean(l.showStarterChips);
    if ($('chkThinkBtn')) $('chkThinkBtn').checked = Boolean(l.showThinkToggle);
    if ($('chkWebBtn')) $('chkWebBtn').checked = Boolean(l.showWebToggle);
    if ($('chkMsgTelemetry')) $('chkMsgTelemetry').checked = Boolean(l.showMsgTelemetry);
    renderTeleOrderList();
  }

  function bindUiLayoutControls() {
    const selectMap = {
      selSidebarPos: 'sidebarPos',
      selInspectorPos: 'inspectorPos',
      selHwMonitorPos: 'hwMonitorPos',
      selEngineBadgePos: 'engineBadgePos',
      selQuotaPos: 'quotaPos',
      selSubbarMode: 'subbarMode'
    };
    Object.entries(selectMap).forEach(([elId, key]) => {
      $(elId)?.addEventListener('change', () => {
        const next = normalizeUiLayout(currentUiLayout);
        next[key] = $(elId).value;
        applyUiLayout(next, false);
      });
    });

    const boolMap = {
      chkHwVram: 'hwShowVram',
      chkHwGpu: 'hwShowGpu',
      chkHwRam: 'hwShowRam',
      chkHwKv: 'hwShowKv',
      chkTopThemeBtn: 'showTopThemeBtn',
      chkNavStats: 'showTokenStatsNav',
      chkNavHub: 'showModelHubNav',
      chkStarterChips: 'showStarterChips',
      chkThinkBtn: 'showThinkToggle',
      chkWebBtn: 'showWebToggle',
      chkMsgTelemetry: 'showMsgTelemetry'
    };
    Object.entries(boolMap).forEach(([elId, key]) => {
      $(elId)?.addEventListener('change', () => {
        const next = normalizeUiLayout(currentUiLayout);
        next[key] = Boolean($(elId).checked);
        applyUiLayout(next, false);
      });
    });

    document.querySelectorAll('.layout-preset-btn').forEach((btn) => {
      btn.addEventListener('click', () => {
        const p = btn.dataset.layoutPreset;
        const target = (p === 'reset' || p === 'standard')
          ? UI_LAYOUT_PRESETS.standard
          : (UI_LAYOUT_PRESETS[p] || UI_LAYOUT_PRESETS.standard);
        applyUiLayout(target, false);
        fillUiLayoutForm();
      });
    });
  }
  bindUiLayoutControls();
  let scanDebounce = null;

  function switchSettingsPane(name) {
    document.querySelectorAll('.s-nav-btn').forEach((b) => b.classList.toggle('active', b.dataset.spane === name));
    document.querySelectorAll('.s-pane').forEach((p) => p.classList.toggle('active', p.id === `spane-${name}`));
    $('settingsPaneTitle').textContent = getPaneTitle(name);
  }

  function bindSliderLabel(rngId, valId, digits) {
    const rng = $(rngId);
    const upd = () => ($(valId).textContent = digits > 0 ? Number(rng.value).toFixed(digits) : rng.value);
    rng.addEventListener('input', upd);
    return upd;
  }
  const sliderUpdaters = [
    bindSliderLabel('rngTemp', 'valTemp', 2),
    bindSliderLabel('rngTopP', 'valTopP', 2),
    bindSliderLabel('rngTopK', 'valTopK', 0),
    bindSliderLabel('rngMinP', 'valMinP', 2),
    bindSliderLabel('rngRepPen', 'valRepPen', 2),
    bindSliderLabel('rngPresPen', 'valPresPen', 2),
    bindSliderLabel('rngFreqPen', 'valFreqPen', 2),
    bindSliderLabel('rngDryMult', 'valDryMult', 2)
  ];

  function getMaxTokensInputVal() {
    const raw = Number($('numMaxTok')?.value || $('rngMaxTok')?.value || 32768);
    return Number.isFinite(raw) && raw >= 256 ? Math.round(raw) : 32768;
  }

  function setMaxTokensInputs(val) {
    const clean = Math.max(256, Math.round(Number(val) || 32768));
    if ($('numMaxTok')) $('numMaxTok').value = String(clean);
    if ($('rngMaxTok')) $('rngMaxTok').value = String(Math.min(65536, Math.max(1024, clean)));
  }

  const CTX_PRESETS = new Set([65536, 131072, 262144, 393216, 524288, 1048576]);
  let ctxCustomMode = false;

  function syncCtxChipsAndLabel(forceCustom = null) {
    if (forceCustom !== null) ctxCustomMode = Boolean(forceCustom);
    const val = Number($('numCtxSize')?.value || 65536);
    const isCustom = !CTX_PRESETS.has(val) || ctxCustomMode;
    if ($('ctxSizeHuman')) {
      $('ctxSizeHuman').textContent = val >= 1048576
        ? `${(val / 1048576).toFixed(2).replace(/\.?0+$/, '')}M`
        : `${Math.round(val / 1024)}K`;
    }
    document.querySelectorAll('.ctx-chip[data-ctx]').forEach((ch) => {
      if (ch.dataset.ctx === 'custom') {
        ch.classList.toggle('active', isCustom);
      } else {
        ch.classList.toggle('active', !isCustom && Number(ch.dataset.ctx) === val);
      }
    });
    const customBox = $('ctxCustomInline');
    const customInput = $('numCtxCustomK');
    if (customBox) customBox.classList.toggle('hidden', !isCustom);
    if (isCustom && customInput && document.activeElement !== customInput) {
      customInput.value = String(Math.max(4, Math.round(val / 1024)));
    }
  }

  function syncFitModeUI() {
    const manual = $('selFitMode')?.value === 'manual';
    $('grpFitTarget')?.classList.toggle('hidden', manual);
    $('grpGpuLayers')?.classList.toggle('hidden', !manual);
  }

  function updateCmdPreview() {
    const box = $('cmdPreviewBox');
    if (!box) return;
    const args = [
      'llama-server.exe',
      '-m', appConfig?.modelPath ? `"${appConfig.modelPath}"` : '"<model.gguf>"'
    ];
    if ($('selFitMode')?.value === 'manual') {
      args.push('--fit', 'off', '-ngl', $('inpGpuLayers')?.value.trim() || 'all');
    } else {
      args.push('--fit', 'on', '--fit-target', $('numFitTarget')?.value || '1024');
    }
    args.push('-c', $('numCtxSize')?.value || '65536', '-np', '1');
    args.push('-t', $('numThreads')?.value || '8');
    if (Number($('numThreadsBatch')?.value || 0) > 0) args.push('-tb', $('numThreadsBatch').value);
    const bVal = Number($('selBatchSize')?.value || 2048);
    const ubVal = Math.min(bVal, Number($('selUbatchSize')?.value || 512));
    args.push('-b', bVal, '-ub', ubVal);
    args.push('-fa', $('chkFlashAttn')?.checked ? 'on' : 'off');
    args.push('-ctk', $('selCacheTypeK')?.value || 'q8_0', '-ctv', $('selCacheTypeV')?.value || 'q8_0');
    if (Number($('numCpuMoe')?.value ?? -1) > 0) args.push('-ncmoe', $('numCpuMoe').value);
    if (Number($('numMoeCacheMiB')?.value || 0) > 0) args.push('--moe-cache-mib', $('numMoeCacheMiB').value);
    if ($('chkKvOffload') && !$('chkKvOffload').checked) args.push('--no-kv-offload');
    if ($('chkMtp')?.checked) args.push('--spec-type', 'draft-mtp', '--spec-draft-n-max', $('selMtpDraftMax')?.value || '1');
    if ($('chkContextShift')?.checked) args.push('--context-shift');
    if ($('chkVision')?.checked && appConfig?.mmprojPath) args.push('--mmproj', `"${appConfig.mmprojPath}"`);
    const extra = ($('inpExtraArgs')?.value || '').trim();
    if (extra) args.push(extra);
    box.textContent = args.join(' ');
  }

  function getRecommendedEngineBackend() {
    const gName = String(latestHardware?.gpuName || '');
    if (/nvidia|geforce|rtx|gtx|quadro|tesla/i.test(gName)) return 'cuda13';
    return 'vulkan';
  }

  async function checkLlamaDirStatus(dir) {
    const el = $('llamaDirStatus');
    if (!el) return;
    const target = (dir || '').trim();
    if (!target) {
      el.textContent = L('⚠️ 请输入或选择一个目录，或直接点击下方按钮一键下载', '⚠️ Enter or choose a folder, or download below');
      el.className = 'scan-summary is-warn';
      return;
    }
    try {
      const r = await fetch(`/api/engine/check?dir=${encodeURIComponent(target)}`).then((x) => x.json());
      if (r.exists) {
        const accel = r.hasCuda ? L('CUDA GPU 加速', 'CUDA GPU') : (r.hasVulkan ? L('Vulkan 加速', 'Vulkan') : L('CPU 模式', 'CPU'));
        el.textContent = L(`✓ 已检测到 llama-server.exe (${accel})`, `✓ Found llama-server.exe (${accel})`);
        el.className = 'scan-summary is-ok';
      } else {
        el.textContent = L('⚠️ 未在该目录找到 llama-server.exe，可点击下方按钮自动下载', '⚠️ llama-server.exe not found here — click below to download');
        el.className = 'scan-summary is-warn';
      }
    } catch {
      el.textContent = L('无法检测引擎目录', 'Unable to check engine directory');
      el.className = 'scan-summary is-warn';
    }
  }

  function updateEngineDownloadUI(d) {
    if (!d) return;
    const active = d.state === 'fetching' || d.state === 'downloading' || d.state === 'extracting';
    const showBar = active || d.state === 'done' || d.state === 'error' || d.state === 'cancelled';
    const pct = Math.max(0, Math.min(100, Number(d.pct || 0)));

    if ($('dlProgressWrap')) {
      $('dlProgressWrap').classList.toggle('hidden', !showBar);
      $('dlProgressFill').style.width = `${pct}%`;
      $('dlStatusText').textContent = d.message || '';
      $('btnDownloadEngine').disabled = active;
      const dlLbl = $('btnDownloadEngine').querySelector('.btn-lbl') || $('btnDownloadEngine');
      dlLbl.textContent = active ? L('下载安装中…', 'Installing…') : L('一键下载 / 更新', 'Download / Update');
      $('btnCancelDownloadEngine').classList.toggle('hidden', !active);
    }

    if ($('heroDlProgressWrap')) {
      $('heroDlProgressWrap').classList.toggle('hidden', !showBar);
      $('heroDlProgressFill').style.width = `${pct}%`;
      $('heroDlStatusText').textContent = d.message || '';
      if ($('btnQuickDownloadEngine')) $('btnQuickDownloadEngine').disabled = active;
      if ($('btnCancelHeroDownload')) $('btnCancelHeroDownload').classList.toggle('hidden', !active);
    }

    if (d.state === 'done') {
      if (d.targetDir && $('inpLlamaDir')) {
        $('inpLlamaDir').value = d.targetDir;
        checkLlamaDirStatus(d.targetDir);
      }
      $('liveStreamHint').textContent = `llama-server.exe 已就绪 (${d.tag || ''})`;
    }
  }

  let llamaDirDebounce = null;
  $('inpLlamaDir').addEventListener('input', (e) => {
    clearTimeout(llamaDirDebounce);
    llamaDirDebounce = setTimeout(() => checkLlamaDirStatus(e.target.value.trim()), 350);
  });

  $('btnBrowseLlamaDir').addEventListener('click', async () => {
    const btn = $('btnBrowseLlamaDir');
    btn.textContent = '等待选择…';
    btn.disabled = true;
    try {
      const r = await pickFolderViaHost('llama', $('inpLlamaDir').value.trim());
      if (!r.cancelled && r.path) {
        $('inpLlamaDir').value = r.path;
        await checkLlamaDirStatus(r.path);
      }
    } finally {
      btn.textContent = '浏览...';
      btn.disabled = false;
    }
  });

  $('btnDownloadEngine').addEventListener('click', async () => {
    const targetDir = $('inpLlamaDir').value.trim();
    const backend = $('selEngineBackend').value || getRecommendedEngineBackend();
    await postJson('/api/engine/download', { targetDir, backend });
  });
  $('btnCancelDownloadEngine').addEventListener('click', () => postJson('/api/engine/download/cancel', {}));
  $('btnQuickDownloadEngine')?.addEventListener('click', async () => {
    const backend = getRecommendedEngineBackend();
    if ($('selEngineBackend')) $('selEngineBackend').value = backend;
    await postJson('/api/engine/download', { targetDir: appConfig?.llamaDir || '', backend });
  });
  $('btnCancelHeroDownload')?.addEventListener('click', () => postJson('/api/engine/download/cancel', {}));
  $('btnOpenEngineDirSettings')?.addEventListener('click', () => openSettings('models'));

  function fillSettingsForm() {
    const c = appConfig;
    const s = c.sampling || {};
    const bindName = c.modelAlias || L('未选择模型', 'No model selected');
    if ($('bindModelNameEngine')) $('bindModelNameEngine').textContent = bindName;
    if ($('bindModelNameSampling')) $('bindModelNameSampling').textContent = bindName;
    $('inpModelsRoot').value = c.modelsRoot || '';
    $('inpLlamaDir').value = c.llamaDir || '';
    $('inpLlamaPort').value = c.llamaPort || 8088;
    $('selAutoStart').value = String(Boolean(c.autoStartEngine));
    if ($('numCtxSize')) $('numCtxSize').value = String(c.ctxSize || 65536);
    if ($('selFitMode')) $('selFitMode').value = c.fitMode || 'auto';
    if ($('numFitTarget')) $('numFitTarget').value = String(c.fitTargetMiB || 1024);
    if ($('inpGpuLayers')) $('inpGpuLayers').value = String(c.nGpuLayers || 'all');
    if ($('numCpuMoe')) $('numCpuMoe').value = String(c.nCpuMoe ?? -1);
    if ($('numMoeCacheMiB')) $('numMoeCacheMiB').value = String(c.moeCacheMiB ?? 0);
    if ($('selCacheTypeK')) $('selCacheTypeK').value = c.cacheTypeK || 'q8_0';
    if ($('selCacheTypeV')) $('selCacheTypeV').value = c.cacheTypeV || c.cacheTypeK || 'q8_0';
    $('numThreads').value = c.threads || 8;
    if ($('numThreadsBatch')) $('numThreadsBatch').value = String(c.threadsBatch ?? 0);
    if ($('selBatchSize')) $('selBatchSize').value = String(c.batchSize || 2048);
    if ($('selUbatchSize')) $('selUbatchSize').value = String(c.ubatchSize || 512);
    if ($('selHistoryRounds')) $('selHistoryRounds').value = String(c.historyRoundsLimit ?? 0);
    $('selIdleSleep').value = String(c.idleSleepMinutes ?? 15);
    $('selCloseAction').value = c.closeAction || 'exit';
    $('chkMtp').checked = Boolean(c.enableMtp);
    if ($('selMtpDraftMax')) $('selMtpDraftMax').value = String(c.mtpDraftMax || 1);
    $('chkFlashAttn').checked = Boolean(c.flashAttn);
    if ($('chkKvOffload')) $('chkKvOffload').checked = c.kvOffload !== false;
    if ($('chkContextShift')) $('chkContextShift').checked = Boolean(c.contextShift);
    if ($('chkAutoCompact')) $('chkAutoCompact').checked = c.autoCompactContext !== false;
    $('chkVision').checked = Boolean(c.enableVision);
    if ($('inpExtraArgs')) $('inpExtraArgs').value = c.extraArgs || '';
    $('selSendShortcut').value = c.sendShortcut || 'enter';
    if ($('selUiLang')) $('selUiLang').value = c.uiLang || window.LP_I18N?.getLang() || 'zh';
    $('selCodeCollapse').value = String(c.autoCollapseCodeLines ?? 18);
    $('rngTemp').value = s.temperature ?? 1.0;
    $('rngTopP').value = s.topP ?? 0.95;
    $('rngTopK').value = s.topK ?? 20;
    $('rngMinP').value = s.minP ?? 0;
    $('rngRepPen').value = s.repeatPenalty ?? 1.0;
    setMaxTokensInputs(s.maxTokens ?? 32768);
    if ($('rngPresPen')) $('rngPresPen').value = s.presencePenalty ?? 0.0;
    if ($('rngFreqPen')) $('rngFreqPen').value = s.frequencyPenalty ?? 0.0;
    if ($('rngDryMult')) $('rngDryMult').value = s.dryMultiplier ?? 0.0;
    if ($('numSeed')) $('numSeed').value = s.seed ?? -1;
    if ($('inpStopSeq')) $('inpStopSeq').value = s.stopSequences || '';
    $('txtSystemPrompt').value = s.systemPrompt || '';
    syncSamplingPresetHighlight();
    ctxCustomMode = !CTX_PRESETS.has(Number(c.ctxSize || 65536));
    syncCtxChipsAndLabel();
    syncFitModeUI();
    sliderUpdaters.forEach((f) => f());
    if (latestHardware) {
      if ($('lblFitTarget')) {
        $('lblFitTarget').textContent = L('GPU 显存余量 (MiB)', 'GPU Headroom (MiB)');
        $('lblFitTarget').title = L(`当前显卡：${latestHardware.gpuName || 'GPU'}`, `GPU: ${latestHardware.gpuName || 'GPU'}`);
      }
      if ($('lblCpuThreads')) {
        $('lblCpuThreads').textContent = L(
          `生成线程 (-t · 物理核心 ${latestHardware.cpuPhysicalCores || 8})`,
          `Threads (-t · ${latestHardware.cpuPhysicalCores || 8} cores)`
        );
      }
    }
    updateDynamicThinkingLabels(Number($('numCtxSize')?.value || 65536), getMaxTokensInputVal());
    updateCmdPreview();
    $('scanSummaryText').textContent = L(`已识别 ${availableModels.length} 个可用模型`, `${availableModels.length} models detected`);
    if ($('aboutModelsCount')) $('aboutModelsCount').textContent = L(`${availableModels.length} 个 (${c.modelsRoot || '未设置'})`, `${availableModels.length} (${c.modelsRoot || 'not set'})`);
    if ($('aboutApiInfo')) $('aboutApiInfo').textContent = `http://127.0.0.1:${c.llamaPort || 8088}/v1`;
    if (latestHardware) {
      if ($('aboutGpuInfo')) {
        const vTotG = latestHardware.vramTotalMiB ? (latestHardware.vramTotalMiB / 1024).toFixed(1) + ' GB VRAM' : L('未检测到独立显存', 'No dedicated VRAM detected');
        $('aboutGpuInfo').textContent = `${latestHardware.gpuName || 'GPU'} (${vTotG})`;
      }
      if ($('aboutCpuRamInfo')) {
        $('aboutCpuRamInfo').textContent = L(
          `${latestHardware.cpuPhysicalCores || '--'} 物理核心 · ${latestHardware.ramTotalGB || '--'} GB RAM`,
          `${latestHardware.cpuPhysicalCores || '--'} cores · ${latestHardware.ramTotalGB || '--'} GB RAM`
        );
      }
    }
    if ($('selEngineBackend')) $('selEngineBackend').value = getRecommendedEngineBackend();
    if ($('chkExposeLocalApi')) $('chkExposeLocalApi').checked = Boolean(c.exposeLocalApi);
    fillUiLayoutForm();
    refreshLocalApiSettingsUI();
    checkLlamaDirStatus(c.llamaDir || '');
    $('settingsSaveHint').textContent = engineStatus.state === 'running'
      ? L('引擎正在运行：若修改了硬件/引擎参数，保存后将自动热重启生效', 'Engine running: hardware/engine changes trigger an automatic restart on save')
      : L('引擎未运行：保存后将在下次发送消息加载模型时生效', 'Engine idle: changes apply on the next model load');
  }

  let settingsSnapshot = null;

  function openSettings(pane = 'models') {
    settingsSnapshot = {
      lang: window.LP_I18N ? window.LP_I18N.getLang() : (appConfig?.uiLang || 'zh'),
      theme: document.documentElement.dataset.theme || localStorage.getItem('lp-theme') || 'dark',
      layout: normalizeUiLayout(currentUiLayout)
    };
    fillSettingsForm();
    syncAppUpdateCardOnOpen();
    switchSettingsPane(pane);
    $('settingsModal').classList.remove('hidden');
  }
  function closeSettings(revert = true) {
    const modal = $('settingsModal');
    if (!modal || modal.classList.contains('hidden')) return;
    if (revert && settingsSnapshot) {
      const snap = settingsSnapshot;
      settingsSnapshot = null;
      const curTheme = document.documentElement.dataset.theme || localStorage.getItem('lp-theme') || 'dark';
      if (snap.theme && curTheme !== snap.theme) {
        applyTheme(snap.theme, false);
      }
      if (snap.layout && JSON.stringify(normalizeUiLayout(currentUiLayout)) !== JSON.stringify(snap.layout)) {
        applyUiLayout(snap.layout, false);
      }
      const curLang = window.LP_I18N ? window.LP_I18N.getLang() : 'zh';
      if (snap.lang && curLang !== snap.lang) {
        applyUiLanguage(snap.lang, false);
      }
    } else {
      settingsSnapshot = null;
    }
    modal.classList.add('hidden');
    if (!appUpdateActive && !(latestUpdateInfo && latestUpdateInfo.hasUpdate)) {
      const card = $('appUpdateCard');
      if (card) card.classList.add('hidden');
    }
  }

  $('btnOpenSettingsTop').addEventListener('click', () => openSettings('models'));
  $('btnOpenSettingsSide').addEventListener('click', () => openSettings('models'));
  $('btnCloseSettings').addEventListener('click', () => closeSettings(true));
  $('btnCancelSettings').addEventListener('click', () => closeSettings(true));
  $('settingsModal').addEventListener('mousedown', (e) => { if (e.target.id === 'settingsModal') closeSettings(true); });
  document.addEventListener('keydown', (e) => { if (e.key === 'Escape') closeSettings(true); });
  document.querySelectorAll('.s-nav-btn').forEach((b) => b.addEventListener('click', () => switchSettingsPane(b.dataset.spane)));

  async function previewScan(root) {
    if (!root) return;
    try {
      const r = await fetch(`/api/models?root=${encodeURIComponent(root)}`).then((x) => x.json());
      $('scanSummaryText').textContent = r.models.length
        ? `已识别 ${r.models.length} 个可用模型：${r.models.slice(0, 3).map((m) => m.name).join('、')}${r.models.length > 3 ? ' 等' : ''}`
        : '该目录下未找到 .gguf 模型文件';
    } catch {}
  }

  $('inpModelsRoot').addEventListener('input', (e) => {
    clearTimeout(scanDebounce);
    scanDebounce = setTimeout(() => previewScan(e.target.value.trim()), 450);
  });

  $('btnBrowseModelsDir').addEventListener('click', async () => {
    const btn = $('btnBrowseModelsDir');
    btn.textContent = '等待选择…';
    btn.disabled = true;
    try {
      const r = await pickFolderViaHost('models', $('inpModelsRoot').value.trim());
      if (!r.cancelled && r.path) {
        $('inpModelsRoot').value = r.path;
        $('scanSummaryText').textContent = r.models?.length
          ? `已识别 ${r.models.length} 个可用模型：${r.models.slice(0, 3).map((m) => m.name).join('、')}${r.models.length > 3 ? ' 等' : ''}`
          : '该目录下未找到 .gguf 模型文件';
      }
    } finally {
      btn.textContent = '浏览...';
      btn.disabled = false;
    }
  });

  $('rngMaxTok').addEventListener('input', () => {
    const v = Number($('rngMaxTok').value);
    if ($('numMaxTok')) $('numMaxTok').value = String(v);
    updateDynamicThinkingLabels(Number($('numCtxSize')?.value || 65536), v);
  });
  $('numMaxTok')?.addEventListener('input', () => {
    const v = getMaxTokensInputVal();
    if ($('rngMaxTok')) $('rngMaxTok').value = String(Math.min(65536, Math.max(1024, v)));
    updateDynamicThinkingLabels(Number($('numCtxSize')?.value || 65536), v);
  });
  $('numCtxSize')?.addEventListener('input', () => {
    ctxCustomMode = !CTX_PRESETS.has(Number($('numCtxSize').value || 0));
    syncCtxChipsAndLabel();
    updateDynamicThinkingLabels(Number($('numCtxSize').value || 65536), getMaxTokensInputVal());
    updateCmdPreview();
  });
  document.querySelectorAll('.ctx-chip[data-ctx]').forEach((chip) => {
    chip.addEventListener('click', () => {
      if (chip.dataset.ctx === 'custom') {
        syncCtxChipsAndLabel(true);
        $('numCtxCustomK')?.focus();
        $('numCtxCustomK')?.select();
        return;
      }
      ctxCustomMode = false;
      if ($('numCtxSize')) $('numCtxSize').value = chip.dataset.ctx;
      syncCtxChipsAndLabel(false);
      updateDynamicThinkingLabels(Number(chip.dataset.ctx), getMaxTokensInputVal());
      updateCmdPreview();
    });
  });
  $('numCtxCustomK')?.addEventListener('input', () => {
    const k = Number($('numCtxCustomK').value);
    if (!Number.isFinite(k) || k < 4) return;
    const tokens = Math.max(2048, Math.round(k * 1024));
    if ($('numCtxSize')) $('numCtxSize').value = String(tokens);
    syncCtxChipsAndLabel(true);
    updateDynamicThinkingLabels(tokens, getMaxTokensInputVal());
    updateCmdPreview();
  });
  $('selFitMode')?.addEventListener('change', () => { syncFitModeUI(); updateCmdPreview(); });
  [
    'numFitTarget', 'inpGpuLayers', 'numCpuMoe', 'numMoeCacheMiB',
    'selCacheTypeK', 'selCacheTypeV', 'selBatchSize', 'selUbatchSize',
    'numThreads', 'numThreadsBatch', 'chkMtp', 'selMtpDraftMax',
    'chkFlashAttn', 'chkKvOffload', 'chkContextShift', 'chkVision', 'inpExtraArgs'
  ].forEach((id) => {
    $(id)?.addEventListener('input', updateCmdPreview);
    $(id)?.addEventListener('change', updateCmdPreview);
  });
  $('btnCopyCmdPreview')?.addEventListener('click', () => {
    const txt = $('cmdPreviewBox')?.textContent || '';
    if (!txt) return;
    navigator.clipboard.writeText(txt);
    const b = $('btnCopyCmdPreview');
    const old = b.textContent;
    b.textContent = L('✓ 已复制', '✓ Copied');
    setTimeout(() => (b.textContent = old), 1200);
  });

  const SAMPLING_PRESETS = {
    precise: { temperature: 0.2, topP: 0.85, topK: 20, minP: 0.05, repeatPenalty: 1.02 },
    balanced: { temperature: 1.0, topP: 0.95, topK: 20, minP: 0.0, repeatPenalty: 1.0 },
    creative: { temperature: 1.15, topP: 0.95, topK: 40, minP: 0.05, repeatPenalty: 1.08 }
  };

  function syncSamplingPresetHighlight() {
    const t = Number($('rngTemp').value);
    const p = Number($('rngTopP').value);
    const k = Number($('rngTopK').value);
    const mp = Number($('rngMinP').value);
    const rp = Number($('rngRepPen').value);
    document.querySelectorAll('.s-preset-btn').forEach((btn) => {
      const cfg = SAMPLING_PRESETS[btn.dataset.preset];
      const match = cfg &&
        Math.abs(t - cfg.temperature) < 0.01 &&
        Math.abs(p - cfg.topP) < 0.01 &&
        k === cfg.topK &&
        Math.abs(mp - cfg.minP) < 0.01 &&
        Math.abs(rp - cfg.repeatPenalty) < 0.01;
      btn.classList.toggle('active', Boolean(match));
    });
  }

  document.querySelectorAll('.s-preset-btn').forEach((btn) => {
    btn.addEventListener('click', () => {
      const cfg = SAMPLING_PRESETS[btn.dataset.preset];
      if (!cfg) return;
      $('rngTemp').value = cfg.temperature;
      $('rngTopP').value = cfg.topP;
      $('rngTopK').value = cfg.topK;
      $('rngMinP').value = cfg.minP;
      $('rngRepPen').value = cfg.repeatPenalty;
      sliderUpdaters.forEach((f) => f());
      syncSamplingPresetHighlight();
    });
  });

  ['rngTemp', 'rngTopP', 'rngTopK', 'rngMinP', 'rngRepPen'].forEach((id) => {
    $(id)?.addEventListener('input', syncSamplingPresetHighlight);
  });

    $('btnExportChats')?.addEventListener('click', () => {
    const blob = new Blob([JSON.stringify(chats, null, 2)], { type: 'application/json;charset=utf-8' });
    const a = document.createElement('a');
    const url = URL.createObjectURL(blob);
    a.href = url;
    a.download = `llamapulse-chats-${new Date().toISOString().slice(0, 10)}.json`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 5000);
  });

  // ================= v1.2.0: Telemetry Export (CSV / JSON) =================
  function collectTelemetryRows(scopeChats) {
    const rows = [];
    for (const c of scopeChats || []) {
      const msgs = Array.isArray(c.messages) ? c.messages : [];
      let turn = 0;
      for (const m of msgs) {
        if (m.role !== 'assistant' || !m.telemetry) continue;
        turn++;
        const t = m.telemetry;
        const promptNew = Number(t.promptTokens ?? 0);
        const cached = Number(t.cachedTokens ?? 0);
        const totalPrompt = promptNew + cached;
        rows.push({
          chatId: c.id || '',
          chatTitle: c.title || '未命名对话',
          turn,
          timestamp: t.ts || m.ts || c.updatedAt || '',
          model: m.model || appConfig?.modelAlias || '',
          promptTokens: promptNew,
          cachedTokens: cached,
          cacheHitPct: totalPrompt > 0 ? Number(((cached / totalPrompt) * 100).toFixed(1)) : Number(t.cacheHitPct ?? 0),
          predictedTokens: Number(t.predictedTokens ?? 0),
          reasoningTokens: Number(t.reasoningTokens ?? 0),
          answerTokens: Number(t.answerTokens ?? 0),
          promptPerSec: Number(t.promptPerSec ?? 0),
          predictedPerSec: Number(t.predictedPerSec ?? 0),
          ttftMs: Number(t.ttftMs ?? 0),
          thinkMs: Number(t.thinkMs ?? 0),
          totalMs: Number(t.totalMs ?? 0),
          mtpAcceptancePct: t.mtpAcceptance ?? null,
          finishReason: t.finishReason || '',
          ctxLimit: Number(t.ctxLimit ?? 0),
          ctxUsedTokens: Number(t.ctxUsedTokens ?? 0)
        });
      }
    }
    return rows;
  }

  function triggerBlobDownload(content, mime, filename) {
    const blob = new Blob([content], { type: mime });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 5000);
  }

  function csvCell(v) {
    let s = v === null || v === undefined ? '' : String(v);
    if (/^[=+\-@\t\r]/.test(s)) s = "'" + s;
    if (/[",\r\n]/.test(s)) return `"${s.replace(/"/g, '""')}"`;
    return s;
  }

  function exportTelemetryCsv(rows, filename) {
    if (!rows.length) {
      $('liveStreamHint').textContent = '暂无可导出的推理遥测记录';
      return;
    }
    const cols = [
      'chatTitle', 'turn', 'timestamp', 'model',
      'promptTokens', 'cachedTokens', 'cacheHitPct',
      'predictedTokens', 'reasoningTokens', 'answerTokens',
      'promptPerSec', 'predictedPerSec', 'ttftMs', 'thinkMs', 'totalMs',
      'mtpAcceptancePct', 'finishReason', 'ctxUsedTokens', 'ctxLimit'
    ];
    const header = cols.join(',');
    const lines = rows.map((r) => cols.map((k) => csvCell(r[k])).join(','));
    triggerBlobDownload('\uFEFF' + [header, ...lines].join('\r\n'), 'text/csv;charset=utf-8', filename);
    $('liveStreamHint').textContent = `已导出 ${rows.length} 条遥测记录 (${filename})`;
  }

  function exportTelemetryJson(rows, filename) {
    if (!rows.length) {
      $('liveStreamHint').textContent = '暂无可导出的推理遥测记录';
      return;
    }
    const avg = (arr) => arr.length ? Number((arr.reduce((a, b) => a + b, 0) / arr.length).toFixed(2)) : 0;
    const mtpVals = rows.map((r) => r.mtpAcceptancePct).filter((v) => typeof v === 'number' && !Number.isNaN(v));
    const payload = {
      exportedAt: new Date().toISOString(),
      appVersion: currentAppVersion,
      hardware: latestHardware ? {
        gpuName: latestHardware.gpuName || '',
        vramTotalMiB: latestHardware.vramTotalMiB || 0,
        cpuName: latestHardware.cpuName || '',
        ramTotalGB: latestHardware.ramTotalGB || 0
      } : null,
      summary: {
        turns: rows.length,
        avgPredictedPerSec: avg(rows.map((r) => r.predictedPerSec).filter((v) => v > 0)),
        avgPromptPerSec: avg(rows.map((r) => r.promptPerSec).filter((v) => v > 0)),
        avgCacheHitPct: avg(rows.map((r) => r.cacheHitPct)),
        avgTtftMs: avg(rows.map((r) => r.ttftMs).filter((v) => v > 0)),
        avgMtpAcceptancePct: mtpVals.length ? avg(mtpVals) : null
      },
      records: rows
    };
    triggerBlobDownload(JSON.stringify(payload, null, 2), 'application/json;charset=utf-8', filename);
    $('liveStreamHint').textContent = `已导出 ${rows.length} 条遥测记录 (${filename})`;
  }

  $('btnExportTeleCsv')?.addEventListener('click', () => {
    const cur = getCurrentChat();
    exportTelemetryCsv(collectTelemetryRows(cur ? [cur] : []), `llamapulse-telemetry-chat-${new Date().toISOString().slice(0, 10)}.csv`);
  });
  $('btnExportTeleJson')?.addEventListener('click', () => {
    const cur = getCurrentChat();
    exportTelemetryJson(collectTelemetryRows(cur ? [cur] : []), `llamapulse-telemetry-chat-${new Date().toISOString().slice(0, 10)}.json`);
  });
  $('btnExportAllTeleCsv')?.addEventListener('click', () => {
    exportTelemetryCsv(collectTelemetryRows(chats), `llamapulse-telemetry-all-${new Date().toISOString().slice(0, 10)}.csv`);
  });
  $('btnExportAllTeleJson')?.addEventListener('click', () => {
    exportTelemetryJson(collectTelemetryRows(chats), `llamapulse-telemetry-all-${new Date().toISOString().slice(0, 10)}.json`);
  });

  // ================= v1.2.0: Local OpenAI API Key UI =================
  function refreshLocalApiSettingsUI() {
    const chk = $('chkExposeLocalApi');
    const box = $('localApiDetailBox');
    if (!chk || !box) return;
    const on = Boolean(chk.checked);
    box.classList.toggle('hidden', !on);
    const port = Number($('inpLlamaPort')?.value || appConfig?.llamaPort || 8088);
    const baseUrl = `http://127.0.0.1:${port}/v1`;
    const key = appConfig?.localApiKey || '（保存设置后自动生成）';
    if ($('inpLocalApiBaseUrl')) $('inpLocalApiBaseUrl').value = baseUrl;
    if ($('inpLocalApiKey')) $('inpLocalApiKey').value = key;
    if ($('localApiExampleCode')) {
      const model = appConfig?.modelAlias || 'local-model';
      const dispKey = appConfig?.localApiKey || '<YOUR_LOCAL_API_KEY>';
      $('localApiExampleCode').textContent =
`# curl
curl ${baseUrl}/chat/completions \\
  -H "Authorization: Bearer ${dispKey}" \\
  -H "Content-Type: application/json" \\
  -d '{"model":"${model}","messages":[{"role":"user","content":"你好"}]}'

# Python (pip install openai)
from openai import OpenAI
client = OpenAI(base_url="${baseUrl}", api_key="${dispKey}")
resp = client.chat.completions.create(model="${model}", messages=[{"role":"user","content":"你好"}])
print(resp.choices[0].message.content)`;
    }
  }

  $('chkExposeLocalApi')?.addEventListener('change', refreshLocalApiSettingsUI);
  $('inpLlamaPort')?.addEventListener('input', refreshLocalApiSettingsUI);
  $('btnToggleApiKeyVis')?.addEventListener('click', () => {
    const inp = $('inpLocalApiKey');
    const btn = $('btnToggleApiKeyVis');
    if (!inp || !btn) return;
    const show = inp.type === 'password';
    inp.type = show ? 'text' : 'password';
    btn.textContent = show ? '隐藏' : '显示';
  });
  $('btnCopyLocalApiUrl')?.addEventListener('click', () => {
    const val = $('inpLocalApiBaseUrl')?.value || '';
    if (!val) return;
    navigator.clipboard.writeText(val);
    const b = $('btnCopyLocalApiUrl');
    const old = b.textContent;
    b.textContent = '已复制';
    setTimeout(() => (b.textContent = old), 1200);
  });
  $('btnCopyLocalApiKey')?.addEventListener('click', () => {
    const val = appConfig?.localApiKey || '';
    if (!val) return;
    navigator.clipboard.writeText(val);
    const b = $('btnCopyLocalApiKey');
    const old = b.textContent;
    b.textContent = '已复制';
    setTimeout(() => (b.textContent = old), 1200);
  });
  $('btnRotateLocalApiKey')?.addEventListener('click', async () => {
    if (!await lpConfirm(L('确定重置 API Key？使用旧密钥的外部工具需要同步更新。', 'Rotate API key? External apps using the old key will need to update.'), { title: L('重置 API Key', 'Rotate API Key'), confirmText: L('重置', 'Rotate'), danger: true })) return;
    const r = await postJson('/api/local-api/rotate-key', {});
    if (r && r.ok && r.config) {
      appConfig = r.config;
      refreshLocalApiSettingsUI();
      $('settingsSaveHint').textContent = r.needsRestart ? '已生成新密钥，正在热重启引擎生效…' : '已生成并保存新密钥';
    }
  });

  // ================= v1.2.0: Model Hub (Search, Fit Recommend & Resumable Download) =================
  let hubLoadedOnce = false;
  let hubRepos = [];
  let hubSelectedRepo = null;
  let hubCurrentFilesData = null;

  function fmtNumCompact(n) {
    n = Number(n) || 0;
    if (n >= 1000000) return (n / 1000000).toFixed(1) + 'M';
    if (n >= 1000) return (n / 1000).toFixed(1) + 'K';
    return String(n);
  }

  function fmtEta(sec) {
    sec = Number(sec);
    if (!Number.isFinite(sec) || sec < 0) return '计算中';
    if (sec < 60) return `${Math.round(sec)}s`;
    if (sec < 3600) return `${Math.floor(sec / 60)}m ${Math.round(sec % 60)}s`;
    return `${Math.floor(sec / 3600)}h ${Math.floor((sec % 3600) / 60)}m`;
  }

  function applyUiLanguage(lang, persist = false) {
    const next = (String(lang || '').toLowerCase() === 'en') ? 'en' : 'zh';
    if (window.LP_I18N) window.LP_I18N.setLang(next, persist);
    if (persist && appConfig) appConfig.uiLang = next;
    if ($('selUiLang')) $('selUiLang').value = next;

    const curTheme = document.documentElement.dataset.theme || localStorage.getItem('lp-theme') || 'dark';
    renderThemePickers();
    syncThemeGalleryToggleBtn();
    applyTheme(curTheme, false);
    if (appConfig) applyComposerFromConfig();
    updateEngineUI(engineStatus);
    if (latestHardware) updateHardwareUI(latestHardware);
    updateQuotaUI();
    if (availableModels.length) populateModels(availableModels);
    renderChatList();
    if (!isStreaming) renderCurrentChat();
    if (!$('tokenStatsView')?.classList.contains('hidden')) renderTokenStats();
    if (!$('modelHubView')?.classList.contains('hidden')) {
      refreshHubHwHint();
      renderHubRepos();
      renderHubQuants();
    }
    if (!$('settingsModal')?.classList.contains('hidden')) {
      const activeBtn = document.querySelector('.s-nav-btn.active');
      const paneName = activeBtn ? activeBtn.dataset.spane : 'models';
      $('settingsPaneTitle').textContent = getPaneTitle(paneName);
      renderTeleOrderList();
      syncAppUpdateCardOnOpen();
    }
    syncAllCustomSelects();
    if (persist) {
      postJson('/api/config', { uiLang: next }).catch(() => {});
    }
  }

  $('selUiLang')?.addEventListener('change', () => {
    applyUiLanguage($('selUiLang').value, false);
  });

  function refreshHubHwHint() {
    const el = $('mhHwHint');
    if (!el) return;
    const gpu = latestHardware?.gpuName || 'GPU';
    const vramG = latestHardware?.vramTotalMiB ? (latestHardware.vramTotalMiB / 1024).toFixed(1) : '--';
    const ramG = latestHardware?.ramTotalGB ? Number(latestHardware.ramTotalGB).toFixed(1) : '--';
    el.textContent = L(
      `当前硬件：${gpu} (${vramG} GB VRAM) + ${ramG} GB RAM · 自动标出最适配量化版本 · 支持断点续传与 SHA-256 校验`,
      `Hardware: ${gpu} (${vramG} GB VRAM) + ${ramG} GB RAM · Highlights best-fit quantizations · Resumable + SHA-256`
    );
  }

  function renderHubRepos() {
    const list = $('mhRepoList');
    if (!list) return;
    $('mhRepoCount').textContent = String(hubRepos.length);
    if (!hubRepos.length) {
      list.innerHTML = `<div class="mh-empty">${L('未找到匹配的 GGUF 模型仓库，可尝试切换下载源或更换关键词', 'No matching GGUF repos found — try another mirror or keyword')}</div>`;
      return;
    }
    list.innerHTML = hubRepos.map((r, i) => {
      const active = hubSelectedRepo && hubSelectedRepo.repoId === r.repoId;
      const arch = r.architecture ? `<span>${L('架构', 'Arch')}: ${escapeHtml(r.architecture)}</span>` : '';
      return `<div class="mh-repo-item ${active ? 'active' : ''}" data-idx="${i}">
        <div class="mh-repo-id">${escapeHtml(r.repoId)}</div>
        <div class="mh-repo-meta">
          <span>↓ ${fmtNumCompact(r.downloads)}</span>
          <span>★ ${fmtNumCompact(r.likes)}</span>
          ${arch}
        </div>
      </div>`;
    }).join('');

    list.querySelectorAll('.mh-repo-item').forEach((el) => {
      el.addEventListener('click', () => {
        const repo = hubRepos[Number(el.dataset.idx)];
        if (repo) selectHubRepo(repo);
      });
    });
  }

  let hubSearchSeq = 0;
  let hubFilesSeq = 0;

  async function runHubSearch() {
    const seq = ++hubSearchSeq;
    const source = $('selHubSource')?.value || 'modelscope';
    const q = ($('inpHubQuery')?.value || '').trim() || 'GGUF';
    const list = $('mhRepoList');
    const btn = $('btnHubSearch');
    if (btn) { btn.disabled = true; btn.textContent = L('搜索中…', 'Searching…'); }
    if (list) list.innerHTML = `<div class="mh-empty">${L('正在检索模型仓库...', 'Searching repositories...')}</div>`;
    try {
      const r = await fetch(`/api/hub/search?source=${encodeURIComponent(source)}&q=${encodeURIComponent(q)}`).then((x) => x.json());
      if (seq !== hubSearchSeq) return;
      if (!r || !r.ok) throw new Error((r && r.error) || L('搜索失败', 'Search failed'));
      hubRepos = Array.isArray(r.models) ? r.models : [];
      hubSelectedRepo = null;
      renderHubRepos();
      if (hubRepos.length > 0) selectHubRepo(hubRepos[0]);
    } catch (err) {
      if (seq !== hubSearchSeq) return;
      hubRepos = [];
      $('mhRepoCount').textContent = '0';
      if (list) list.innerHTML = `<div class="mh-empty">${L('搜索失败：', 'Search failed: ')}${escapeHtml(err.message)}<br/>${L('若选择 Hugging Face 超时，建议切换至 ModelScope 魔搭或 HF-Mirror。', 'If Hugging Face times out, try switching mirror.')}</div>`;
    } finally {
      if (seq === hubSearchSeq && btn) { btn.disabled = false; btn.textContent = L('搜索模型', 'Search'); }
    }
  }

  async function selectHubRepo(repo) {
    const seq = ++hubFilesSeq;
    hubSelectedRepo = repo;
    renderHubRepos();
    const titleEl = $('mhSelectedRepoTitle');
    const hintEl = $('mhSelectedRepoHint');
    const qList = $('mhQuantList');
    const mmBar = $('mhMmprojBar');
    if (titleEl) titleEl.textContent = repo.repoId;
    if (hintEl) hintEl.textContent = L('读取文件列表中…', 'Loading files…');
    if (qList) qList.innerHTML = `<div class="mh-empty">${L('正在拉取仓库文件与计算显存适配推荐...', 'Fetching files and computing VRAM fit...')}</div>`;
    if (mmBar) mmBar.classList.add('hidden');

    try {
      const r = await fetch(`/api/hub/files?source=${encodeURIComponent(repo.source)}&repo=${encodeURIComponent(repo.repoId)}`).then((x) => x.json());
      if (seq !== hubFilesSeq) return;
      if (!r || !r.ok || !r.data) throw new Error((r && r.error) || L('获取文件列表失败', 'Failed to list files'));
      hubCurrentFilesData = r.data;
      const quants = r.data.quants || [];
      const mmFiles = r.data.mmprojFiles || [];
      if (hintEl) hintEl.textContent = L(`共 ${quants.length} 个量化版本`, `${quants.length} quantizations`);
      if (mmFiles.length > 0 && mmBar) {
        mmBar.classList.remove('hidden');
        if ($('mhMmprojName')) $('mhMmprojName').textContent = `${mmFiles[0].name} (${Number(mmFiles[0].sizeGB) || 0} GB)`;
      }
      renderHubQuants();
    } catch (err) {
      if (seq !== hubFilesSeq) return;
      if (hintEl) hintEl.textContent = L('加载失败', 'Load failed');
      if (qList) qList.innerHTML = `<div class="mh-empty">${L('读取仓库文件失败：', 'Failed to load repo files: ')}${escapeHtml(err.message)}</div>`;
    }
  }

  let activeHubDownload = { state: 'idle', repoId: '', quantName: '', pct: 0, queue: [] };

  function getQueueSignature(q) {
    if (!Array.isArray(q) || !q.length) return '';
    return q.map((item) => `${item.id || ''}:${item.repoId || ''}:${item.quantName || ''}`).join('|');
  }

  function renderHubQueue(queue) {
    const wrap = $('mhQueueWrap');
    const titleEl = $('mhQueueTitle');
    const listEl = $('mhQueueList');
    if (!wrap || !listEl) return;
    const arr = Array.isArray(queue) ? queue : [];
    if (!arr.length) {
      wrap.classList.add('hidden');
      listEl.innerHTML = '';
      if (titleEl) titleEl.textContent = L('等待队列 (0)', 'Queue (0)');
      return;
    }
    wrap.classList.remove('hidden');
    if (titleEl) titleEl.textContent = L(`等待队列 (${arr.length})`, `Queue (${arr.length})`);
    listEl.innerHTML = arr.map((item, idx) => `
      <div class="mh-queue-item">
        <span class="mh-queue-idx">#${idx + 1}</span>
        <span class="mh-queue-name" title="${escapeHtml(item.repoId)} (${escapeHtml(item.quantName)})">${escapeHtml(item.repoId)} (${escapeHtml(item.quantName)})</span>
        <button type="button" class="mh-queue-rm" data-qid="${escapeHtml(item.id)}">${L('移除', 'Remove')}</button>
      </div>
    `).join('');
    listEl.querySelectorAll('.mh-queue-rm').forEach((btn) => {
      btn.addEventListener('click', async () => {
        const res = await postJson('/api/hub/queue/remove', { id: btn.dataset.qid });
        if (res && Array.isArray(res.queue)) {
          activeHubDownload.queue = res.queue;
          renderHubQueue(res.queue);
          renderHubQuants();
        }
      });
    });
  }

  function renderHubQuants() {
    const qList = $('mhQuantList');
    if (!qList || !hubCurrentFilesData) return;
    const quants = hubCurrentFilesData.quants || [];
    if (!quants.length) {
      qList.innerHTML = `<div class="mh-empty">${L('该仓库未发现可用的 .gguf 主权重文件', 'No .gguf weight files found in this repo')}</div>`;
      return;
    }
    const isAnyDownloading = activeHubDownload.state === 'downloading';
    const queue = Array.isArray(activeHubDownload.queue) ? activeHubDownload.queue : [];
    qList.innerHTML = quants.map((q, i) => {
      const shardTxt = q.shardCount > 1 ? L(` · ${q.shardCount} 分片`, ` · ${q.shardCount} shards`) : '';
      const recBadge = q.recommended ? `<span class="mh-rec-star">${L('★ 最适配本机', '★ Best Fit')}</span>` : '';
      const fitCls = `mh-fit-${escapeHtml(q.fitTier || 'hybrid_ok')}`;
      const fitLabelText = isEnLang()
        ? ({ vram_full: 'Full VRAM', hybrid_ok: 'Hybrid GPU+RAM', ram_heavy: 'RAM Heavy', too_large: 'Too Large' }[q.fitTier] || q.fitLabel)
        : q.fitLabel;
      const isThisDownloading = isAnyDownloading &&
        activeHubDownload.repoId === hubCurrentFilesData.repoId &&
        activeHubDownload.quantName === q.quant;
      const qPos = queue.findIndex((item) => item.repoId === hubCurrentFilesData.repoId && item.quantName === q.quant);
      let btnText;
      let btnCls;
      let btnDisabled = false;
      let btnTitle = '';
      if (isThisDownloading) {
        btnText = L('下载中…', 'Downloading…');
        btnCls = 'btn-subtle mh-dl-btn is-downloading';
        btnDisabled = true;
      } else if (qPos >= 0) {
        btnText = L(`排队中 #${qPos + 1}`, `Queued #${qPos + 1}`);
        btnCls = 'btn-subtle mh-dl-btn is-queued';
        btnDisabled = true;
      } else if (q.installed) {
        btnText = L('已下载', 'Installed');
        btnCls = 'btn-subtle mh-dl-btn';
        btnDisabled = true;
      } else if (isAnyDownloading) {
        btnText = L('+ 加入队列', '+ Queue');
        btnCls = 'btn-subtle mh-dl-btn';
        btnTitle = ` title="${L('当前模型完成后将自动按顺序全速下载', 'Will auto-download after the current task finishes')}"`;
      } else {
        btnText = q.hasPartial ? L('断点续传', 'Resume') : L('下载', 'Download');
        btnCls = q.recommended ? 'btn-solid mh-dl-btn' : 'btn-subtle mh-dl-btn';
      }
      return `<div class="mh-quant-item ${q.recommended ? 'is-rec' : ''}">
        <div class="mh-quant-info">
          <div class="mh-quant-title">
            <span>${escapeHtml(q.quant)}</span>
            <span class="mh-fit-badge ${fitCls}">${escapeHtml(fitLabelText)}</span>
            ${recBadge}
          </div>
          <div class="mh-quant-sub">${Number(q.sizeGB) || 0} GB${escapeHtml(shardTxt)} · ${escapeHtml(q.key)}</div>
        </div>
        <button type="button" class="${btnCls}" data-qidx="${i}" ${btnDisabled ? 'disabled' : ''}${btnTitle}>${btnText}</button>
      </div>`;
    }).join('');

    qList.querySelectorAll('.mh-dl-btn').forEach((btn) => {
      btn.addEventListener('click', () => startHubDownload(quants[Number(btn.dataset.qidx)]));
    });
  }

  async function startHubDownload(quantItem) {
    if (!quantItem || !hubCurrentFilesData) return;
    const files = [...(quantItem.files || [])];
    const mmFiles = hubCurrentFilesData.mmprojFiles || [];
    if (mmFiles.length > 0 && $('chkHubIncludeMmproj')?.checked && !mmFiles[0].installed) {
      files.push({
        name: mmFiles[0].name,
        pathInRepo: mmFiles[0].pathInRepo,
        url: mmFiles[0].url,
        size: mmFiles[0].size,
        sha256: mmFiles[0].sha256 || '',
        isMmproj: true
      });
    }
    const wasDownloading = activeHubDownload.state === 'downloading';
    const prevDownload = { ...activeHubDownload, queue: [...(activeHubDownload.queue || [])] };
    if (!wasDownloading) {
      activeHubDownload = {
        ...activeHubDownload,
        state: 'downloading',
        repoId: hubCurrentFilesData.repoId,
        quantName: quantItem.quant,
        pct: 0
      };
      renderHubQuants();
    }
    const r = await postJson('/api/hub/download', {
      source: hubCurrentFilesData.source,
      repoId: hubCurrentFilesData.repoId,
      quantName: quantItem.quant,
      files
    });
    if (!r || r.ok === false) {
      activeHubDownload = prevDownload;
      renderHubQuants();
      $('liveStreamHint').textContent = (r && r.error) || L('启动下载失败', 'Failed to start download');
      return;
    }
    if (Array.isArray(r.queue)) {
      activeHubDownload.queue = r.queue;
      renderHubQueue(r.queue);
    }
    if (r.queued) {
      renderHubQuants();
      $('liveStreamHint').textContent = r.alreadyQueued
        ? L('该模型已在下载队列中', 'Already in download queue')
        : L(`已加入下载队列: ${hubCurrentFilesData.repoId} (${quantItem.quant})`, `Added to download queue: ${hubCurrentFilesData.repoId} (${quantItem.quant})`);
    }
  }

  let hubActiveTab = 'discover';

  function setHubTab(tab) {
    hubActiveTab = tab === 'local' ? 'local' : 'discover';
    document.querySelectorAll('#mhMainTabs .ts-tab').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.mhtab === hubActiveTab);
    });
    $('mhDiscoverPane')?.classList.toggle('hidden', hubActiveTab !== 'discover');
    $('mhLocalPane')?.classList.toggle('hidden', hubActiveTab !== 'local');
    if (hubActiveTab === 'local') loadLocalModelsManager();
  }

  async function loadLocalModelsManager() {
    const listEl = $('mhLocalModelList');
    const partCard = $('mhPartialCard');
    const partList = $('mhPartialList');
    const summaryEl = $('mhLocalSummary');
    if (listEl) listEl.innerHTML = `<div class="mh-empty">${L('正在扫描本地模型...', 'Scanning local models...')}</div>`;
    try {
      const r = await fetch('/api/models/local').then((x) => x.json());
      if (!r || !r.ok) throw new Error((r && r.error) || L('读取失败', 'Failed to scan'));
      const models = Array.isArray(r.models) ? r.models : [];
      const partials = Array.isArray(r.partials) ? r.partials : [];
      const loadedPath = (r.loadedModelPath || '').toLowerCase();
      const selectedPath = (r.selectedModelPath || '').toLowerCase();
      const isEngineActive = r.engineState === 'running' || r.engineState === 'loading';

      if ($('mhLocalCountBadge')) $('mhLocalCountBadge').textContent = String(models.length);
      populateModels(models);

      const totalGB = models.reduce((acc, m) => acc + (Number(m.sizeGB) || 0) + (Number(m.mmprojSizeGB) || 0), 0);
      const partGB = partials.reduce((acc, p) => acc + (Number(p.sizeGB) || 0), 0);
      if (summaryEl) {
        const rootTxt = r.modelsRoot ? ` · ${r.modelsRoot}` : '';
        const partTxt = partials.length > 0 ? L(` · 另有 ${partials.length} 个未完成分片 (${partGB.toFixed(2)} GB)`, ` · ${partials.length} partial (${partGB.toFixed(2)} GB)`) : '';
        summaryEl.textContent = L(`共 ${models.length} 个模型，约 ${totalGB.toFixed(2)} GB${partTxt}${rootTxt}`, `${models.length} models, ~${totalGB.toFixed(2)} GB${partTxt}${rootTxt}`);
      }

      if (listEl) {
        if (!models.length) {
          listEl.innerHTML = `<div class="mh-empty">${L('当前模型目录下暂无已下载的 GGUF 模型', 'No GGUF models found in your models folder')}</div>`;
        } else {
          listEl.innerHTML = models.map((m, i) => {
            const pLow = (m.path || '').toLowerCase();
            const isLoaded = isEngineActive && loadedPath && pLow === loadedPath;
            const isSel = selectedPath && pLow === selectedPath;
            const parsed = parseModelName(m.name || '');
            const statusBadge = isLoaded
              ? `<span class="mh-status-pill is-running">${L('运行中', 'Loaded')}</span>`
              : (isSel ? `<span class="mh-status-pill is-selected">${L('当前选中', 'Selected')}</span>` : '');
            const mmTxt = m.mmprojName ? L(` · 视觉: ${m.mmprojName} (${Number(m.mmprojSizeGB) || 0} GB)`, ` · Vision: ${m.mmprojName} (${Number(m.mmprojSizeGB) || 0} GB)`) : '';
            const shardTxt = (Number(m.shardCount) || 1) > 1 ? L(` · ${Number(m.shardCount)} 分片`, ` · ${Number(m.shardCount)} shards`) : '';
            const folderTxt = m.folderRel ? `${m.folderRel}` : (m.path || '');
            return `<div class="mh-local-item">
              <div class="mh-local-info">
                <div class="mh-local-title">
                  <span>${escapeHtml(parsed.shortName || m.name)}</span>
                  ${parsed.quant ? `<span class="ag-opt-tag">${escapeHtml(parsed.quant)}</span>` : ''}
                  ${statusBadge}
                </div>
                <div class="mh-local-meta">${Number(m.sizeGB) || 0} GB${escapeHtml(shardTxt)}${escapeHtml(mmTxt)} · ${escapeHtml(folderTxt)}</div>
              </div>
              <div class="mh-local-actions">
                <button type="button" class="btn-subtle mh-use-local-btn" data-lidx="${i}">${L('使用', 'Use')}</button>
                <button type="button" class="btn-subtle mh-btn-danger mh-del-local-btn" data-lidx="${i}">${L('🗑 删除', '🗑 Delete')}</button>
              </div>
            </div>`;
          }).join('');

          listEl.querySelectorAll('.mh-use-local-btn').forEach((btn) => {
            btn.addEventListener('click', async () => {
              const m = models[Number(btn.dataset.lidx)];
              if (!m) return;
              await selectModel(m);
              setCenterView('chat');
            });
          });
          listEl.querySelectorAll('.mh-del-local-btn').forEach((btn) => {
            btn.addEventListener('click', async () => {
              const m = models[Number(btn.dataset.lidx)];
              if (!m) return;
              const sizeInfo = `${Number(m.sizeGB) || 0} GB${m.mmprojName ? L(` + 视觉文件 ${Number(m.mmprojSizeGB) || 0} GB（若无其他模型共用将一并删除）`, ` + vision file ${Number(m.mmprojSizeGB) || 0} GB (if unused)`) : ''}`;
              const warnLoaded = (isEngineActive && loadedPath && (m.path || '').toLowerCase() === loadedPath)
                ? L('\n（该模型当前正在运行中，删除前会自动释放显存并停止引擎。）', '\n(This model is currently loaded and will be unloaded first.)')
                : '';
              const ok = await lpConfirm(L(`确定永久删除模型「${m.name}」吗？\n预计释放：${sizeInfo}${warnLoaded}\n此操作无法撤销。`, `Permanently delete "${m.name}"?\nSpace to free: ${sizeInfo}${warnLoaded}\nThis cannot be undone.`), { title: L('删除本地模型', 'Delete Local Model'), confirmText: L('确认删除', 'Delete'), danger: true });
              if (!ok) return;
              btn.disabled = true;
              const res = await postJson('/api/models/delete', { path: m.path, deleteMmproj: true });
              if (!res || res.ok === false) {
                btn.disabled = false;
                await lpAlert((res && res.error) || L('删除失败', 'Delete failed'), { title: L('删除失败', 'Delete Failed'), danger: true });
                return;
              }
              if ($('liveStreamHint')) $('liveStreamHint').textContent = L(`已删除 ${m.name}，释放 ${Number(res.freedGB) || 0} GB`, `Deleted ${m.name}, freed ${Number(res.freedGB) || 0} GB`);
              if (Array.isArray(res.models)) populateModels(res.models);
              loadLocalModelsManager();
              if (hubSelectedRepo) selectHubRepo(hubSelectedRepo);
            });
          });
        }
      }

      if (partCard && partList) {
        if (!partials.length) {
          partCard.classList.add('hidden');
          partList.innerHTML = '';
        } else {
          partCard.classList.remove('hidden');
          partList.innerHTML = partials.map((p, i) => `
            <div class="mh-local-item">
              <div class="mh-local-info">
                <div class="mh-local-title">
                  <span>${escapeHtml(p.name)}</span>
                  <span class="mh-status-pill is-part">${L('未完成', 'Partial')}</span>
                </div>
                <div class="mh-local-meta">${Number(p.sizeGB) || 0} GB${p.lastWrite ? ` · ${escapeHtml(p.lastWrite)}` : ''} · ${escapeHtml(p.relPath || p.path)}</div>
              </div>
              <div class="mh-local-actions">
                <button type="button" class="btn-subtle mh-btn-danger mh-del-part-btn" data-pidx="${i}">${L('🗑 删除断点', '🗑 Delete')}</button>
              </div>
            </div>
          `).join('');
          partList.querySelectorAll('.mh-del-part-btn').forEach((btn) => {
            btn.addEventListener('click', async () => {
              const p = partials[Number(btn.dataset.pidx)];
              if (!p) return;
              if (!await lpConfirm(L(`确定删除未完成断点文件「${p.name}」吗？（释放 ${Number(p.sizeGB) || 0} GB）`, `Delete partial file "${p.name}"? (frees ${Number(p.sizeGB) || 0} GB)`), { title: L('删除断点文件', 'Delete Partial File'), confirmText: L('删除', 'Delete'), danger: true })) return;
              btn.disabled = true;
              const res = await postJson('/api/hub/download/discard', { path: p.path });
              if (!res || res.ok === false) {
                btn.disabled = false;
                await lpAlert((res && res.error) || L('删除失败', 'Delete failed'), { title: L('删除失败', 'Delete Failed'), danger: true });
                return;
              }
              if ($('liveStreamHint')) $('liveStreamHint').textContent = L(`已删除断点文件，释放 ${Number(res.freedGB) || 0} GB`, `Deleted partial file, freed ${Number(res.freedGB) || 0} GB`);
              loadLocalModelsManager();
              if (hubSelectedRepo) selectHubRepo(hubSelectedRepo);
            });
          });
        }
      }
    } catch (err) {
      if (listEl) listEl.innerHTML = `<div class="mh-empty">${L('扫描本地模型失败：', 'Failed to scan local models: ')}${escapeHtml(err.message)}</div>`;
    }
  }

  function updateModelDownloadUI(d) {
    const card = $('mhDownloadCard');
    if (!card) return;
    const prevState = activeHubDownload.state;
    const prevKey = `${activeHubDownload.repoId}|${activeHubDownload.quantName}`;
    const prevQSig = getQueueSignature(activeHubDownload.queue);
    const nextQueue = (d && Array.isArray(d.queue)) ? d.queue : [];

    if (!d || !d.state || d.state === 'idle') {
      activeHubDownload = { state: 'idle', repoId: '', quantName: '', pct: 0, queue: nextQueue };
      renderHubQueue(nextQueue);
      card.classList.toggle('hidden', nextQueue.length === 0);
      if (prevState !== 'idle' || prevQSig !== getQueueSignature(nextQueue)) renderHubQuants();
      return;
    }
    const pct = Math.max(0, Math.min(100, Number(d.pct) || 0));
    activeHubDownload = {
      state: d.state,
      repoId: d.repoId || '',
      quantName: d.quantName || '',
      pct,
      queue: nextQueue
    };
    const nextKey = `${activeHubDownload.repoId}|${activeHubDownload.quantName}`;
    const nextQSig = getQueueSignature(nextQueue);

    card.classList.remove('hidden');
    renderHubQueue(nextQueue);
    const active = d.state === 'downloading';
    const pausedOrErr = d.state === 'cancelled' || d.state === 'error';
    $('mhDlTitle').textContent = d.repoId ? `${d.repoId} (${d.quantName || ''})` : L('模型下载', 'Model Download');
    $('mhDlPctTag').textContent = d.state === 'done' ? L('完成', 'Done') : (d.state === 'error' ? L('失败', 'Failed') : (d.state === 'cancelled' ? L('已暂停', 'Paused') : `${pct}%`));
    $('mhDlFill').style.width = `${d.state === 'done' ? 100 : pct}%`;
    const etaTxt = active && d.etaSec >= 0 ? L(` · 预计剩余 ${fmtEta(d.etaSec)}`, ` · ETA ${fmtEta(d.etaSec)}`) : '';
    $('mhDlMsg').textContent = `${d.message || ''}${etaTxt}`;
    $('btnHubCancelDl')?.classList.toggle('hidden', !active);
    $('btnHubResumeDl')?.classList.toggle('hidden', !(pausedOrErr && d.canResume !== false && d.repoId));
    $('btnHubDiscardDl')?.classList.toggle('hidden', !(pausedOrErr && d.hasPartial !== false));

    if (activeHubDownload.state !== prevState || nextKey !== prevKey || nextQSig !== prevQSig) {
      renderHubQuants();
    }
    if (d.state === 'done') {
      $('liveStreamHint').textContent = d.message || L('模型下载完成', 'Model download complete');
      if (hubSelectedRepo && d.repoId === hubSelectedRepo.repoId) {
        selectHubRepo(hubSelectedRepo);
      }
      if (hubActiveTab === 'local') loadLocalModelsManager();
    } else if (d.state === 'cancelled' && hubActiveTab === 'local') {
      loadLocalModelsManager();
    }
  }

  $('btnHubClearQueue')?.addEventListener('click', async () => {
    const res = await postJson('/api/hub/queue/remove', { id: '*' });
    if (res && Array.isArray(res.queue)) {
      activeHubDownload.queue = res.queue;
      renderHubQueue(res.queue);
      renderHubQuants();
    }
  });

  document.querySelectorAll('#mhMainTabs .ts-tab').forEach((btn) => {
    btn.addEventListener('click', () => setHubTab(btn.dataset.mhtab));
  });
  $('btnRefreshLocalModels')?.addEventListener('click', loadLocalModelsManager);
  $('btnModelHubNav')?.addEventListener('click', () => {
    setCenterView('hub');
    if (hubActiveTab === 'local') loadLocalModelsManager();
  });
  $('btnHubBackToChat')?.addEventListener('click', () => setCenterView('chat'));
  $('btnPopoverOpenHub')?.addEventListener('click', () => {
    closeModelPopover();
    setCenterView('hub');
    if (hubActiveTab === 'local') loadLocalModelsManager();
  });
  $('btnHubSearch')?.addEventListener('click', runHubSearch);
  $('inpHubQuery')?.addEventListener('keydown', (e) => {
    if (e.key === 'Enter') runHubSearch();
  });
  $('selHubSource')?.addEventListener('change', runHubSearch);
  $('btnHubCancelDl')?.addEventListener('click', () => postJson('/api/hub/download/cancel', {}));
  $('btnHubResumeDl')?.addEventListener('click', async () => {
    const r = await postJson('/api/hub/download/resume', {});
    if (!r || r.ok === false) {
      if ($('liveStreamHint')) $('liveStreamHint').textContent = (r && r.error) || L('恢复下载失败', 'Failed to resume download');
    }
  });
  $('btnHubDiscardDl')?.addEventListener('click', async () => {
    if (!await lpConfirm(L('确定删除当前未完成下载的临时文件吗？已下载的分片进度将被清空。', 'Delete the incomplete downloaded files for this task? Partial progress will be cleared.'), { title: L('删除已下载部分', 'Delete Partial Download'), confirmText: L('删除', 'Delete'), danger: true })) return;
    const r = await postJson('/api/hub/download/discard', {});
    if (!r || r.ok === false) {
      if ($('liveStreamHint')) $('liveStreamHint').textContent = (r && r.error) || L('清理失败', 'Failed to delete partial files');
      return;
    }
    if (!activeHubDownload.queue || !activeHubDownload.queue.length) {
      $('mhDownloadCard')?.classList.add('hidden');
    }
    if ($('liveStreamHint')) $('liveStreamHint').textContent = L(`已删除已下载部分，释放 ${Number(r.freedGB) || 0} GB`, `Deleted partial download, freed ${Number(r.freedGB) || 0} GB`);
    if (hubSelectedRepo) selectHubRepo(hubSelectedRepo);
    if (hubActiveTab === 'local') loadLocalModelsManager();
  });
  document.querySelectorAll('.mh-chip').forEach((chip) => {
    chip.addEventListener('click', () => {
      if ($('inpHubQuery')) $('inpHubQuery').value = chip.dataset.q || '';
      runHubSearch();
    });
  });

  $('btnClearAllChats')?.addEventListener('click', async () => {
    if (!await lpConfirm(L('确定要清空所有历史对话记录吗？建议先导出备份，清空后不可恢复。', 'Clear all chat history? Consider exporting a backup first — this cannot be undone.'), { title: L('清空历史对话', 'Clear All History'), confirmText: L('确认清空', 'Clear All'), danger: true })) return;
    chats = [];
    currentChatId = null;
    await postJson('/api/chats', { chats: [] });
    renderChatList();
    renderCurrentChat();
    if (centerView === 'stats') renderTokenStats();
    $('liveStreamHint').textContent = '已清空全部历史对话';
  });

  $('btnResetModelEngine')?.addEventListener('click', async () => {
    const btn = $('btnResetModelEngine');
    const old = btn.textContent;
    btn.textContent = '计算中…';
    btn.disabled = true;
    try {
      const r = await postJson('/api/model/reset-profile', { scope: 'engine' });
      if (r.config) {
        appConfig = r.config;
        fillSettingsForm();
        applyComposerFromConfig();
        updateQuotaUI();
      }
      $('settingsSaveHint').textContent = `✨ 已按当前模型恢复智能推荐：${r.summary || ''}${r.needsRestart ? '（正在热重启引擎）' : ''}`;
    } finally {
      btn.textContent = old;
      btn.disabled = false;
    }
  });

  $('btnResetSampling').addEventListener('click', async () => {
    const btn = $('btnResetSampling');
    const old = btn.textContent;
    btn.textContent = '恢复中…';
    btn.disabled = true;
    try {
      const r = await postJson('/api/model/reset-profile', { scope: 'sampling' });
      if (r.config) {
        appConfig = r.config;
        fillSettingsForm();
        applyComposerFromConfig();
      }
      $('settingsSaveHint').textContent = `✨ 已恢复当前模型官方采样推荐：${r.summary || ''}`;
    } finally {
      btn.textContent = old;
      btn.disabled = false;
    }
  });

  $('btnSaveSettings').addEventListener('click', async () => {
    const btn = $('btnSaveSettings');
    btn.textContent = L('保存中…', 'Saving…');
    const prevRoot = appConfig.modelsRoot;
    const ctxVal = Math.max(2048, Number($('numCtxSize')?.value || 65536));
    const maxTokVal = getMaxTokensInputVal();
    const patch = {
      modelsRoot: $('inpModelsRoot').value.trim(),
      llamaDir: $('inpLlamaDir').value.trim(),
      llamaPort: Number($('inpLlamaPort').value) || 8088,
      exposeLocalApi: Boolean($('chkExposeLocalApi')?.checked),
      autoStartEngine: $('selAutoStart').value === 'true',
      ctxSize: ctxVal,
      fitMode: $('selFitMode')?.value || 'auto',
      fitTargetMiB: Number($('numFitTarget')?.value || 1024),
      nGpuLayers: $('inpGpuLayers')?.value.trim() || 'all',
      nCpuMoe: Number($('numCpuMoe')?.value ?? -1),
      moeCacheMiB: Number($('numMoeCacheMiB')?.value || 0),
      cacheTypeK: $('selCacheTypeK')?.value || 'q8_0',
      cacheTypeV: $('selCacheTypeV')?.value || 'q8_0',
      threads: Number($('numThreads').value) || 8,
      threadsBatch: Number($('numThreadsBatch')?.value || 0),
      batchSize: Number($('selBatchSize')?.value || 2048),
      ubatchSize: Number($('selUbatchSize')?.value || 512),
      historyRoundsLimit: Number($('selHistoryRounds')?.value || 0),
      idleSleepMinutes: Number($('selIdleSleep').value),
      closeAction: $('selCloseAction').value,
      enableMtp: $('chkMtp').checked,
      mtpDraftMax: Number($('selMtpDraftMax')?.value || 1),
      flashAttn: $('chkFlashAttn').checked,
      kvOffload: $('chkKvOffload') ? $('chkKvOffload').checked : true,
      contextShift: Boolean($('chkContextShift')?.checked),
      autoCompactContext: $('chkAutoCompact') ? Boolean($('chkAutoCompact').checked) : true,
      enableVision: $('chkVision').checked,
      extraArgs: ($('inpExtraArgs')?.value || '').trim(),
      sendShortcut: $('selSendShortcut').value,
      uiLang: $('selUiLang')?.value || 'zh',
      uiLayout: normalizeUiLayout(currentUiLayout),
      autoCollapseCodeLines: Number($('selCodeCollapse').value),
      sampling: {
        ...appConfig.sampling,
        temperature: Number($('rngTemp').value),
        topP: Number($('rngTopP').value),
        topK: Number($('rngTopK').value),
        minP: Number($('rngMinP').value),
        repeatPenalty: Number($('rngRepPen').value),
        presencePenalty: Number($('rngPresPen')?.value || 0),
        frequencyPenalty: Number($('rngFreqPen')?.value || 0),
        dryMultiplier: Number($('rngDryMult')?.value || 0),
        maxTokens: maxTokVal,
        seed: Number($('numSeed')?.value ?? -1),
        stopSequences: ($('inpStopSeq')?.value || '').trim(),
        reasoningBudget: computeDynamicThinkingBudgets(ctxVal, maxTokVal)[getCurrentThinkLevel()] ?? 3840,
        systemPrompt: $('txtSystemPrompt').value
      }
    };
    try {
      const r = await postJson('/api/config', patch);
      if (!r || r.ok === false) {
        const hint = $('settingsSaveHint');
        if (hint) {
          hint.textContent = (r && r.error) ? r.error : '设置保存失败，请检查参数格式';
          hint.style.color = '#ef4444';
        }
        return;
      }
      const hint = $('settingsSaveHint');
      if (hint) hint.style.color = '';
      if (r.config) appConfig = r.config;
      // Commit previewed language, theme, and layout permanently on Save
      if (window.LP_I18N) window.LP_I18N.setLang(patch.uiLang, true);
      const savedTheme = document.documentElement.dataset.theme || localStorage.getItem('lp-theme') || 'dark';
      applyTheme(savedTheme, true);
      try { localStorage.setItem('lp-ui-layout', JSON.stringify(patch.uiLayout)); } catch {}
      applyUiLayout(patch.uiLayout, false);
      if (patch.modelsRoot !== prevRoot) {
        const m = await fetch('/api/models').then((x) => x.json());
        populateModels(m.models);
      }
      applyComposerFromConfig();
      syncAllCustomSelects();
      renderCurrentChat();
      $('liveStreamHint').textContent = r.needsRestart
        ? L('设置已保存，正在热重启引擎应用新参数…', 'Settings saved — restarting engine to apply changes…')
        : L('设置已保存', 'Settings saved');
      closeSettings(false);
    } finally {
      btn.textContent = L('保存设置', 'Save Settings');
    }
  });

  function initUnifiedTooltips() {
    const tipEl = $('agTooltip');
    if (!tipEl) return;
    let activeTarget = null;
    let showTimer = null;

    function migrateTitle(el) {
      if (!el || el.nodeType !== 1) return;
      if (el.hasAttribute('title')) {
        const val = el.getAttribute('title');
        el.removeAttribute('title');
        if (val) el.dataset.tip = val;
        else delete el.dataset.tip;
      }
    }

    function migrateSubtree(root) {
      if (!root || root.nodeType !== 1) return;
      migrateTitle(root);
      root.querySelectorAll('[title]').forEach(migrateTitle);
    }

    migrateSubtree(document.body);

    const observer = new MutationObserver((mutations) => {
      for (const m of mutations) {
        if (m.type === 'attributes' && m.attributeName === 'title') {
          migrateTitle(m.target);
          if (activeTarget === m.target && tipEl.classList.contains('visible')) {
            const txt = m.target.dataset.tip || '';
            if (txt) {
              tipEl.textContent = txt;
              positionTooltip(m.target);
            } else {
              hideTooltip();
            }
          }
        } else if (m.type === 'childList') {
          m.addedNodes.forEach(migrateSubtree);
        }
      }
    });
    observer.observe(document.body, {
      subtree: true,
      childList: true,
      attributes: true,
      attributeFilter: ['title']
    });

    function positionTooltip(target) {
      const rect = target.getBoundingClientRect();
      const pad = 8;
      tipEl.style.left = '0px';
      tipEl.style.top = '0px';
      const tipRect = tipEl.getBoundingClientRect();

      let left = rect.left + (rect.width - tipRect.width) / 2;
      left = Math.max(pad, Math.min(window.innerWidth - tipRect.width - pad, left));

      let top = rect.top - tipRect.height - 7;
      if (top < pad) {
        top = rect.bottom + 7;
      }
      if (top + tipRect.height > window.innerHeight - pad) {
        top = Math.max(pad, window.innerHeight - tipRect.height - pad);
      }

      tipEl.style.left = `${Math.round(left)}px`;
      tipEl.style.top = `${Math.round(top)}px`;
    }

    function showTooltip(target) {
      const tipTitle = target?.dataset?.tipTitle;
      const txt = target?.dataset?.tip;
      if (!tipTitle && !txt) return;

      tipEl.textContent = '';
      if (tipTitle) {
        tipEl.classList.add('is-rich');
        const tDiv = document.createElement('div');
        tDiv.className = 'ag-tip-title';
        tDiv.textContent = tipTitle;
        tipEl.appendChild(tDiv);

        const metaDiv = document.createElement('div');
        metaDiv.className = 'ag-tip-meta';
        if (target.dataset.tipHost) {
          const hSpan = document.createElement('span');
          hSpan.className = 'ag-tip-host';
          hSpan.textContent = target.dataset.tipHost;
          metaDiv.appendChild(hSpan);
        }
        if (target.dataset.tipDate) {
          const dSpan = document.createElement('span');
          dSpan.className = 'ag-tip-date';
          dSpan.textContent = target.dataset.tipDate;
          metaDiv.appendChild(dSpan);
        }
        if (target.dataset.tipUrl) {
          const uSpan = document.createElement('span');
          uSpan.className = 'ag-tip-url';
          uSpan.textContent = target.dataset.tipUrl;
          metaDiv.appendChild(uSpan);
        }
        tipEl.appendChild(metaDiv);
      } else {
        tipEl.classList.remove('is-rich');
        tipEl.textContent = txt;
      }

      tipEl.classList.add('visible');
      positionTooltip(target);
    }

    function hideTooltip() {
      clearTimeout(showTimer);
      showTimer = null;
      activeTarget = null;
      tipEl.classList.remove('visible');
    }

    document.addEventListener('mouseover', (e) => {
      const el = e.target?.closest ? e.target.closest('[data-tip], [title]') : null;
      if (!el) {
        hideTooltip();
        return;
      }
      migrateTitle(el);
      if (!el.dataset.tip) {
        hideTooltip();
        return;
      }
      if (el === activeTarget) return;
      clearTimeout(showTimer);
      activeTarget = el;
      showTimer = setTimeout(() => {
        if (activeTarget === el && document.body.contains(el)) {
          showTooltip(el);
        }
      }, 140);
    });

    document.addEventListener('mouseout', (e) => {
      if (!activeTarget) return;
      if (e.relatedTarget && activeTarget.contains(e.relatedTarget)) return;
      const toEl = e.relatedTarget?.closest ? e.relatedTarget.closest('[data-tip], [title]') : null;
      if (toEl !== activeTarget) {
        hideTooltip();
      }
    });

    ['mousedown', 'wheel', 'keydown'].forEach((evt) => {
      document.addEventListener(evt, hideTooltip, true);
    });
    document.addEventListener('scroll', (e) => {
      if (!activeTarget) return;
      if (e.target === document || (e.target && e.target.contains && e.target.contains(activeTarget))) {
        hideTooltip();
      }
    }, true);
    window.addEventListener('blur', hideTooltip);
  }

  // ================= Custom Theme-Aware Modal Dialog =================
  let lpDialogEl = null;
  let lpDialogActive = null;

  function ensureLpDialog() {
    if (lpDialogEl) return lpDialogEl;
    const backdrop = document.createElement('div');
    backdrop.id = 'lpDialogBackdrop';
    backdrop.className = 'lp-dialog-backdrop hidden';
    backdrop.setAttribute('role', 'dialog');
    backdrop.setAttribute('aria-modal', 'true');
    backdrop.innerHTML = `
      <div class="lp-dialog">
        <div class="lp-dialog-head">
          <span class="lp-dialog-icon is-info" id="lpDialogIcon"></span>
          <div class="lp-dialog-title" id="lpDialogTitle"></div>
        </div>
        <div class="lp-dialog-body" id="lpDialogBody"></div>
        <div class="lp-dialog-footer">
          <button type="button" class="btn-subtle" id="lpDialogCancel"></button>
          <button type="button" class="btn-solid" id="lpDialogConfirm"></button>
        </div>
      </div>`;
    document.body.appendChild(backdrop);

    const resolveActive = (val) => {
      if (!lpDialogActive) return;
      const done = lpDialogActive.resolve;
      lpDialogActive = null;
      backdrop.classList.remove('open');
      setTimeout(() => {
        if (!lpDialogActive) backdrop.classList.add('hidden');
      }, 140);
      done(val);
    };

    backdrop.querySelector('#lpDialogCancel').addEventListener('click', () => resolveActive(false));
    backdrop.querySelector('#lpDialogConfirm').addEventListener('click', () => resolveActive(true));
    backdrop.addEventListener('mousedown', (e) => {
      if (e.target === backdrop) resolveActive(false);
    });
    document.addEventListener('keydown', (e) => {
      if (!lpDialogActive) return;
      if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        resolveActive(false);
      } else if (e.key === 'Enter' && e.target.tagName !== 'BUTTON') {
        e.preventDefault();
        e.stopPropagation();
        resolveActive(!lpDialogActive.danger);
      }
    }, true);

    lpDialogEl = backdrop;
    return backdrop;
  }

  function showAppDialog(opts) {
    const o = opts || {};
    const backdrop = ensureLpDialog();
    if (lpDialogActive) {
      try { lpDialogActive.resolve(false); } catch {}
    }
    const danger = Boolean(o.danger);
    const alertOnly = Boolean(o.alertOnly);

    const iconEl = backdrop.querySelector('#lpDialogIcon');
    iconEl.className = `lp-dialog-icon ${danger ? 'is-danger' : 'is-info'}`;
    iconEl.innerHTML = danger
      ? '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round"><path d="M10.29 3.86 1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/><line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/></svg>'
      : '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><line x1="12" y1="16" x2="12" y2="12"/><line x1="12" y1="8" x2="12.01" y2="8"/></svg>';

    backdrop.querySelector('#lpDialogTitle').textContent = o.title || (danger ? L('确认操作', 'Confirm Action') : L('提示', 'Notice'));
    backdrop.querySelector('#lpDialogBody').textContent = String(o.message || '');

    const btnCancel = backdrop.querySelector('#lpDialogCancel');
    const btnConfirm = backdrop.querySelector('#lpDialogConfirm');
    btnCancel.textContent = o.cancelText || L('取消', 'Cancel');
    btnCancel.classList.toggle('hidden', alertOnly);
    btnConfirm.textContent = o.confirmText || (alertOnly ? L('知道了', 'OK') : L('确定', 'Confirm'));
    btnConfirm.classList.toggle('lp-dialog-btn-danger', danger && !alertOnly);

    backdrop.classList.remove('hidden');
    return new Promise((resolve) => {
      lpDialogActive = { resolve, danger };
      requestAnimationFrame(() => {
        backdrop.classList.add('open');
        try {
          if (danger && !alertOnly) btnCancel.focus();
          else btnConfirm.focus();
        } catch {}
      });
    });
  }

  function lpConfirm(message, opts) {
    return showAppDialog({ ...(opts || {}), message, alertOnly: false });
  }

  function lpAlert(message, opts) {
    return showAppDialog({ ...(opts || {}), message, alertOnly: true });
  }

  // ================= Custom Theme-Aware Select Dropdown =================
  const customSelectSyncers = [];
  let customSelectInitialized = false;

  function syncAllCustomSelects() {
    for (const fn of customSelectSyncers) {
      try { fn(); } catch {}
    }
  }

  function initCustomSelects() {
    if (customSelectInitialized) {
      syncAllCustomSelects();
      return;
    }
    customSelectInitialized = true;

    const nativeValueDesc = Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value');
    const menu = document.createElement('div');
    menu.id = 'lpSelectMenu';
    menu.className = 'lp-select-menu hidden';
    menu.setAttribute('role', 'listbox');
    document.body.appendChild(menu);

    let openState = null; // { sel, trigger, sync, activeIdx, optBtns }

    function closeMenu(restoreFocus = false) {
      if (!openState) return;
      const { trigger } = openState;
      trigger.classList.remove('open');
      trigger.setAttribute('aria-expanded', 'false');
      menu.classList.remove('open');
      menu.classList.add('hidden');
      menu.innerHTML = '';
      openState = null;
      if (restoreFocus && trigger && document.body.contains(trigger)) {
        try { trigger.focus(); } catch {}
      }
    }

    function positionMenu(trigger) {
      const rect = trigger.getBoundingClientRect();
      const vw = window.innerWidth;
      const vh = window.innerHeight;
      const margin = 10;
      const minW = Math.max(rect.width, 160);
      const maxW = Math.min(420, vw - margin * 2);

      menu.style.minWidth = `${Math.min(minW, maxW)}px`;
      menu.style.maxWidth = `${maxW}px`;
      menu.style.left = '0px';
      menu.style.top = '0px';

      const mRect = menu.getBoundingClientRect();
      let left = rect.left;
      if (left + mRect.width > vw - margin) {
        left = vw - mRect.width - margin;
      }
      if (left < margin) left = margin;

      const spaceBelow = vh - rect.bottom - margin;
      const spaceAbove = rect.top - margin;
      let top;
      if (spaceBelow >= Math.min(mRect.height, 260) + 6 || spaceBelow >= spaceAbove) {
        top = rect.bottom + 5;
        menu.style.maxHeight = `${Math.max(110, Math.min(260, spaceBelow - 6))}px`;
      } else {
        const capH = Math.max(110, Math.min(260, spaceAbove - 6));
        menu.style.maxHeight = `${capH}px`;
        const actualH = Math.min(mRect.height, capH);
        top = Math.max(margin, rect.top - actualH - 5);
      }

      menu.style.left = `${Math.round(left)}px`;
      menu.style.top = `${Math.round(top)}px`;
    }

    function setActiveIndex(idx) {
      if (!openState || !openState.optBtns.length) return;
      const max = openState.optBtns.length - 1;
      const clamped = Math.max(0, Math.min(max, idx));
      openState.optBtns.forEach((b, i) => b.classList.toggle('active', i === clamped));
      openState.activeIdx = clamped;
      openState.optBtns[clamped].scrollIntoView({ block: 'nearest' });
    }

    function commitOption(sel, value, sync) {
      const prev = nativeValueDesc.get.call(sel);
      nativeValueDesc.set.call(sel, value);
      sync();
      closeMenu(true);
      if (prev !== value) {
        sel.dispatchEvent(new Event('change', { bubbles: true }));
      }
    }

    function openMenu(sel, trigger, sync) {
      if (openState && openState.sel === sel) {
        closeMenu(true);
        return;
      }
      closeMenu(false);

      const opts = Array.from(sel.options);
      if (!opts.length) return;
      const curVal = nativeValueDesc.get.call(sel);
      menu.innerHTML = '';
      const optBtns = [];
      let selectedIdx = 0;

      opts.forEach((opt, i) => {
        const isSel = opt.value === curVal;
        if (isSel) selectedIdx = i;
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = `lp-select-option${isSel ? ' selected' : ''}`;
        btn.setAttribute('role', 'option');
        btn.setAttribute('aria-selected', isSel ? 'true' : 'false');
        btn.disabled = Boolean(opt.disabled);

        const textSpan = document.createElement('span');
        textSpan.className = 'lp-select-opt-text';
        textSpan.textContent = (opt.textContent || '').trim();
        btn.appendChild(textSpan);

        if (isSel) {
          const check = document.createElement('span');
          check.className = 'lp-select-opt-check';
          check.textContent = '✓';
          btn.appendChild(check);
        }

        btn.addEventListener('mouseenter', () => setActiveIndex(i));
        btn.addEventListener('click', (e) => {
          e.preventDefault();
          e.stopPropagation();
          if (!opt.disabled) commitOption(sel, opt.value, sync);
        });
        menu.appendChild(btn);
        optBtns.push(btn);
      });

      openState = { sel, trigger, sync, activeIdx: selectedIdx, optBtns };
      trigger.classList.add('open');
      trigger.setAttribute('aria-expanded', 'true');
      menu.classList.remove('hidden');
      positionMenu(trigger);
      setActiveIndex(selectedIdx);
      requestAnimationFrame(() => {
        if (openState && openState.sel === sel) menu.classList.add('open');
      });
    }

    const selects = document.querySelectorAll('select.s-select');
    selects.forEach((sel) => {
      if (sel.dataset.lpCustom === '1') return;
      sel.dataset.lpCustom = '1';

      const wrap = document.createElement('div');
      wrap.className = 'lp-select-wrap';
      if (sel.classList.contains('mh-source-select')) {
        wrap.classList.add('mh-source-select');
      }

      sel.parentNode.insertBefore(wrap, sel);
      wrap.appendChild(sel);
      sel.classList.add('lp-native-select-hidden');
      sel.tabIndex = -1;
      sel.setAttribute('aria-hidden', 'true');

      const trigger = document.createElement('button');
      trigger.type = 'button';
      trigger.className = 'lp-select-trigger';
      trigger.setAttribute('aria-haspopup', 'listbox');
      trigger.setAttribute('aria-expanded', 'false');

      const labelEl = document.createElement('span');
      labelEl.className = 'lp-select-label';
      trigger.appendChild(labelEl);

      const chevron = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
      chevron.setAttribute('class', 'lp-select-chevron');
      chevron.setAttribute('width', '14');
      chevron.setAttribute('height', '14');
      chevron.setAttribute('viewBox', '0 0 24 24');
      chevron.setAttribute('fill', 'none');
      chevron.setAttribute('stroke', 'currentColor');
      chevron.setAttribute('stroke-width', '2.1');
      chevron.setAttribute('stroke-linecap', 'round');
      chevron.setAttribute('stroke-linejoin', 'round');
      const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      path.setAttribute('d', 'm6 9 6 6 6-6');
      chevron.appendChild(path);
      trigger.appendChild(chevron);

      wrap.appendChild(trigger);

      const syncTrigger = () => {
        const opt = sel.options[sel.selectedIndex] || sel.options[0];
        const txt = opt ? (opt.textContent || '').trim() : '';
        labelEl.textContent = txt;
        const explicitTip = sel.getAttribute('title') || '';
        if (explicitTip) {
          trigger.setAttribute('data-tip', explicitTip);
        } else {
          trigger.removeAttribute('data-tip');
        }
        trigger.removeAttribute('title');
        trigger.disabled = Boolean(sel.disabled);
      };

      // Hook programmatic sel.value = ... assignments so custom trigger always stays synced
      if (nativeValueDesc && nativeValueDesc.configurable) {
        Object.defineProperty(sel, 'value', {
          get() {
            return nativeValueDesc.get.call(this);
          },
          set(val) {
            nativeValueDesc.set.call(this, val);
            syncTrigger();
          },
          configurable: true
        });
      }

      sel.addEventListener('change', syncTrigger);
      trigger.addEventListener('click', (e) => {
        e.preventDefault();
        e.stopPropagation();
        if (trigger.disabled) return;
        openMenu(sel, trigger, syncTrigger);
      });
      trigger.addEventListener('keydown', (e) => {
        if (e.key === 'ArrowDown' || e.key === 'ArrowUp' || e.key === 'Enter' || e.key === ' ') {
          if (!openState) {
            e.preventDefault();
            openMenu(sel, trigger, syncTrigger);
          } else if (e.key === 'ArrowDown') {
            e.preventDefault();
            setActiveIndex(openState.activeIdx + 1);
          } else if (e.key === 'ArrowUp') {
            e.preventDefault();
            setActiveIndex(openState.activeIdx - 1);
          } else if (e.key === 'Enter' || e.key === ' ') {
            e.preventDefault();
            const chosen = openState.sel.options[openState.activeIdx];
            if (chosen && !chosen.disabled) commitOption(openState.sel, chosen.value, openState.sync);
          }
        } else if (e.key === 'Escape' && openState) {
          e.preventDefault();
          closeMenu(true);
        }
      });

      syncTrigger();
      customSelectSyncers.push(syncTrigger);
    });

    document.addEventListener('mousedown', (e) => {
      if (!openState) return;
      if (menu.contains(e.target) || openState.trigger.contains(e.target)) return;
      closeMenu(false);
    });
    document.addEventListener('keydown', (e) => {
      if (!openState) return;
      if (e.key === 'Escape') {
        e.preventDefault();
        closeMenu(true);
      }
    });
    window.addEventListener('resize', () => closeMenu(false));
    document.addEventListener('scroll', (e) => {
      if (!openState) return;
      if (menu.contains(e.target)) return;
      closeMenu(false);
    }, true);
  }

  // ================= Init =================
  async function init() {
    window.LP_I18N?.applyToDom();
    initCustomSelects();
    applyUiLayout(currentUiLayout, false);
    initUnifiedTooltips();
    try {
      const [state, chatsResp] = await Promise.all([
        fetch('/api/state').then((r) => r.json()),
        fetch('/api/chats').then((r) => r.json())
      ]);
      appConfig = state.config;
      const cfgLang = appConfig?.uiLang || window.LP_I18N?.getLang() || 'zh';
      if (window.LP_I18N) window.LP_I18N.setLang(cfgLang);
      if (appConfig?.uiLayout) applyUiLayout(appConfig.uiLayout, false);
      renderThemePickers();
      syncThemeGalleryToggleBtn();
      applyTheme(localStorage.getItem('lp-theme') || 'dark', false);
      applyComposerFromConfig();
      populateModels(state.models);
      updateEngineUI(state.engine);
      updateHardwareUI(state.hardware);
      chats = Array.isArray(chatsResp.chats) ? chatsResp.chats : [];
      currentChatId = null; // always open on a fresh draft conversation
      renderChatList();
      renderCurrentChat();
    } catch (e) {
      console.error('init failed', e);
    }

    const safeParseSse = (ev) => {
      try { return JSON.parse(ev.data); } catch { return null; }
    };
    let sseDisconnected = false;
    const es = new EventSource('/api/events');
    es.onopen = () => {
      if (sseDisconnected) {
        sseDisconnected = false;
        if ($('liveStreamHint')) $('liveStreamHint').textContent = L('实时通道已恢复连接', 'Live telemetry reconnected');
      }
    };
    es.onerror = () => {
      sseDisconnected = true;
      if ($('liveStreamHint')) $('liveStreamHint').textContent = L('实时状态连接中断，正在自动重连…', 'Live connection lost, reconnecting…');
    };
    es.addEventListener('init', (ev) => {
      const d = safeParseSse(ev);
      if (!d) return;
      if (d.config) { appConfig = d.config; applyComposerFromConfig(); }
      updateEngineUI(d.engine);
      updateHardwareUI(d.hardware);
      logEntries = [];
      $('logConsole').innerHTML = '';
      (d.logs || []).forEach(appendLogUI);
    });
    es.addEventListener('engine', (ev) => {
      const d = safeParseSse(ev);
      if (d) updateEngineUI(d);
    });
    es.addEventListener('engine_download', (ev) => {
      const d = safeParseSse(ev);
      if (d) updateEngineDownloadUI(d);
    });
    es.addEventListener('model_download', (ev) => {
      const d = safeParseSse(ev);
      if (d) updateModelDownloadUI(d);
    });
    es.addEventListener('models_updated', (ev) => {
      const d = safeParseSse(ev);
      if (d && Array.isArray(d.models)) {
        populateModels(d.models);
        $('liveStreamHint').textContent = `已自动识别新模型: ${d.repoId || ''} (${d.quantName || ''})`;
      }
    });
    es.addEventListener('app_update', (ev) => {
      const d = safeParseSse(ev);
      if (d) applyAppUpdateProgressUI(d);
    });
    fetch('/api/app/version').then((r) => r.json()).then((d) => {
      if (d && d.version) {
        currentAppVersion = d.version;
        if ($('aboutVerPill')) $('aboutVerPill').textContent = `v${d.version}`;
      }
    }).catch(() => {});
    fetch('/api/app/update/status').then((r) => r.json()).then((d) => {
      if (d && d.state && d.state !== 'idle') applyAppUpdateProgressUI(d);
    }).catch(() => {});
    fetch('/api/hub/download/status').then((r) => r.json()).then((d) => {
      if (d && d.state && d.state !== 'idle') updateModelDownloadUI(d);
    }).catch(() => {});
    fetch('/api/engine/download/status').then((r) => r.json()).then((d) => {
      if (d && d.state && d.state !== 'idle') updateEngineDownloadUI(d);
    }).catch(() => {});
    es.addEventListener('hardware', (ev) => {
      const d = safeParseSse(ev);
      if (!d) return;
      updateHardwareUI(d.hardware);
      updateEngineUI(d.engine);
    });
    es.addEventListener('log', (ev) => {
      const d = safeParseSse(ev);
      if (d) appendLogUI(d);
    });
    es.addEventListener('config', (ev) => {
      const d = safeParseSse(ev);
      if (d && d.config) {
        appConfig = d.config;
        if (d.config.uiLayout) applyUiLayout(d.config.uiLayout, false);
        applyComposerFromConfig();
        updateModelDot();
      }
    });
  }

  // ================= v1.3.0: In-App Update Check & One-Click Update =================
  let currentAppVersion = '';
  let latestUpdateInfo = null;
  let appUpdateActive = false;

  function renderAppUpdateCardFromInfo(r, allowShowUpToDate) {
    const card = $('appUpdateCard');
    const titleEl = $('appUpdateTitle');
    const tagEl = $('appUpdateTag');
    const metaEl = $('appUpdateMeta');
    const notesEl = $('appUpdateNotes');
    const btnApply = $('btnApplyAppUpdate');
    const lnk = $('lnkAppUpdateRelease');
    const wrap = $('appUpdateProgressWrap');
    if (!card || !r) return;

    if (r.currentVersion) {
      currentAppVersion = r.currentVersion;
      if ($('aboutVerPill')) $('aboutVerPill').textContent = `v${currentAppVersion}`;
    }
    const safeLink = safeHttpUrl(r.htmlUrl) || 'https://github.com/liuzhen2001/LlamaPulse-Studio/releases';
    if (lnk) lnk.href = safeLink;

    if (r.hasUpdate) {
      card.classList.remove('hidden');
      card.classList.add('has-update');
      if (!appUpdateActive && wrap) wrap.classList.add('hidden');
      if (titleEl) titleEl.textContent = L(`发现新版本 ${r.tag || ('v' + r.latestVersion)}`, `Update available: ${r.tag || ('v' + r.latestVersion)}`);
      if (tagEl && !appUpdateActive) tagEl.textContent = L('可更新', 'Update');
      const sizeMb = r.assetSize ? `${(r.assetSize / (1024 * 1024)).toFixed(2)} MB` : '';
      const shaHint = r.sha256 ? L(' · SHA-256 已就绪', ' · SHA-256 verified') : '';
      if (metaEl) metaEl.textContent = L(
        `当前版本 v${r.currentVersion} → 最新版本 v${r.latestVersion}${sizeMb ? ' · 安装包 ' + sizeMb : ''}${shaHint}（更新将保留全部对话、配置与模型）`,
        `Current v${r.currentVersion} → Latest v${r.latestVersion}${sizeMb ? ' · ' + sizeMb : ''}${shaHint} (keeps all chats, config, and models)`
      );
      if (notesEl) {
        if (r.releaseNotes) {
          notesEl.textContent = r.releaseNotes;
          notesEl.classList.remove('hidden');
        } else {
          notesEl.classList.add('hidden');
        }
      }
      if (btnApply) {
        btnApply.classList.toggle('hidden', !r.canAutoUpdate);
        btnApply.disabled = appUpdateActive;
      }
    } else if (allowShowUpToDate) {
      card.classList.remove('hidden', 'has-update');
      if (wrap) wrap.classList.add('hidden');
      if (notesEl) notesEl.classList.add('hidden');
      if (btnApply) btnApply.classList.add('hidden');
      if (titleEl) titleEl.textContent = L('当前已是最新版本', 'You are up to date');
      if (tagEl) tagEl.textContent = `v${r.currentVersion}`;
      if (metaEl) metaEl.textContent = L(
        `已安装最新的 v${r.currentVersion}（GitHub 最新正式版：${r.tag || ('v' + r.latestVersion)}）。`,
        `Running latest v${r.currentVersion} (GitHub release: ${r.tag || ('v' + r.latestVersion)}).`
      );
    } else {
      card.classList.add('hidden');
      card.classList.remove('has-update');
    }
  }

  function syncAppUpdateCardOnOpen() {
    if (appUpdateActive) return;
    if (latestUpdateInfo && latestUpdateInfo.hasUpdate) {
      renderAppUpdateCardFromInfo(latestUpdateInfo, false);
    } else {
      const card = $('appUpdateCard');
      if (card) {
        card.classList.add('hidden');
        card.classList.remove('has-update');
      }
    }
  }

  function applyAppUpdateProgressUI(d) {
    const card = $('appUpdateCard');
    const wrap = $('appUpdateProgressWrap');
    const fill = $('appUpdateProgressFill');
    const txt = $('appUpdateStatusText');
    const btnApply = $('btnApplyAppUpdate');
    const btnCancel = $('btnCancelAppUpdate');
    if (!card || !d || !d.state || d.state === 'idle') return;

    const active = d.state === 'checking' || d.state === 'downloading' || d.state === 'verifying' || d.state === 'installing';
    appUpdateActive = active;
    card.classList.remove('hidden');
    const pct = Math.max(0, Math.min(100, Number(d.pct) || 0));
    if (wrap) wrap.classList.remove('hidden');
    if (fill) fill.style.width = `${pct}%`;
    if (txt) txt.textContent = d.message || '';
    if (btnApply) btnApply.disabled = active;
    if (btnCancel) btnCancel.classList.toggle('hidden', d.state !== 'downloading');
    if (d.state === 'installing' && $('appUpdateTag')) $('appUpdateTag').textContent = L('安装重启中', 'Installing');
    if (d.state === 'error' && $('appUpdateTag')) $('appUpdateTag').textContent = L('更新失败', 'Failed');
    if (d.state === 'cancelled' && $('appUpdateTag')) $('appUpdateTag').textContent = L('已取消', 'Cancelled');
  }

  async function runAppUpdateCheck(silent = false) {
    const btn = $('btnCheckAppUpdate');
    const card = $('appUpdateCard');
    const titleEl = $('appUpdateTitle');
    const tagEl = $('appUpdateTag');
    const metaEl = $('appUpdateMeta');
    const notesEl = $('appUpdateNotes');
    const btnApply = $('btnApplyAppUpdate');
    const wrap = $('appUpdateProgressWrap');

    if (!silent) {
      if (btn) { btn.disabled = true; btn.textContent = L('检查中…', 'Checking…'); }
      if (card) card.classList.remove('hidden', 'has-update');
      if (wrap) wrap.classList.add('hidden');
      if (titleEl) titleEl.textContent = L('正在检查 GitHub 最新版本…', 'Checking GitHub releases…');
      if (tagEl) tagEl.textContent = L('请求中', 'Checking');
      if (metaEl) metaEl.textContent = '';
      if (notesEl) notesEl.classList.add('hidden');
      if (btnApply) btnApply.classList.add('hidden');
    }

    try {
      const r = await fetch('/api/app/update/check').then((x) => x.json());
      if (!r || r.ok === false) throw new Error((r && r.error) || L('检查更新失败', 'Update check failed'));
      latestUpdateInfo = r;
      if (silent) {
        if (r.hasUpdate) renderAppUpdateCardFromInfo(r, false);
        else if (!appUpdateActive) renderAppUpdateCardFromInfo(r, false);
      } else {
        renderAppUpdateCardFromInfo(r, true);
      }
    } catch (err) {
      if (!silent) {
        if (titleEl) titleEl.textContent = L('检查更新失败', 'Update check failed');
        if (tagEl) tagEl.textContent = L('网络异常', 'Network error');
        if (metaEl) metaEl.textContent = L(
          `${err.message}。若国内直连 GitHub 超时，请开启系统代理后重试，或点击下方前往 Releases 手动查看。`,
          `${err.message}. Check your network connection or visit Releases manually below.`
        );
      }
    } finally {
      if (!silent && btn) {
        btn.disabled = false;
        btn.textContent = L('↻ 检查更新', '↻ Check Updates');
      }
    }
  }

  $('btnCheckAppUpdate')?.addEventListener('click', () => runAppUpdateCheck(false));

  $('btnApplyAppUpdate')?.addEventListener('click', async () => {
    if (!await lpConfirm(L('将从官方 GitHub 下载新版本、校验 SHA-256 并自动重启应用（全部对话、配置与本地模型均会完整保留）。确定立即更新吗？', 'Download the latest release from GitHub, verify SHA-256, and restart automatically? All chats, settings, and local models will be preserved.'), { title: L('立即更新应用', 'Update Application'), confirmText: L('开始更新', 'Update Now'), danger: false })) return;
    $('btnApplyAppUpdate').disabled = true;
    await postJson('/api/app/update/apply', {});
  });

  $('btnCancelAppUpdate')?.addEventListener('click', () => postJson('/api/app/update/cancel', {}));

  init();
  setTimeout(() => runAppUpdateCheck(true), 2000);
})();
