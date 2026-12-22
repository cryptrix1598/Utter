{
  const reduce = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const $ = (s) => document.querySelector(s);
  const clamp = (v, a, b) => Math.min(b, Math.max(a, v));

  // ------------------------------------------------------------ nav
  const nav = $('.nav');
  const onScroll = () => nav.classList.toggle('scrolled', scrollY > 8);
  addEventListener('scroll', onScroll, { passive: true }); onScroll();

  // ------------------------------------------------------------ models
  const models = [
    { n: 'Fast', f: 'Short notes', mb: 32 },
    { n: 'Balanced', f: 'Everyday dictation', mb: 60, def: true },
    { n: 'Accurate', f: 'Names and jargon', mb: 190 },
    { n: 'Best', f: 'Any language', mb: 574 },
  ];
  $('#modelRows').innerHTML = models.map((m) =>
    `<tr><td class="name">${m.n}</td><td class="for">${m.f}${m.def ? '<b>Default</b>' : ''}</td>` +
    `<td class="num">${m.mb} MB<span class="bar"><i style="width:${Math.max(4, (m.mb / 574) * 100).toFixed(1)}%"></i></span></td></tr>`).join('');

  // ------------------------------------------------------------ toast (Sonner-style)
  const toaster = $('#toaster');
  let current = null;
  function toast(title, body) {
    if (current) current.dismiss(true);
    const li = document.createElement('li');
    li.className = 'toast';
    li.innerHTML = '<svg viewBox="0 0 20 20" fill="none"><circle cx="10" cy="10" r="9" fill="#4F7EF0"/><path d="m6 10.5 2.6 2.5L14 7.5" stroke="#0A0D14" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/></svg><div><b></b><span></span></div>';
    li.querySelector('b').textContent = title;
    li.querySelector('span').textContent = body;
    toaster.append(li);
    requestAnimationFrame(() => requestAnimationFrame(() => (li.dataset.mounted = 'true')));
    let remaining = 5000, started = Date.now(), timer = null, gone = false;
    const run = () => { started = Date.now(); timer = setTimeout(() => api.dismiss(), remaining); };
    const pause = () => { clearTimeout(timer); remaining -= Date.now() - started; };
    const api = {
      dismiss(fast) {
        if (gone) return; gone = true; clearTimeout(timer);
        li.dataset.removed = 'true';
        setTimeout(() => li.remove(), fast ? 150 : 400);
        if (current === api) current = null;
      },
    };
    li.addEventListener('pointerenter', pause);
    li.addEventListener('pointerleave', run);
    document.addEventListener('visibilitychange', () => (document.hidden ? pause() : run()), { once: true });
    // Swipe down to dismiss; a quick flick counts, dragging up is damped.
    let y0 = null, t0 = 0, dy = 0;
    li.addEventListener('pointerdown', (e) => { y0 = e.clientY; t0 = Date.now(); li.setPointerCapture(e.pointerId); li.classList.add('dragging'); pause(); });
    li.addEventListener('pointermove', (e) => {
      if (y0 === null) return;
      dy = e.clientY - y0;
      li.style.setProperty('--swipe', (dy < 0 ? -Math.sqrt(-dy) * 2 : dy) + 'px');
    });
    const end = () => {
      if (y0 === null) return;
      const v = Math.abs(dy) / Math.max(1, Date.now() - t0);
      y0 = null; li.classList.remove('dragging');
      if (dy > 40 || (dy > 0 && v > 0.11)) api.dismiss();
      else { li.style.setProperty('--swipe', '0px'); run(); }
      dy = 0;
    };
    li.addEventListener('pointerup', end);
    li.addEventListener('pointercancel', end);
    run();
    current = api;
  }

  // ------------------------------------------------------------ download buttons
  const winNext = $('#next').innerHTML;
  document.querySelectorAll('.dl, .nav-dl').forEach((a) => {
    let reset;
    a.addEventListener('click', () => {
      a.dataset.state = 'started';
      const mac = 'mac' in a.dataset;
      const next = $('#next');
      next.innerHTML = mac ? 'Unzip it and drag <b>Utter.app</b> into Applications. macOS blocks the first launch, so <a href="#mac">follow these steps to open it</a>.' : winNext;
      next.classList.add('show');
      if (mac) next.querySelector('a').onclick = () => { document.getElementById('mac').open = true; };
      if (mac) toast('Utter for Mac is downloading', 'Drag it into Applications, then follow the steps on this page.');
      else toast('Utter.exe is downloading', 'Open it when it finishes. Setup takes a few seconds.');
      clearTimeout(reset);
      reset = setTimeout(() => (a.dataset.state = 'idle'), 4000);
    });
  });

  // ------------------------------------------------------------ voice bars (same maths as the app's pill)
  const N = 11;
  const profile = Array.from({ length: N }, (_, i) => { const d = (i - (N - 1) / 2) / (N * 0.3); return 0.4 + 0.6 * Math.exp(-d * d); });
  function makeBars(el) { el.innerHTML = '<span></span>'.repeat(N); return { spans: [...el.children], h: new Array(N).fill(3) }; }
  function drawBars(b, mode, level, t) {
    for (let i = 0; i < N; i++) {
      let target;
      if (mode === 'listening' || mode === 'locked') {
        const wobble = 0.72 + 0.28 * Math.sin(t * 9 + i * 1.7) * Math.sin(t * 5.3 + i * 0.6);
        target = 3 + 19 * level * profile[i] * wobble;
        b.h[i] += (target - b.h[i]) * (target > b.h[i] ? 0.45 : 0.14);
      } else if (mode === 'working') {
        target = 3 + 5 * Math.max(0, Math.sin(t * 7 - i * 0.55));
        b.h[i] += (target - b.h[i]) * 0.25;
      } else b.h[i] += (3 - b.h[i]) * 0.2;
      b.spans[i].style.transform = `scaleY(${(Math.max(3, b.h[i]) / 22).toFixed(3)})`;
      b.spans[i].style.opacity = mode === 'working' && Math.abs(i - (N - 1) / 2) > 3.5 ? 0 : 1;
    }
  }
  // A made-up speech envelope: syllables at ~4 Hz riding on slower phrase swells.
  function speech(t) {
    const syl = Math.max(0, Math.sin(t * 26 + Math.sin(t * 1.3) * 2));
    const phrase = 0.55 + 0.45 * Math.sin(t * 4.4 + 1);
    return Math.min(1, 0.12 + syl * phrase * 0.85 + Math.random() * 0.06);
  }
  // Still frames for the two mode cards.
  document.querySelectorAll('.bars[data-still]').forEach((el) => {
    const lv = +el.dataset.still, b = makeBars(el);
    b.spans.forEach((s, i) => {
      const wobble = 0.72 + 0.28 * Math.sin(1.9 + i * 1.7) * Math.sin(0.7 + i * 0.6);
      s.style.transform = `scaleY(${((3 + 19 * lv * profile[i] * wobble) / 22).toFixed(3)})`;
    });
  });

  // ------------------------------------------------------------ the sphere: halftone dots on horizontal lines
  // Still at rest. While you talk, each line of dots ripples with the same envelope that drives the pill.
  const cv = $('#sphere'), ctx = cv.getContext('2d');
  let dots = [], size = 0, gap = 8, dpr = 1, level = 0, born = 0;
  // Deep cobalt in the shadow, the accent in the middle, pale blue where the light hits.
  const stops = [[30, 52, 128], [79, 126, 240], [221, 230, 255]];
  function tone(v) {
    const [a, b, k] = v < 0.5 ? [stops[0], stops[1], v / 0.5] : [stops[1], stops[2], (v - 0.5) / 0.5];
    return `rgb(${a.map((x, i) => Math.round(x + (b[i] - x) * k)).join(',')})`;
  }
  function layout() {
    dpr = Math.min(2, devicePixelRatio || 1);
    size = cv.clientWidth;
    cv.width = Math.round(size * dpr); cv.height = Math.round(size * dpr);
    const R = size / 2 - 6;
    gap = Math.max(7, size / 62);
    const L = [-0.42, -0.58, 0.7], ln = Math.hypot(...L);
    dots = [];
    for (let y = -R + gap / 2; y < R; y += gap) {
      const half = Math.sqrt(R * R - y * y), n = Math.floor((half * 2) / gap);
      for (let i = 0; i <= n; i++) {
        const x = -(n * gap) / 2 + i * gap;
        const nz = Math.sqrt(Math.max(0, 1 - (x * x + y * y) / (R * R)));
        const lit = Math.max(0, ((x / R) * L[0] + (y / R) * L[1] + nz * L[2]) / ln);
        dots.push({ x, y, row: y / R, d: Math.hypot(x, y) / R, r: 0.3 + 1.6 * Math.pow(lit, 1.4), a: 0.3 + 0.7 * lit, c: tone(lit) });
      }
    }
  }
  function paint(t) {
    ctx.setTransform(dpr, 0, 0, dpr, (size / 2) * dpr, (size / 2) * dpr);
    ctx.clearRect(-size / 2, -size / 2, size, size);
    const grow = reduce ? 1 : clamp((t - born) / 1400, 0, 1);
    for (const p of dots) {
      const shown = reduce ? 1 : clamp(grow * 1.6 - p.d * 0.6, 0, 1);
      if (shown <= 0) continue;
      const env = 1 - p.row * p.row;
      const wave = Math.sin(p.x * 0.034 + t * 0.0052 + p.row * 2.4) * 0.6 + Math.sin(p.x * 0.081 - t * 0.0073 + p.row * 5) * 0.4;
      const dy = wave * env * level * gap * 2.3;
      ctx.globalAlpha = p.a * shown;
      ctx.beginPath();
      ctx.arc(p.x, p.y + dy, p.r * (1 + 0.4 * level * env), 0, 6.2832);
      ctx.fillStyle = p.c;
      ctx.fill();
    }
    return grow < 1;
  }

  // ------------------------------------------------------------ the demo
  const phrases = [
    'Hi Sarah, could we move Thursday’s review to the afternoon? I’m out until two.',
    'I’ve attached the updated draft. The new numbers are on page three.',
    'Thanks, talk soon.',
  ];
  const demo = $('#demo'), pill = $('#pill'), doc = $('#doc'), keycap = $('#keycap');
  const bars = makeBars($('#bars'));
  let mode = 'hidden', pressAt = 0, startedAt = 0, next = 0, raf = 0, inView = false, touched = false;

  const setMode = (m) => { mode = m; pill.dataset.mode = m; demo.dataset.live = m === 'listening' || m === 'locked' ? 'on' : 'off'; };
  function frame(now) {
    const talking = mode === 'listening' || mode === 'locked';
    const target = reduce ? 0 : talking ? speech(now / 1000 - startedAt) : mode === 'working' ? 0.12 : 0;
    level += (target - level) * (target > level ? 0.18 : 0.08);
    drawBars(bars, mode, talking ? speech(now / 1000 - startedAt) : 0, now / 1000);
    const entering = paint(now);
    raf = mode !== 'hidden' || level > 0.004 || entering ? requestAnimationFrame(frame) : 0;
  }
  const loop = () => { if (!raf) raf = requestAnimationFrame(frame); };

  function show() { pill.classList.add('on'); loop(); }
  function hide() { pill.classList.remove('on'); setTimeout(() => { if (!pill.classList.contains('on')) setMode('hidden'); }, 180); }

  function press() {
    if (mode === 'working') return;
    keycap.classList.add('down');
    if (mode === 'locked') return finish();
    if (mode !== 'hidden') return;
    pressAt = performance.now(); startedAt = pressAt / 1000;
    bars.h.fill(3);
    setMode('listening');
    show();
  }
  function release() {
    keycap.classList.remove('down');
    if (mode !== 'listening') return;
    if (performance.now() - pressAt < 250) setMode('locked'); // a tap: keep listening hands-free
    else finish();
  }
  function cancel() {
    keycap.classList.remove('down');
    if (mode === 'listening' || mode === 'locked') { setMode('hidden'); hide(); loop(); }
  }
  function finish() {
    keycap.classList.remove('down');
    setMode('working');
    setTimeout(() => { hide(); insert(phrases[next % phrases.length]); next++; }, reduce ? 300 : 520);
  }
  function insert(text) {
    if (next % phrases.length === 0) doc.innerHTML = '<span class="caret"></span>';
    const caret = doc.querySelector('.caret');
    const span = document.createElement('span');
    span.className = 'typed fresh';
    span.textContent = (doc.querySelector('.typed') ? ' ' : '') + text;
    doc.insertBefore(span, caret);
    requestAnimationFrame(() => requestAnimationFrame(() => span.classList.remove('fresh')));
  }

  const user = () => { touched = true; };
  keycap.addEventListener('pointerdown', (e) => { e.preventDefault(); user(); keycap.setPointerCapture(e.pointerId); press(); });
  keycap.addEventListener('pointerup', release);
  keycap.addEventListener('pointercancel', cancel);
  keycap.addEventListener('keydown', (e) => { if ((e.key === ' ' || e.key === 'Enter') && !e.repeat) { e.preventDefault(); user(); press(); } });
  keycap.addEventListener('keyup', (e) => { if (e.key === ' ' || e.key === 'Enter') release(); });
  $('#pillStop').addEventListener('click', () => mode === 'locked' && finish());
  $('#pillX').addEventListener('click', cancel);

  // The real key works too, while the demo is on screen.
  addEventListener('keydown', (e) => {
    if (e.code === 'ControlRight') { if (!e.repeat && inView) { user(); press(); } return; }
    if (e.key === 'Escape') return cancel();
    if (mode === 'listening') cancel(); // another key while holding is a shortcut, not dictation
  });
  addEventListener('keyup', (e) => { if (e.code === 'ControlRight') release(); });
  addEventListener('blur', () => { if (mode === 'listening') release(); });

  // Play one dictation by itself the first time the demo is seen, unless the visitor gets there first.
  let played = false;
  new IntersectionObserver(([e]) => {
    inView = e.isIntersecting;
    if (!inView || played) return;
    played = true;
    setTimeout(() => {
      if (touched || mode !== 'hidden') return;
      press(); keycap.classList.remove('down');
      setTimeout(() => { if (!touched && mode === 'listening') finish(); }, 2600);
    }, 1600);
  }, { threshold: 0.5 }).observe(demo);

  layout(); born = performance.now(); loop();
  let rt = 0;
  addEventListener('resize', () => { cancelAnimationFrame(rt); rt = requestAnimationFrame(() => { if (cv.clientWidth !== size) { layout(); loop(); } }); });

  // ------------------------------------------------------------ the statement lights up as it scrolls by
  const say = $('#say');
  if (!reduce) {
    const walk = (node) => [...node.childNodes].forEach((c) => {
      if (c.nodeType === 3) {
        const frag = document.createDocumentFragment();
        c.textContent.split(/(\s+)/).forEach((w) => {
          if (!w) return;
          if (/^\s+$/.test(w)) return frag.append(w);
          const s = document.createElement('span'); s.className = 'w'; s.textContent = w; frag.append(s);
        });
        c.replaceWith(frag);
      } else walk(c);
    });
    walk(say);
    const words = [...say.querySelectorAll('.w')];
    say.classList.add('lighting');
    const light = () => {
      const r = say.getBoundingClientRect(), vh = innerHeight;
      const p = clamp((vh * 0.88 - r.top) / (r.height + vh * 0.3), 0, 1);
      const lit = Math.round(p * words.length * 1.1);
      words.forEach((w, i) => w.classList.toggle('lit', i < lit));
    };
    addEventListener('scroll', light, { passive: true }); light();
  }

  // ------------------------------------------------------------ speed bars grow once
  const race = $('#race');
  new IntersectionObserver(([e], o) => { if (e.isIntersecting) { race.classList.add('go'); o.disconnect(); } }, { threshold: 0.4 }).observe(race);
}
