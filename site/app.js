// Nothing v2.3.0 — Official Product Site Interactions & GSAP 3.15 Choreography

(function () {
  const reducedMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;

  // --- Sticky Header ---
  const nav = document.getElementById('siteNav');
  const onScrollNav = () => {
    if (!nav) return;
    nav.classList.toggle('scrolled', window.scrollY > 18);
  };
  window.addEventListener('scroll', onScrollNav, { passive: true });
  onScrollNav();

  // --- Mobile Menu ---
  const navToggle = document.getElementById('navToggle');
  const mobileMenu = document.getElementById('mobileMenu');
  if (navToggle && mobileMenu) {
    const closeMenu = () => {
      mobileMenu.classList.remove('open');
      navToggle.setAttribute('aria-expanded', 'false');
    };
    navToggle.addEventListener('click', () => {
      const open = mobileMenu.classList.toggle('open');
      navToggle.setAttribute('aria-expanded', String(open));
    });
    mobileMenu.querySelectorAll('a').forEach((a) => a.addEventListener('click', closeMenu));
    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && mobileMenu.classList.contains('open')) closeMenu();
    });
  }

  // --- Interactive Hero HUD Preview ---
  const hudModes = {
    drive: {
      prompt: 'Fill out the onboarding form for Jordan Patel and submit it',
      badge: 'Local Fast · Drive',
      caption: 'UIA3 + CDP + OCR + Set-of-Mark grounding. Double-tap Esc anytime to interrupt input.',
    },
    chat: {
      prompt: 'Summarize this 140-page PDF and show the key risks as a checklist',
      badge: 'Full Chat · Docs',
      caption: 'Streaming Markdown, collapsible reasoning, interactive reply widgets, and 250-page PDF/Office reading.',
    },
    office: {
      prompt: 'Make an editable 5-slide Ocean deck with a bar chart of Q4 metrics',
      badge: 'Create files · PPTX',
      caption: 'Generates editable OpenXML PowerPoint, Word, and HTML files with embedded chart workbooks.',
    },
    voice: {
      prompt: 'Go back to Settings and click Export CSV',
      badge: 'Live Voice · RAM graph',
      caption: 'Parakeet TDT 0.6B with screen-context vocabulary correction and RAM-only UI Navigation Graph.',
    },
    image: {
      prompt: 'Minimal studio obsidian headphones, rim lighting, monochrome',
      badge: 'SD Vulkan · 4 steps',
      caption: 'DreamShaper 8 LCM running locally via stable-diffusion.cpp with LoRA styles and inpainting.',
    },
  };
  const hudOrder = Object.keys(hudModes);
  const hudPreview = document.getElementById('hudPreview');
  const hudInputText = document.getElementById('hudInputText');
  const hudModeBadge = document.getElementById('hudModeBadge');
  const hudCaption = document.getElementById('hudCaption');
  const hudChips = [...document.querySelectorAll('[data-hud-mode]')];
  let activeHudIdx = 0;

  function setHudMode(key) {
    const info = hudModes[key];
    if (!info || !hudPreview) return;
    activeHudIdx = hudOrder.indexOf(key);
    hudPreview.dataset.mode = key;
    if (window.gsap && !reducedMotion) {
      window.gsap.fromTo(
        [hudInputText, hudModeBadge, hudCaption],
        { opacity: 0.25, y: 6 },
        { opacity: 1, y: 0, duration: 0.28, stagger: 0.03, ease: 'power2.out' }
      );
    }
    hudInputText.textContent = info.prompt;
    hudModeBadge.textContent = info.badge;
    hudCaption.textContent = info.caption;
    hudChips.forEach((b) => {
      const on = b.dataset.hudMode === key;
      b.classList.toggle('active', on);
      b.setAttribute('aria-selected', String(on));
    });
  }

  hudChips.forEach((b) => b.addEventListener('click', () => setHudMode(b.dataset.hudMode)));
  document.getElementById('hudNextBtn')?.addEventListener('click', () => {
    setHudMode(hudOrder[(activeHudIdx + 1) % hudOrder.length]);
  });
  document.getElementById('hudOrbToggle')?.addEventListener('click', () => {
    setHudMode(hudOrder[(activeHudIdx + 1) % hudOrder.length]);
  });

  // --- Video Theater & ?play=<id> Instant Autoplay ---
  const demos = window.NOTHING_DEMOS?.clips || [];
  const theaterVideo = document.getElementById('theaterVideo');
  const theaterSource = document.getElementById('theaterSource');
  const theaterTitle = document.getElementById('theaterTitle');
  const theaterSpeed = document.getElementById('theaterSpeed');
  const theaterSummary = document.getElementById('theaterSummary');
  const clipSidebar = document.getElementById('clipSidebar');
  const audioToggleBtn = document.getElementById('audioToggleBtn');

  function updateAudioButton() {
    if (!theaterVideo || !audioToggleBtn) return;
    audioToggleBtn.textContent = theaterVideo.muted ? 'Sound off' : 'Sound on';
  }

  function loadClip(clip, autoPlay) {
    if (!clip || !theaterVideo || !theaterSource) return;
    theaterTitle.textContent = clip.title;
    theaterSpeed.textContent = clip.speed;
    theaterSummary.textContent = clip.summary;
    theaterVideo.poster = clip.poster;
    if (audioToggleBtn) {
      audioToggleBtn.style.display = clip.hasAudio ? 'inline-flex' : 'none';
    }
    if (theaterSource.getAttribute('src') !== clip.src) {
      theaterSource.setAttribute('src', clip.src);
      theaterVideo.load();
    }
    document.querySelectorAll('.clip-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.clipId === clip.id);
    });
    if (autoPlay) {
      theaterVideo.muted = true; // Browser autoplay policy guarantees immediate playback when muted
      updateAudioButton();
      const playPromise = theaterVideo.play();
      if (playPromise && typeof playPromise.catch === 'function') playPromise.catch(() => {});
    }
  }

  if (clipSidebar && demos.length > 0) {
    clipSidebar.innerHTML = '';
    demos.forEach((clip) => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'clip-btn';
      btn.dataset.clipId = clip.id;
      btn.disabled = !clip.available;
      btn.innerHTML = `
        <div class="clip-btn-top">
          <span class="clip-btn-title">${clip.title}</span>
          <span class="clip-btn-time">${clip.available ? clip.runtime : 'Pending capture'}</span>
        </div>
        <div class="clip-btn-desc">${clip.tag} — ${clip.summary}</div>
      `;
      if (clip.available) {
        btn.addEventListener('click', () => loadClip(clip, true));
      }
      clipSidebar.appendChild(btn);
    });

    const params = new URLSearchParams(window.location.search);
    const requested = params.get('play');
    const initial = demos.find((c) => c.id === requested && c.available) || demos.find((c) => c.available);
    if (initial) {
      loadClip(initial, Boolean(requested));
      if (requested) {
        document.getElementById('demos')?.scrollIntoView({ behavior: reducedMotion ? 'auto' : 'smooth' });
      }
    }
  }

  audioToggleBtn?.addEventListener('click', () => {
    if (!theaterVideo) return;
    theaterVideo.muted = !theaterVideo.muted;
    updateAudioButton();
    if (!theaterVideo.paused) return;
    theaterVideo.play().catch(() => {});
  });

  document.getElementById('heroWatchBtn')?.addEventListener('click', () => {
    const first = demos.find((c) => c.available);
    if (first) setTimeout(() => loadClip(first, true), 250);
  });

  // --- Interactive Full Chat Workbench ---
  const wbTitle = document.getElementById('wbTitle');
  const wbModel = document.getElementById('wbModel');
  const wbBody = document.getElementById('wbBody');
  const chatViews = {
    widgets: {
      title: 'Nothing · Full Chat (Interactive Replies)',
      model: 'local · Qwen3.5-4B',
      html: `
        <div class="wb-msg-user">Compare release archive sizes and give me a checklist before publishing.</div>
        <div class="wb-msg-ai">
          Both Windows x64 archives omit model weights and personal data. Use the full archive if you want bundled llama.cpp binaries for offline inference.
          <div class="wb-widget" style="margin-top:12px;">
            <div class="wb-widget-title"><span>v2.3.0 Archive Size (MiB)</span><span class="muted mono" style="font-size:0.74rem;">bar preset</span></div>
            <div class="bar-row"><span>Full win-x64</span><div class="bar-track"><div class="bar-fill" style="width:100%"></div></div><span class="mono tabular">144 MiB</span></div>
            <div class="bar-row"><span>Slim win-x64</span><div class="bar-track"><div class="bar-fill" style="width:65%"></div></div><span class="mono tabular">94 MiB</span></div>
          </div>
          <div class="wb-widget" style="margin-top:10px;">
            <div class="wb-widget-title"><span>Publish checklist (saved with chat)</span><span class="muted mono" style="font-size:0.74rem;">checklist preset</span></div>
            <label class="check-row"><input type="checkbox" checked /><span>Verify SHA-256 against SHA256SUMS.txt</span></label>
            <label class="check-row"><input type="checkbox" checked /><span>Confirm clean regression suite pass</span></label>
            <label class="check-row"><input type="checkbox" /><span>Run Nothing.exe --doctor after install</span></label>
          </div>
        </div>
      `,
    },
    thinking: {
      title: 'Nothing · Streaming Markdown & Thinking',
      model: 'cloud · ChatGPT OAuth',
      html: `
        <div class="wb-msg-user">Show how to verify a Nothing download checksum in PowerShell.</div>
        <details class="wb-think" open>
          <summary>Thinking (collapsible · excluded when copying reply)</summary>
          <p style="margin:8px 0 0;">User is on Windows. Return the built-in Get-FileHash command matching the SHA256SUMS.txt format so no extra tool install is needed.</p>
        </details>
        <div class="wb-msg-ai">
          Run this in PowerShell inside the folder containing the downloaded ZIP:
          <pre class="wb-code">Get-FileHash .\\Nothing-v2.3.0-win-x64.zip -Algorithm SHA256
Get-Content .\\SHA256SUMS.txt</pre>
        </div>
      `,
    },
    docs: {
      title: 'Nothing · Document Attachments (up to 250 pages)',
      model: 'vision auto-switch',
      html: `
        <div style="display:flex; flex-wrap:wrap; gap:8px;">
          <span class="attach-chip">Q4-Report.pdf · 142 pages</span>
          <span class="attach-chip">Architecture-Deck.pptx · 28 slides</span>
          <span class="attach-chip">metrics.csv · 310 KB</span>
        </div>
        <div class="wb-msg-user">Cross-check the deployment milestones in the PDF against slide 12.</div>
        <div class="wb-msg-ai">
          Nothing reads both selectable text and rendered pages/slides — including scans, diagrams, charts, and photos — reviewing long files in batches while keeping attachments active across follow-up questions in the same chat.
          <div class="wb-widget" style="margin-top:12px;">
            <div class="wb-widget-title"><span>Supported import limits</span></div>
            <div style="display:grid; gap:6px; font-size:0.84rem; color:var(--secondary);">
              <div>PDF / DOCX / DOC / ODT / RTF / PPTX / PPT / PPSX / ODP: <strong>250 pages or slides · 100 MB</strong></div>
              <div>TXT / Markdown / CSV / TSV / LOG / JSON / XML: <strong>4 MB · 1M characters</strong></div>
            </div>
          </div>
        </div>
      `,
    },
    providers: {
      title: 'Nothing · Local Slots & Multi-Provider Manager',
      model: 'Ctrl+0 through Ctrl+9',
      html: `
        <div class="wb-msg-ai">
          Use up to 10 local GGUF slots for instant switching, plus any number of remote API providers with DPAPI-encrypted keys and automatic 429 cooldown failover.
          <div class="wb-widget" style="margin-top:12px; display:grid; gap:8px; font-size:0.85rem;">
            <div style="display:flex; justify-content:space-between;"><span>ChatGPT Subscription</span><span class="mono muted">OAuth 2.0 PKCE</span></div>
            <div style="display:flex; justify-content:space-between;"><span>OpenAI · Anthropic · Gemini</span><span class="mono muted">Multi-key pool</span></div>
            <div style="display:flex; justify-content:space-between;"><span>OpenRouter · Groq · DeepSeek · Mistral · xAI</span><span class="mono muted">DPAPI encrypted</span></div>
            <div style="display:flex; justify-content:space-between;"><span>Ollama · LM Studio · Custom OpenAI URL</span><span class="mono muted">Loopback no-key</span></div>
            <div style="display:flex; justify-content:space-between;"><span>Local GGUF (llama.cpp Vulkan / CPU)</span><span class="ok-tag mono">100% offline</span></div>
          </div>
        </div>
      `,
    },
  };

  function setChatTab(key) {
    const view = chatViews[key];
    if (!view || !wbBody) return;
    wbTitle.textContent = view.title;
    wbModel.textContent = view.model;
    wbBody.innerHTML = view.html;
    if (window.gsap && !reducedMotion) {
      window.gsap.fromTo(wbBody, { opacity: 0.35, y: 8 }, { opacity: 1, y: 0, duration: 0.25, ease: 'power2.out' });
    }
    document.querySelectorAll('[data-chat-tab]').forEach((b) => {
      const on = b.dataset.chatTab === key;
      b.classList.toggle('active', on);
      b.setAttribute('aria-selected', String(on));
    });
  }

  document.querySelectorAll('[data-chat-tab]').forEach((b) => {
    b.addEventListener('click', () => setChatTab(b.dataset.chatTab));
  });
  setChatTab('widgets');

  // --- Interactive Computer Use Config Preview ---
  const cuState = { engine: 'local', profile: 'fast', sec: 'smart', posture: 'drive' };
  const cuDetailTitle = document.getElementById('cuDetailTitle');
  const cuDetailDesc = document.getElementById('cuDetailDesc');
  const cuDetailList = document.getElementById('cuDetailList');
  const cuSettingsImg = document.getElementById('cuSettingsImg');
  const cuSettingsCaption = document.getElementById('cuSettingsCaption');

  const secNotes = {
    smart: 'Security tier <strong>Smart</strong>: asks before risky actions (payments, deletes, credentials, shell commands).',
    asking: 'Security tier <strong>Asking</strong>: confirms every mutating action, including Tier-0 instant commands.',
    turbo: 'Security tier <strong>Turbo</strong>: full local access with no confirmation prompts (external MCP stays human-gated).',
  };
  const postureNotes = {
    drive: 'Execution posture <strong>Drive</strong>: full guarded control with double-tap Esc override and undo stack.',
    dryrun: 'Execution posture <strong>Dry Run</strong>: previews exact redacted actions on screen without injecting clicks or keys.',
    tutor: 'Execution posture <strong>Tutor (Guide only)</strong>: draws callouts while you drive; SendInput mutations stay hard-blocked at 0.',
  };

  function updateCuPreview() {
    if (!cuDetailTitle) return;
    if (cuState.engine === 'cloud') {
      cuDetailTitle.textContent = 'Cloud · Direct ChatGPT OAuth';
      cuDetailDesc.textContent = 'Signs straight into auth.openai.com over OAuth 2.0 PKCE (S256). Tokens stay DPAPI-encrypted locally, and you pick any account-supported model and thinking level (Off to XHigh).';
      cuSettingsImg.src = 'media/computer-use-settings-cloud.png';
      cuSettingsImg.alt = 'Nothing Computer Use Settings — Cloud ChatGPT Mode';
      cuSettingsCaption.textContent = 'Real UI capture: Direct ChatGPT subscription sign-in with dynamic model and reasoning pickers.';
    } else if (cuState.profile === 'fast') {
      cuDetailTitle.textContent = 'Local · Fast mode on your GPU';
      cuDetailDesc.textContent = 'Prioritizes dedicated-GPU speed with Qwen3.8-4B-Distill and an optional Vocaela-500M visual sidecar, falling back cleanly to MiniCPM5-2B or Qwen3.8-2B when VRAM is tight.';
      cuSettingsImg.src = 'media/computer-use-settings-local.png';
      cuSettingsImg.alt = 'Nothing Computer Use Settings — Local On-Device Mode';
      cuSettingsCaption.textContent = 'Real UI capture: Hardware-adaptive Local mode inspecting live RAM, CPU threads, and Vulkan VRAM.';
    } else {
      cuDetailTitle.textContent = 'Local · Smart mode with built-in vision';
      cuDetailDesc.textContent = 'Prioritizes accuracy with Qwen3.5-4B vision, automatically layer-splitting across dedicated and integrated GPUs when VRAM is limited, with deterministic zero-VLM chess tracking.';
      cuSettingsImg.src = 'media/computer-use-settings-local.png';
      cuSettingsImg.alt = 'Nothing Computer Use Settings — Local On-Device Mode';
      cuSettingsCaption.textContent = 'Real UI capture: Hardware-adaptive Local mode sizing context and GPU offload for your machine.';
    }
    cuDetailList.innerHTML = `
      <li>Multi-tier grounding: Windows UIA3, Chrome/Edge CDP, OCR fallback, and Set-of-Mark vision.</li>
      <li>${secNotes[cuState.sec]}</li>
      <li>${postureNotes[cuState.posture]}</li>
      <li>Bilingual English and Hinglish zero-LLM instant commands for volume, brightness, tabs, and app launch.</li>
    `;
  }

  function bindSeg(attr, key) {
    document.querySelectorAll(`[${attr}]`).forEach((btn) => {
      btn.addEventListener('click', () => {
        cuState[key] = btn.getAttribute(attr);
        document.querySelectorAll(`[${attr}]`).forEach((b) => {
          const on = b === btn;
          b.classList.toggle('active', on);
          b.setAttribute('aria-selected', String(on));
        });
        updateCuPreview();
      });
    });
  }
  bindSeg('data-cu-engine', 'engine');
  bindSeg('data-cu-profile', 'profile');
  bindSeg('data-cu-sec', 'sec');
  bindSeg('data-cu-posture', 'posture');
  updateCuPreview();

  // --- Interactive 9-Anchor Skydive Monitor ---
  const anchorPositions = {
    tl: { top: '22%', left: '5%', tx: '0%', ty: '0%' },
    tc: { top: '22%', left: '50%', tx: '-50%', ty: '0%' },
    tr: { top: '22%', left: '95%', tx: '-100%', ty: '0%' },
    ml: { top: '52%', left: '5%', tx: '0%', ty: '-50%' },
    cc: { top: '52%', left: '50%', tx: '-50%', ty: '-50%' },
    mr: { top: '52%', left: '95%', tx: '-100%', ty: '-50%' },
    bl: { top: '86%', left: '5%', tx: '0%', ty: '-100%' },
    bc: { top: '86%', left: '50%', tx: '-50%', ty: '-100%' },
    br: { top: '86%', left: '95%', tx: '-100%', ty: '-100%' },
  };
  const floatingLabel = document.getElementById('floatingPreviewLabel');
  document.querySelectorAll('[data-anchor]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const pos = anchorPositions[btn.dataset.anchor];
      if (!pos || !floatingLabel) return;
      floatingLabel.style.top = pos.top;
      floatingLabel.style.left = pos.left;
      floatingLabel.style.transform = `translate(${pos.tx}, ${pos.ty})`;
      document.querySelectorAll('[data-anchor]').forEach((b) => b.classList.toggle('active', b === btn));
    });
  });

  // --- Sensitive-Window Blackout Toggle ---
  const blackoutBtn = document.getElementById('blackoutToggleBtn');
  const blackoutWin = document.getElementById('blackoutWindow');
  blackoutBtn?.addEventListener('click', () => {
    const masked = blackoutWin.classList.toggle('masked');
    blackoutBtn.setAttribute('aria-pressed', String(masked));
    blackoutBtn.textContent = masked ? 'Blackout: ON' : 'Blackout: OFF (unmasked preview)';
  });

  // --- MCP & Local API Snippets ---
  const mcpSnippets = {
    claude: {
      label: 'Claude Code · .mcp.json (opt-in /mcp/computer-use)',
      code: `{
  "mcpServers": {
    "nothing-computer-use": {
      "type": "http",
      "url": "http://127.0.0.1:17870/mcp/computer-use",
      "headers": {
        "Authorization": "Bearer <YOUR_CU_MCP_KEY>"
      }
    }
  }
}`,
    },
    codex: {
      label: 'Codex CLI · config.toml',
      code: `[mcp_servers.nothing_cu]
url = "http://127.0.0.1:17870/mcp/computer-use"
bearer_token_env_var = "NOTHING_CU_MCP_KEY"`,
    },
    cursor: {
      label: 'Cursor / OpenCode · mcp.json',
      code: `{
  "mcpServers": {
    "nothing_images": {
      "url": "http://127.0.0.1:17870/mcp",
      "headers": {
        "Authorization": "Bearer <YOUR_IMAGE_MCP_KEY>"
      }
    }
  }
}`,
    },
    hermes: {
      label: 'Hermes Agent · image MCP',
      code: `mcp_servers:
  nothing_images:
    url: http://127.0.0.1:17870/mcp
    headers:
      Authorization: "Bearer \${NOTHING_IMAGE_MCP_KEY}"
    tool_timeout: 600`,
    },
    curl: {
      label: 'OpenAI-compatible REST · 127.0.0.1:17870/v1',
      code: `curl http://127.0.0.1:17870/v1/chat/completions \\
  -H "Authorization: Bearer $NOTHING_API_KEY" \\
  -H "Content-Type: application/json" \\
  -d '{
    "model": "nothing-0",
    "messages": [{"role": "user", "content": "Hello from local API"}]
  }'`,
    },
  };

  const mcpLabel = document.getElementById('mcpLabel');
  const mcpCode = document.getElementById('mcpCode');
  function setMcpTab(key) {
    const s = mcpSnippets[key];
    if (!s || !mcpCode) return;
    mcpLabel.textContent = s.label;
    mcpCode.textContent = s.code;
    document.querySelectorAll('[data-mcp-tab]').forEach((b) => {
      const on = b.dataset.mcpTab === key;
      b.classList.toggle('active', on);
      b.setAttribute('aria-selected', String(on));
    });
  }
  document.querySelectorAll('[data-mcp-tab]').forEach((b) => {
    b.addEventListener('click', () => setMcpTab(b.dataset.mcpTab));
  });
  setMcpTab('claude');

  function bindCopy(btnId, srcId) {
    const btn = document.getElementById(btnId);
    const src = document.getElementById(srcId);
    btn?.addEventListener('click', async () => {
      if (!src) return;
      try {
        await navigator.clipboard.writeText(src.textContent || '');
        const prev = btn.textContent;
        btn.textContent = 'Copied';
        setTimeout(() => { btn.textContent = prev; }, 1600);
      } catch {
        btn.textContent = 'Select & copy';
      }
    });
  }
  bindCopy('mcpCopyBtn', 'mcpCode');
  bindCopy('srcCopyBtn', 'srcCode');

  // --- GSAP 3.15 Choreography (gracefully skips if offline or reduced-motion) ---
  window.addEventListener('DOMContentLoaded', () => {
    if (!window.gsap || reducedMotion) return;
    const { gsap, ScrollTrigger, SplitText } = window;
    if (ScrollTrigger) gsap.registerPlugin(ScrollTrigger);
    if (SplitText) gsap.registerPlugin(SplitText);

    // SplitText masked hero headline reveal
    const h1 = document.getElementById('heroHeadline');
    if (h1 && SplitText) {
      const split = SplitText.create(h1, { type: 'lines,words', mask: 'lines' });
      gsap.from(split.words, {
        yPercent: 108,
        duration: 0.78,
        stagger: 0.045,
        ease: 'power3.out',
        clearProps: 'transform',
      });
    }

    gsap.from('.hero-meta, .hero-lead, .hero-cta, .hero-facts', {
      opacity: 0,
      y: 20,
      duration: 0.65,
      stagger: 0.08,
      ease: 'power2.out',
      clearProps: 'transform,opacity',
    });

    gsap.from('.hero-stage', {
      opacity: 0,
      y: 28,
      duration: 0.75,
      delay: 0.18,
      ease: 'power3.out',
      clearProps: 'transform,opacity',
    });

    if (ScrollTrigger) {
      gsap.utils.toArray('.section-head, .ledger-item, .tool-panel, .dl-card, .tl-row, .graph-strip').forEach((el) => {
        gsap.from(el, {
          opacity: 0.45,
          y: 16,
          duration: 0.45,
          ease: 'power2.out',
          clearProps: 'transform,opacity',
          scrollTrigger: {
            trigger: el,
            start: 'top 94%',
            once: true,
          },
        });
      });
    }
  });
})();
