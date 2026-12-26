// Nothing v2.3.0 — Flagship Interactive Motion & Experience Layer
// Powered by Lenis smooth scroll + GSAP 3.15 (ScrollTrigger, SplitText, Flip)

(function () {
  let reducedMotion = false;
  try { reducedMotion = localStorage.getItem('nothing_motion') === 'reduced'; } catch {}
  if (reducedMotion) document.documentElement.setAttribute('data-motion', 'reduced');
  const motionToggleBtn = document.getElementById('motionToggleBtn');
  if (motionToggleBtn) {
    motionToggleBtn.textContent = reducedMotion ? 'Motion: Reduced' : 'Motion: Full';
    motionToggleBtn.setAttribute('aria-pressed', String(reducedMotion));
    motionToggleBtn.addEventListener('click', () => {
      const next = !reducedMotion;
      try { localStorage.setItem('nothing_motion', next ? 'reduced' : 'full'); } catch {}
      location.reload();
    });
  }
  const finePointer = window.matchMedia && window.matchMedia('(hover: hover) and (pointer: fine)').matches;
  const urlParams = new URLSearchParams(window.location.search);
  const deepLinkedClip = urlParams.get('play');

  // --- Helper: Smooth scroll target (Lenis when active, native otherwise) ---
  let lenis = null;
  function smoothScrollTo(target, offset = -64) {
    const el = typeof target === 'string' ? document.querySelector(target) : target;
    if (!el) return;
    if (lenis) {
      lenis.scrollTo(el, { offset, duration: 1.05, easing: (t) => 1 - Math.pow(1 - t, 4) });
    } else {
      el.scrollIntoView({ behavior: reducedMotion ? 'auto' : 'smooth', block: 'start' });
    }
  }

  // --- Boot Preloader Curtain (skipped for reduced-motion or direct ?play= links) ---
  const preloader = document.getElementById('preloader');
  const preloaderPct = document.getElementById('preloaderPct');
  const preloaderBar = document.getElementById('preloaderBar');
  let heroRevealFn = null;

  function dismissPreloaderImmediate() {
    if (!preloader) return;
    preloader.classList.add('is-hidden');
  }

  function runPreloader() {
    let seenBoot = false;
    try { seenBoot = sessionStorage.getItem('nothing_seen_boot') === '1'; } catch {}
    if (!preloader || reducedMotion || deepLinkedClip || seenBoot) {
      dismissPreloaderImmediate();
      if (heroRevealFn) heroRevealFn(0);
      return;
    }
    try { sessionStorage.setItem('nothing_seen_boot', '1'); } catch {}
    const start = performance.now();
    const dur = 520;
    let released = false;

    const release = () => {
      if (released) return;
      released = true;
      preloader.classList.add('is-done');
      if (heroRevealFn) heroRevealFn(0.06);
      setTimeout(() => preloader.classList.add('is-hidden'), 640);
    };

    // Hard failsafe so the curtain can never hang on throttled tabs or mobile
    setTimeout(release, 950);

    function tick(now) {
      const p = Math.min(1, (now - start) / dur);
      const eased = 1 - Math.pow(1 - p, 3);
      if (preloaderPct) preloaderPct.textContent = `${String(Math.round(eased * 100)).padStart(2, '0')}%`;
      if (preloaderBar) preloaderBar.style.transform = `scaleX(${eased})`;
      if (p < 1) {
        requestAnimationFrame(tick);
      } else {
        setTimeout(release, 60);
      }
    }
    requestAnimationFrame(tick);
  }

  // --- Sticky Floating Glass Island Nav ---
  const nav = document.getElementById('siteNav');
  const scrollProgress = document.getElementById('scrollProgress');

  function updateChromeOnScroll() {
    const sy = window.scrollY || 0;
    if (nav) nav.classList.toggle('scrolled', sy > 36);
    if (scrollProgress) {
      const max = Math.max(1, document.documentElement.scrollHeight - window.innerHeight);
      scrollProgress.style.transform = `scaleX(${Math.min(1, Math.max(0, sy / max))})`;
    }
  }
  window.addEventListener('scroll', updateChromeOnScroll, { passive: true });
  updateChromeOnScroll();

  // --- Intercept in-page anchor links for butter-smooth Lenis glide ---
  document.querySelectorAll('a[href^="#"]').forEach((link) => {
    const href = link.getAttribute('href');
    if (!href || href === '#' || href === '#main') return;
    link.addEventListener('click', (e) => {
      const target = document.querySelector(href);
      if (!target) return;
      e.preventDefault();
      if (mobileMenu?.classList.contains('open')) {
        mobileMenu.classList.remove('open');
        navToggle?.setAttribute('aria-expanded', 'false');
      }
      smoothScrollTo(target, href === '#top' ? 0 : -64);
    });
  });

  // --- Mobile Menu (animated hamburger morph -> X) ---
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

  // --- Chapter Rail & Active Nav Spy ---
  const chapterIds = ['top', 'spatial', 'demos', 'chat', 'tools', 'computer-use', 'overlays', 'privacy', 'mcp', 'download'];
  const chapterTicks = [...document.querySelectorAll('.ch-tick')];
  const navLinks = [...document.querySelectorAll('.nav-links a[href^="#"]')];

  if ('IntersectionObserver' in window) {
    const spy = new IntersectionObserver(
      (entries) => {
        entries.forEach((entry) => {
          if (!entry.isIntersecting) return;
          const id = entry.target.id;
          chapterTicks.forEach((t) => t.classList.toggle('active', t.dataset.ch === id));
          navLinks.forEach((a) => a.classList.toggle('is-current', a.getAttribute('href') === `#${id}`));
        });
      },
      { rootMargin: '-38% 0px -52% 0px', threshold: 0 }
    );
    chapterIds.forEach((id) => {
      const el = document.getElementById(id);
      if (el) spy.observe(el);
    });
  }

  // --- Sliding Pill Indicator Helper ---
  function attachSlidingPill(container, itemSelector) {
    if (!container) return () => {};
    container.classList.add('has-slider');
    const slider = document.createElement('span');
    slider.className = 'tab-slider';
    slider.setAttribute('aria-hidden', 'true');
    container.prepend(slider);

    function sync() {
      const active = container.querySelector(`${itemSelector}.active`);
      if (!active) {
        slider.style.opacity = '0';
        return;
      }
      slider.style.opacity = '1';
      slider.style.width = `${active.offsetWidth}px`;
      slider.style.height = `${active.offsetHeight}px`;
      slider.style.transform = `translate3d(${active.offsetLeft}px, ${active.offsetTop}px, 0)`;
    }

    requestAnimationFrame(sync);
    document.fonts?.ready?.then(() => requestAnimationFrame(sync));
    window.addEventListener('resize', sync, { passive: true });
    return sync;
  }

  // --- Interactive Hero HUD Command Preview ---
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
  const hudModeRow = document.querySelector('.hud-mode-row');
  const hudChips = [...document.querySelectorAll('[data-hud-mode]')];
  const syncHudPill = attachSlidingPill(hudModeRow, '.mode-chip');
  let activeHudIdx = 0;
  let hudUserInteracted = false;
  let typeTimer = null;

  function setHudMode(key, animateType = false) {
    const info = hudModes[key];
    if (!info || !hudPreview) return;
    activeHudIdx = hudOrder.indexOf(key);
    hudPreview.dataset.mode = key;
    hudModeBadge.textContent = info.badge;
    hudCaption.textContent = info.caption;
    hudChips.forEach((b) => {
      const on = b.dataset.hudMode === key;
      b.classList.toggle('active', on);
      b.setAttribute('aria-selected', String(on));
    });
    syncHudPill();

    if (typeTimer) clearInterval(typeTimer);
    if (animateType && !reducedMotion) {
      let i = 0;
      const targetText = info.prompt;
      hudInputText.textContent = '';
      typeTimer = setInterval(() => {
        i += 2;
        hudInputText.textContent = targetText.slice(0, i);
        if (i >= targetText.length) {
          clearInterval(typeTimer);
          typeTimer = null;
        }
      }, 18);
    } else {
      hudInputText.textContent = info.prompt;
    }

    if (window.gsap && !reducedMotion) {
      window.gsap.fromTo(
        [hudModeBadge, hudCaption],
        { opacity: 0.3, y: 5 },
        { opacity: 1, y: 0, duration: 0.3, stagger: 0.04, ease: 'power2.out' }
      );
    }
  }

  hudChips.forEach((b) =>
    b.addEventListener('click', () => {
      hudUserInteracted = true;
      setHudMode(b.dataset.hudMode, true);
    })
  );
  document.getElementById('hudNextBtn')?.addEventListener('click', () => {
    hudUserInteracted = true;
    setHudMode(hudOrder[(activeHudIdx + 1) % hudOrder.length], true);
  });
  document.getElementById('hudOrbToggle')?.addEventListener('click', () => {
    hudUserInteracted = true;
    setHudMode(hudOrder[(activeHudIdx + 1) % hudOrder.length], true);
  });

  // Gentle ambient showcase cycling until the user interacts (paused off-screen or reduced motion)
  if (!reducedMotion && hudPreview) {
    let hudInView = true;
    if ('IntersectionObserver' in window) {
      new IntersectionObserver((e) => { hudInView = e[0]?.isIntersecting ?? true; }).observe(hudPreview);
    }
    setInterval(() => {
      if (hudUserInteracted || !hudInView || document.hidden) return;
      setHudMode(hudOrder[(activeHudIdx + 1) % hudOrder.length], true);
    }, 5200);
  }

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
    if (window.gsap && !reducedMotion) {
      window.gsap.fromTo(
        [theaterTitle, theaterSpeed, theaterSummary],
        { opacity: 0.25, y: 6 },
        { opacity: 1, y: 0, duration: 0.34, stagger: 0.03, ease: 'power2.out' }
      );
    }
    document.querySelectorAll('.clip-btn').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.clipId === clip.id);
    });
    if (autoPlay) {
      theaterVideo.muted = true;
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
      btn.className = 'clip-btn spotlight-card';
      btn.dataset.clipId = clip.id;
      btn.dataset.cursor = 'PLAY';
      btn.disabled = !clip.available;
      btn.innerHTML = `
        <div class="clip-btn-top">
          <span class="clip-btn-title">${clip.title}</span>
          <span class="clip-btn-time">${clip.available ? clip.runtime : 'Pending'}</span>
        </div>
        <div class="clip-btn-desc">${clip.tag} — ${clip.summary}</div>
      `;
      if (clip.available) {
        btn.addEventListener('click', () => loadClip(clip, true));
      }
      clipSidebar.appendChild(btn);
    });

    const initial = demos.find((c) => c.id === deepLinkedClip && c.available) || demos.find((c) => c.available);
    if (initial) {
      loadClip(initial, Boolean(deepLinkedClip));
      if (deepLinkedClip) {
        setTimeout(() => smoothScrollTo('#demos', -64), 120);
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
    if (first) setTimeout(() => loadClip(first, true), 380);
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
      window.gsap.fromTo(wbBody, { opacity: 0.25, y: 10 }, { opacity: 1, y: 0, duration: 0.34, ease: 'power3.out' });
      const fills = wbBody.querySelectorAll('.bar-fill');
      if (fills.length) {
        window.gsap.fromTo(fills, { scaleX: 0, transformOrigin: 'left center' }, { scaleX: 1, duration: 0.65, stagger: 0.08, ease: 'expo.out' });
      }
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
    if (window.gsap && !reducedMotion) {
      window.gsap.fromTo(
        [cuDetailTitle, cuDetailDesc, cuDetailList],
        { opacity: 0.3, y: 6 },
        { opacity: 1, y: 0, duration: 0.3, stagger: 0.03, ease: 'power2.out' }
      );
    }
  }

  function bindSeg(attr, key) {
    const btns = [...document.querySelectorAll(`[${attr}]`)];
    const parent = btns[0]?.parentElement;
    const syncPill = parent ? attachSlidingPill(parent, 'button') : () => {};
    btns.forEach((btn) => {
      btn.addEventListener('click', () => {
        cuState[key] = btn.getAttribute(attr);
        btns.forEach((b) => {
          const on = b === btn;
          b.classList.toggle('active', on);
          b.setAttribute('aria-selected', String(on));
        });
        syncPill();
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
    if (window.gsap && !reducedMotion) {
      window.gsap.fromTo(mcpCode, { opacity: 0.25, y: 6 }, { opacity: 1, y: 0, duration: 0.25, ease: 'power2.out' });
    }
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
    if (btn) btn.dataset.cursor = 'COPY';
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

  // --- Upgrade cards with Specular Spotlight Sheen & Gentle 3D Tilt ---
  const spotlightSelectors = [
    '.video-stage', '.specs-card', '.dl-card', '.tool-panel',
    '.workbench', '.code-card', '.terminal-box', '.blackout-demo',
    '.engine-detail-box', '.hardware-callout', '.graph-strip', '.ledger-item'
  ];
  document.querySelectorAll(spotlightSelectors.join(',')).forEach((el) => {
    el.classList.add('spotlight-card');
  });

  if (finePointer && !reducedMotion) {
    document.querySelectorAll('.dl-card, .media-frame').forEach((card) => {
      card.classList.add('tilt-card');
      card.addEventListener('pointermove', (e) => {
        const r = card.getBoundingClientRect();
        const px = (e.clientX - r.left) / Math.max(r.width, 1) - 0.5;
        const py = (e.clientY - r.top) / Math.max(r.height, 1) - 0.5;
        card.classList.add('is-tilting');
        card.style.transform = `perspective(900px) rotateY(${(px * 4.5).toFixed(2)}deg) rotateX(${(-py * 4.5).toFixed(2)}deg) translateY(-2px)`;
      });
      card.addEventListener('pointerleave', () => {
        card.classList.remove('is-tilting');
        card.style.transform = '';
      });
    });

    // Single delegated pointermove for spotlight coordinates (zero layout thrash)
    document.addEventListener('pointermove', (e) => {
      const card = e.target?.closest?.('.spotlight-card');
      if (!card) return;
      const r = card.getBoundingClientRect();
      card.style.setProperty('--mx', `${e.clientX - r.left}px`);
      card.style.setProperty('--my', `${e.clientY - r.top}px`);
    }, { passive: true });
  }

  // --- Screenshot Lightbox Viewer ---
  const lightbox = document.getElementById('lightbox');
  const lightboxImg = document.getElementById('lightboxImg');
  const lightboxCap = document.getElementById('lightboxCap');
  const lightboxClose = document.getElementById('lightboxClose');
  const lightboxBackdrop = document.getElementById('lightboxBackdrop');

  function openLightbox(src, alt) {
    if (!lightbox || !lightboxImg) return;
    lightboxImg.src = src;
    lightboxImg.alt = alt || '';
    if (lightboxCap) lightboxCap.textContent = alt || '';
    lightbox.hidden = false;
    lenis?.stop();
    requestAnimationFrame(() => lightbox.classList.add('is-open'));
  }

  function closeLightbox() {
    if (!lightbox || lightbox.hidden) return;
    lightbox.classList.remove('is-open');
    setTimeout(() => {
      lightbox.hidden = true;
      lenis?.start();
    }, 240);
  }

  document.querySelectorAll('.media-frame img, #cuSettingsImg').forEach((img) => {
    img.dataset.cursor = 'VIEW';
    img.style.cursor = finePointer ? 'none' : 'zoom-in';
    img.addEventListener('click', () => openLightbox(img.currentSrc || img.src, img.alt));
  });
  lightboxClose?.addEventListener('click', closeLightbox);
  lightboxBackdrop?.addEventListener('click', closeLightbox);
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') closeLightbox();
  });

  // --- Precision Custom Cursor + Magnetic Controls (fine-pointer desktop only) ---
  const cursorDot = document.getElementById('cursorDot');
  const cursorRing = document.getElementById('cursorRing');
  const cursorTag = document.getElementById('cursorTag');

  if (finePointer && !reducedMotion && cursorDot && cursorRing) {
    document.body.classList.add('has-custom-cursor');
    let cx = -100, cy = -100, rx = -100, ry = -100;
    let cursorVisible = false;

    const showCursor = () => {
      if (cursorVisible) return;
      cursorVisible = true;
      cursorDot.style.opacity = '1';
      cursorRing.style.opacity = '1';
    };

    window.addEventListener('pointermove', (e) => {
      cx = e.clientX;
      cy = e.clientY;
      showCursor();
      cursorDot.style.transform = `translate3d(${cx}px, ${cy}px, 0)`;

      const tagged = e.target?.closest?.('[data-cursor]');
      const interactive = e.target?.closest?.('a, button, summary, label, .clip-btn');
      if (tagged && cursorTag) {
        cursorTag.textContent = tagged.dataset.cursor;
        cursorRing.classList.add('is-tag');
        cursorRing.classList.remove('is-hover');
      } else if (interactive) {
        cursorRing.classList.add('is-hover');
        cursorRing.classList.remove('is-tag');
      } else {
        cursorRing.classList.remove('is-hover', 'is-tag');
      }
    }, { passive: true });

    window.addEventListener('pointerdown', () => {
      cursorDot.classList.add('is-down');
      cursorRing.classList.add('is-down');
    }, { passive: true });
    window.addEventListener('pointerup', () => {
      cursorDot.classList.remove('is-down');
      cursorRing.classList.remove('is-down');
    }, { passive: true });
    document.addEventListener('mouseleave', () => {
      cursorVisible = false;
      cursorDot.style.opacity = '0';
      cursorRing.style.opacity = '0';
    });

    (function followRing() {
      rx += (cx - rx) * 0.16;
      ry += (cy - ry) * 0.16;
      cursorRing.style.transform = `translate3d(${rx.toFixed(1)}px, ${ry.toFixed(1)}px, 0)`;
      requestAnimationFrame(followRing);
    })();

    // Magnetic micro-pull on primary buttons & send trigger
    document.querySelectorAll('.btn-primary, .btn-secondary, .hud-send, .hud-orb-btn').forEach((btn) => {
      btn.addEventListener('pointermove', (e) => {
        const r = btn.getBoundingClientRect();
        const dx = (e.clientX - (r.left + r.width / 2)) * 0.16;
        const dy = (e.clientY - (r.top + r.height / 2)) * 0.22;
        btn.style.transform = `translate3d(${dx.toFixed(1)}px, ${dy.toFixed(1)}px, 0)`;
      });
      btn.addEventListener('pointerleave', () => {
        btn.style.transform = '';
      });
    });

    if (theaterVideo) theaterVideo.dataset.cursor = 'PLAY';
  }

  // --- Lenis Smooth Scroll + GSAP 3.15 Scrubbed Cinema Choreography ---
  window.addEventListener('DOMContentLoaded', () => {
    const hasGsap = Boolean(window.gsap);
    const { gsap, ScrollTrigger, SplitText } = window;

    // Lenis inertial scrolling synced strictly with GSAP ticker (desktop non-reduced)
    if (!reducedMotion && window.Lenis && finePointer) {
      lenis = new window.Lenis({
        duration: 1.08,
        easing: (t) => Math.min(1, 1.001 - Math.pow(2, -10 * t)),
        smoothWheel: true,
        touchMultiplier: 1.2,
      });
      if (hasGsap && ScrollTrigger) {
        lenis.on('scroll', ScrollTrigger.update);
        gsap.ticker.add((time) => lenis.raf(time * 1000));
        gsap.ticker.lagSmoothing(0);
      } else {
        const raf = (t) => {
          lenis.raf(t);
          requestAnimationFrame(raf);
        };
        requestAnimationFrame(raf);
      }
    }

    if (hasGsap && ScrollTrigger) gsap.registerPlugin(ScrollTrigger);
    if (hasGsap && SplitText) gsap.registerPlugin(SplitText);

    // Hero opening timeline (triggered smoothly right as preloader lifts!)
    heroRevealFn = (delay = 0) => {
      if (!hasGsap || reducedMotion) return;
      const h1 = document.getElementById('heroHeadline');
      if (h1 && SplitText) {
        const split = SplitText.create(h1, { type: 'lines,words', mask: 'lines' });
        gsap.from(split.words, {
          yPercent: 112,
          opacity: 0,
          duration: 0.92,
          delay,
          stagger: 0.055,
          ease: 'power4.out',
          clearProps: 'transform,opacity',
        });
      }
      gsap.from('.hero-lead, .hero-cta, .hero-facts', {
        opacity: 0,
        y: 26,
        duration: 0.85,
        delay: delay + 0.16,
        stagger: 0.09,
        ease: 'power3.out',
        clearProps: 'transform,opacity',
      });
      gsap.from('.hero-canvas', {
        scale: 1.08,
        opacity: 0,
        duration: 1.25,
        delay,
        ease: 'power3.out',
        clearProps: 'transform,opacity',
      });
      gsap.from('.hero-stage', {
        opacity: 0,
        y: 36,
        scale: 0.96,
        duration: 0.88,
        delay: delay + 0.28,
        ease: 'power3.out',
        clearProps: 'transform,opacity',
      });
    };

    runPreloader();

    if (!hasGsap || reducedMotion || !ScrollTrigger) return;

    // Hero scroll-scrubbed depth dissolve
    gsap.to('.hero-copy', {
      yPercent: -14,
      opacity: 0.28,
      ease: 'none',
      scrollTrigger: {
        trigger: '.hero',
        start: 'top top',
        end: 'bottom top',
        scrub: 0.6,
      },
    });

    // Tabular numeral count-up on architectural ledger strip
    document.querySelectorAll('.ledger-val[data-count]').forEach((el) => {
      const target = Number(el.dataset.count || 0);
      const suffix = el.dataset.suffix || '';
      const counter = { val: 0 };
      ScrollTrigger.create({
        trigger: el,
        start: 'top 90%',
        once: true,
        onEnter: () => {
          if (target === 0) {
            el.textContent = `0${suffix}`;
            return;
          }
          gsap.to(counter, {
            val: target,
            duration: 1.2,
            ease: 'power3.out',
            onUpdate: () => { el.textContent = `${Math.round(counter.val)}${suffix}`; },
          });
        },
      });
    });

    // Scrubbed 3D straightening of the Video Theater stage
    gsap.fromTo(
      '.video-stage',
      { rotateX: 8, scale: 0.92, y: 40, opacity: 0.65 },
      {
        rotateX: 0,
        scale: 1,
        y: 0,
        opacity: 1,
        ease: 'none',
        scrollTrigger: {
          trigger: '#demos',
          start: 'top 92%',
          end: 'top 25%',
          scrub: 0.6,
        },
      }
    );

    // --- IMMERSIVE 3D SCROLL-DRIVEN SPATIAL SHOWCASE ---
    const spatialSection = document.getElementById('spatial');
    const spatialRig = document.getElementById('spatialRig');
    const spPlanes = [...document.querySelectorAll('.sp-plane')];
    const spShutter = document.getElementById('spShutter');
    const spStepPill = document.getElementById('spStepPill');
    const spTitle = document.getElementById('spTitle');
    const spDesc = document.getElementById('spDesc');
    const spBarFill = document.getElementById('spBarFill');
    const spJumps = [...document.querySelectorAll('.sp-jump')];

    const spChapters = [
      { at: 0.0, pill: 'Layer 01 of 05', title: 'One unified desktop slab.', desc: 'Scroll to pull Nothing apart in 3D space — inspecting every real layer from the unified Settings Hub and hardware-adaptive llama.cpp engine to live 1× automation and floating overlays.' },
      { at: 0.22, pill: 'Layer 02 of 05', title: 'Five real planes in Z-space.', desc: 'Settings Hub, Local 4 GB VRAM inference, direct ChatGPT OAuth, unedited 1× Computer Use execution, and floating widgets — cleanly decoupled in one native .NET 10 WPF app.' },
      { at: 0.46, pill: 'Layer 03 of 05', title: 'Local GPU or Cloud OAuth.', desc: 'Switch engines instantaneously without changing workflows. Run offline Qwen models across Vulkan and CPU, or sign directly into your ChatGPT subscription over OAuth 2.0 PKCE.' },
      { at: 0.68, pill: 'Layer 04 of 05', title: 'Live action & floating overlays.', desc: 'UIA3 row disambiguation drives real desktop apps at 1× speed while timers, interactive checklists, and live RPS scoreboards float cleanly above every window.' },
      { at: 0.88, pill: 'Layer 05 of 05', title: 'Masked in pixels before vision.', desc: 'Password managers, credential prompts, and sensitive windows are blacked out to BGRA (0, 0, 0, 255) before OCR, Set-of-Mark, cloud vision, or MCP ever touch the frame.' },
    ];

    if (spatialSection && spatialRig && spPlanes.length === 5) {
      let spProgress = 0;
      let spTargetYaw = 0;
      let spTargetPitch = 0;
      let spCurYaw = 0;
      let spCurPitch = 0;
      let spChapterIdx = -1;

      const lerp = (a, b, t) => a + (b - a) * t;
      const clamp01 = (v) => Math.max(0, Math.min(1, v));
      const smooth = (t) => t * t * (3 - 2 * t);

      function applySpatialFrame(p) {
        // Compute camera pose across 5 dramatic scroll beats
        let rigRx = 26, rigRy = 10, rigZ = -210, rigScale = 0.86;
        let explode = 0;
        let focusLayer = -1;
        let shutterOp = 0;
        let shutterY = -120;

        if (p < 0.24) {
          const t = smooth(clamp01(p / 0.24));
          rigRx = lerp(28, 13, t);
          rigRy = lerp(12, -26, t);
          rigZ = lerp(-240, 20, t);
          rigScale = lerp(0.84, 0.96, t);
          explode = lerp(0.02, 1.0, t);
        } else if (p < 0.50) {
          const t = smooth(clamp01((p - 0.24) / 0.26));
          rigRx = lerp(13, 9, t);
          rigRy = lerp(-26, 22, t);
          rigZ = lerp(20, 60, t);
          rigScale = lerp(0.96, 1.0, t);
          explode = 1.05;
          focusLayer = t > 0.35 ? 1 : -1;
        } else if (p < 0.76) {
          const t = smooth(clamp01((p - 0.50) / 0.26));
          rigRx = lerp(9, 4, t);
          rigRy = lerp(22, -14, t);
          rigZ = lerp(60, 110, t);
          rigScale = lerp(1.0, 1.04, t);
          explode = lerp(1.05, 0.85, t);
          focusLayer = 4;
        } else if (p < 0.92) {
          const t = smooth(clamp01((p - 0.76) / 0.16));
          rigRx = lerp(4, 2, t);
          rigRy = lerp(-14, 0, t);
          rigZ = lerp(110, 40, t);
          rigScale = lerp(1.04, 0.98, t);
          explode = lerp(0.85, 0.15, t);
          shutterOp = smooth(t);
          shutterY = lerp(-40, 0, smooth(t));
        } else {
          const t = smooth(clamp01((p - 0.92) / 0.08));
          rigRx = lerp(2, 0, t);
          rigRy = 0;
          rigZ = lerp(40, 0, t);
          rigScale = lerp(0.98, 1.0, t);
          explode = lerp(0.15, 0.0, t);
          shutterOp = lerp(1.0, 0.96, t);
          shutterY = 0;
        }

        // Blend gentle live cursor look-around
        const finalRx = rigRx + spCurPitch;
        const finalRy = rigRy + spCurYaw;
        spatialRig.style.transform = `translate3d(0, 0, ${rigZ.toFixed(1)}px) rotateX(${finalRx.toFixed(2)}deg) rotateY(${finalRy.toFixed(2)}deg) scale(${rigScale.toFixed(3)})`;

        // Explode 5 real planes along Z & subtle Y fan
        const zOffsets = [-170, -85, 0, 85, 175];
        const yOffsets = [48, 22, 0, -24, -52];
        const xOffsets = [-28, -14, 0, 16, 30];

        spPlanes.forEach((plane, i) => {
          const z = zOffsets[i] * explode;
          const y = yOffsets[i] * explode;
          const x = xOffsets[i] * explode;
          let op = 1.0;
          if (focusLayer === 1) op = i === 1 || i === 2 ? 1.0 : 0.34;
          else if (focusLayer === 4) op = i === 3 || i === 4 ? 1.0 : 0.28;
          plane.style.transform = `translate3d(${x.toFixed(1)}px, ${y.toFixed(1)}px, ${z.toFixed(1)}px)`;
          plane.style.opacity = op.toFixed(2);
        });

        if (spShutter) {
          spShutter.style.opacity = shutterOp.toFixed(2);
          spShutter.style.transform = `translate3d(0, ${shutterY.toFixed(1)}%, ${(210 * Math.max(explode, 0.15) + 40).toFixed(1)}px)`;
        }

        if (spBarFill) spBarFill.style.transform = `scaleX(${Math.max(0.06, p).toFixed(3)})`;

        // Update chapter HUD text & active jump button
        let idx = 0;
        for (let i = 0; i < spChapters.length; i++) {
          if (p >= spChapters[i].at) idx = i;
        }
        if (idx !== spChapterIdx) {
          spChapterIdx = idx;
          const ch = spChapters[idx];
          if (spStepPill) spStepPill.textContent = ch.pill;
          if (spTitle) spTitle.textContent = ch.title;
          if (spDesc) spDesc.textContent = ch.desc;
          spJumps.forEach((btn, bi) => {
            const on = bi === idx;
            btn.classList.toggle('active', on);
            btn.setAttribute('aria-selected', String(on));
          });
        }
      }

      const isDesktopPinned = () => window.innerWidth >= 960;

      if (isDesktopPinned()) {
        ScrollTrigger.create({
          trigger: spatialSection,
          start: 'top top',
          end: 'bottom bottom',
          scrub: 0.45,
          onUpdate: (self) => {
            spProgress = self.progress;
            applySpatialFrame(spProgress);
          },
        });
      } else {
        // Mobile: interactive chapter switcher drives the 3D explosion cleanly!
        spProgress = 0.28;
      }
      applySpatialFrame(spProgress);

      // Interactive jump pills (smooth-scroll on desktop, instant tween on mobile)
      spJumps.forEach((btn) => {
        btn.addEventListener('click', () => {
          const targetP = Number(btn.dataset.sp || 0);
          if (isDesktopPinned()) {
            const startY = spatialSection.offsetTop;
            const travel = Math.max(1, spatialSection.offsetHeight - window.innerHeight);
            const destY = startY + travel * targetP;
            if (lenis) lenis.scrollTo(destY, { duration: 0.95 });
            else window.scrollTo({ top: destY, behavior: 'smooth' });
          } else {
            const proxy = { v: spProgress };
            gsap.to(proxy, {
              v: targetP,
              duration: 0.65,
              ease: 'power3.out',
              onUpdate: () => {
                spProgress = proxy.v;
                applySpatialFrame(spProgress);
              },
            });
          }
        });
      });

      // Live pointer yaw/pitch look-around inside the 3D viewport
      if (finePointer) {
        const spViewport = document.getElementById('spatialViewport');
        spViewport?.addEventListener('pointermove', (e) => {
          const r = spViewport.getBoundingClientRect();
          spTargetYaw = ((e.clientX - r.left) / Math.max(r.width, 1) - 0.5) * 14;
          spTargetPitch = -((e.clientY - r.top) / Math.max(r.height, 1) - 0.5) * 10;
        }, { passive: true });
        spViewport?.addEventListener('pointerleave', () => {
          spTargetYaw = 0;
          spTargetPitch = 0;
        });

        let spActive = true;
        new IntersectionObserver((e) => { spActive = e[0]?.isIntersecting ?? true; }).observe(spatialSection);
        (function tickSpatialLook() {
          if (spActive) {
            const dy = spTargetYaw - spCurYaw;
            const dp = spTargetPitch - spCurPitch;
            if (Math.abs(dy) > 0.01 || Math.abs(dp) > 0.01) {
              spCurYaw += dy * 0.1;
              spCurPitch += dp * 0.1;
              applySpatialFrame(spProgress);
            }
          }
          requestAnimationFrame(tickSpatialLook);
        })();
      }
    }

    // Continuous scrubbed parallax on the optical refraction hardware callout
    const calloutImg = document.querySelector('.hardware-callout img');
    if (calloutImg) {
      gsap.fromTo(
        calloutImg,
        { yPercent: -10, scale: 1.14 },
        {
          yPercent: 10,
          scale: 1.04,
          ease: 'none',
          scrollTrigger: {
            trigger: '.hardware-callout',
            start: 'top bottom',
            end: 'bottom top',
            scrub: 0.5,
          },
        }
      );
    }

    // Masked section headlines across the entire page (fast settle so titles never look clipped while scrolling)
    gsap.utils.toArray('.section-head h2').forEach((h2) => {
      if (SplitText) {
        const split = SplitText.create(h2, { type: 'lines,words', mask: 'lines' });
        gsap.from(split.words, {
          yPercent: 105,
          duration: 0.56,
          stagger: 0.028,
          ease: 'power4.out',
          clearProps: 'transform',
          scrollTrigger: { trigger: h2, start: 'top 96%', once: true },
        });
      } else {
        gsap.from(h2, {
          y: 22,
          opacity: 0,
          duration: 0.48,
          ease: 'power3.out',
          scrollTrigger: { trigger: h2, start: 'top 96%', once: true },
        });
      }
    });

    // Crisp staggered card, panel, download & timeline reveals
    gsap.utils.toArray('.section-head p, .specs-card, .tool-panel, .dl-card, .tl-row, .graph-strip, .faq-item, .ledger-item, .media-frame, .engine-detail-box, .blackout-demo, .code-card, .terminal-box').forEach((el, idx) => {
      gsap.from(el, {
        opacity: 0,
        y: 24,
        scale: 0.988,
        duration: 0.50,
        delay: Math.min(0.12, (idx % 3) * 0.04),
        ease: 'power3.out',
        clearProps: 'transform,opacity',
        scrollTrigger: {
          trigger: el,
          start: 'top 96%',
          once: true,
        },
      });
    });

    // Staggered compare table rows slide-in
    const cmpRows = gsap.utils.toArray('.cmp-table tbody tr');
    if (cmpRows.length) {
      gsap.from(cmpRows, {
        opacity: 0,
        x: -16,
        duration: 0.55,
        stagger: 0.055,
        ease: 'power3.out',
        clearProps: 'transform,opacity',
        scrollTrigger: { trigger: '.cmp-table', start: 'top 86%', once: true },
      });
    }
  });
})();
