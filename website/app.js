{
  const reduce = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const $ = (s) => document.querySelector(s);

  // ------------------------------------------------------------ models
  const models = [
    { name: 'Fast', note: 'Short notes', mb: 32 },
    { name: 'Balanced', note: 'Default', mb: 60, def: true },
    { name: 'Accurate', note: 'Names and jargon', mb: 190 },
    { name: 'Best', note: 'Any language', mb: 574 },
  ];
  $('#modelList').innerHTML = models.map((m) =>
    `<div class="model${m.def ? ' def' : ''}"><div><b>${m.name}</b><small>${m.note}</small></div>` +
    `<div class="track"><i style="width:${Math.max(4, (m.mb / 574) * 100).toFixed(1)}%"></i></div>` +
    `<div class="size">${m.mb} MB</div></div>`).join('');

  // ------------------------------------------------------------ toast (Sonner-style)
  const toaster = $('#toaster');
  let current = null;
  function toast(title, body) {
    if (current) current.dismiss(true);
    const li = document.createElement('li');
    li.className = 'toast';
    li.innerHTML = '<svg viewBox="0 0 20 20" fill="none"><circle cx="10" cy="10" r="9" fill="var(--ink)"/><path d="m6 10.5 2.6 2.5L14 7.5" stroke="var(--bg)" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg><div><b></b><span></span></div>';
    li.querySelector('b').textContent = title;
    li.querySelector('span').textContent = body;
    toaster.append(li);
    requestAnimationFrame(() => requestAnimationFrame(() => li.dataset.mounted = 'true'));

    let remaining = 5000, started = Date.now(), timer = null, gone = false;
    const run = () => { started = Date.now(); timer = setTimeout(() => api.dismiss(), remaining); };
    const pause = () => { clearTimeout(timer); remaining -= Date.now() - started; };
    const api = {
      dismiss(fast) {
        if (gone) return; gone = true; clearTimeout(timer);
        li.dataset.removed = 'true';
        setTimeout(() => li.remove(), fast ? 150 : 320);
        if (current === api) current = null;
      },
    };
    // Timers pause while hovered or while the tab is hidden: nobody should miss a toast.
    li.addEventListener('pointerenter', pause);
    li.addEventListener('pointerleave', run);
    const vis = () => (document.hidden ? pause() : run());
    document.addEventListener('visibilitychange', vis, { once: true });

    // Swipe down to dismiss. A quick flick counts even if it's short; dragging up is damped.
    let y0 = null, t0 = 0, dy = 0;
    li.addEventListener('pointerdown', (e) => { y0 = e.clientY; t0 = Date.now(); li.setPointerCapture(e.pointerId); li.classList.add('dragging'); pause(); });
    li.addEventListener('pointermove', (e) => {
      if (y0 === null) return;
      dy = e.clientY - y0;
      const shown = dy < 0 ? -Math.sqrt(-dy) * 2 : dy;
      li.style.setProperty('--swipe', shown + 'px');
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
  document.querySelectorAll('.dl').forEach((a) => {
    let reset;
    a.addEventListener('click', () => {
      a.dataset.state = 'started';
      $('#next').classList.add('show');
      toast('Utter.exe is downloading', 'Open it when it finishes. Setup takes a few seconds.');
      clearTimeout(reset);
      reset = setTimeout(() => (a.dataset.state = 'idle'), 4000);
    });
  });

  // ------------------------------------------------------------ voice bars (same maths as the app)
  const N = 11;
  const profile = Array.from({ length: N }, (_, i) => { const d = (i - (N - 1) / 2) / (N * 0.3); return 0.4 + 0.6 * Math.exp(-d * d); });
  function makeBars(el) {
    el.innerHTML = '<span></span>'.repeat(N);
    return { spans: [...el.children], h: new Array(N).fill(3) };
  }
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
      const edge = Math.abs(i - (N - 1) / 2);
      b.spans[i].style.transform = `scaleY(${(Math.max(3, b.h[i]) / 22).toFixed(3)})`;
      b.spans[i].style.opacity = mode === 'working' && edge > 3.5 ? 0 : 1;
    }
  }
  // A made-up speech envelope: syllables at ~4 Hz riding on slower phrase swells.
  function speech(t) {
    const syl = Math.max(0, Math.sin(t * 26 + Math.sin(t * 1.3) * 2));
    const phrase = 0.55 + 0.45 * Math.sin(t * 4.4 + 1);
    return Math.min(1, 0.12 + syl * phrase * 0.85 + Math.random() * 0.06);
  }

  // ------------------------------------------------------------ demo
  const phrases = [
    'Hi Sarah, could we move Thursday’s review to the afternoon? I’m out until two.',
    'I’ve attached the updated draft. The new numbers are on page three.',
    'Thanks, talk soon.',
  ];
  const pill = $('#pill'), doc = $('#doc'), keycap = $('#keycap'), msg = $('#pillMsg');
  const bars = makeBars($('#bars'));
  let mode = 'hidden', pressAt = 0, startedAt = 0, next = 0, raf = 0, hideTimer = 0, inView = false;

  const setMode = (m) => { mode = m; pill.dataset.mode = m; };
  function frame(now) {
    const t = now / 1000;
    drawBars(bars, mode, mode === 'listening' || mode === 'locked' ? speech(t - startedAt) : 0, t);
    raf = mode === 'hidden' ? 0 : requestAnimationFrame(frame);
  }
  const loop = () => { if (!raf) raf = requestAnimationFrame(frame); };

  function show() { clearTimeout(hideTimer); pill.classList.add('on'); loop(); }
  function hide() { pill.classList.remove('on'); setTimeout(() => { if (!pill.classList.contains('on')) setMode('hidden'); }, 160); }

  function press() {
    if (mode === 'working') return;
    keycap.classList.add('down');
    if (mode === 'locked') return finish();
    if (mode !== 'hidden' && mode !== 'message') return;
    pressAt = performance.now();
    startedAt = pressAt / 1000;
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
    if (mode === 'listening' || mode === 'locked') hide();
  }
  function finish() {
    setMode('working');
    setTimeout(() => {
      hide();
      insert(phrases[next % phrases.length]);
      next++;
    }, reduce ? 300 : 560);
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

  keycap.addEventListener('pointerdown', (e) => { e.preventDefault(); keycap.setPointerCapture(e.pointerId); press(); });
  keycap.addEventListener('pointerup', release);
  keycap.addEventListener('pointercancel', cancel);
  keycap.addEventListener('keydown', (e) => { if ((e.key === ' ' || e.key === 'Enter') && !e.repeat) { e.preventDefault(); press(); } });
  keycap.addEventListener('keyup', (e) => { if (e.key === ' ' || e.key === 'Enter') release(); });
  $('#pillStop').addEventListener('click', () => mode === 'locked' && finish());
  $('#pillX').addEventListener('click', cancel);

  // The real key works too, but only while the demo is on screen.
  new IntersectionObserver(([e]) => (inView = e.isIntersecting), { threshold: 0.3 }).observe($('#demo'));
  addEventListener('keydown', (e) => {
    if (e.code === 'ControlRight') { if (!e.repeat && inView) press(); return; }
    if (e.key === 'Escape') return cancel();
    if (mode === 'listening') cancel(); // another key while holding is a shortcut, not dictation
  });
  addEventListener('keyup', (e) => { if (e.code === 'ControlRight') release(); });
  addEventListener('blur', () => { if (mode === 'listening') release(); });

  // ------------------------------------------------------------ the small pill in "How it works"
  const mini = makeBars($('#miniBars'));
  let miniRaf = 0;
  const miniFrame = (now) => { const t = now / 1000; drawBars(mini, 'listening', speech(t), t); miniRaf = requestAnimationFrame(miniFrame); };
  new IntersectionObserver(([e]) => {
    if (e.isIntersecting && !miniRaf && !reduce) miniRaf = requestAnimationFrame(miniFrame);
    else if (!e.isIntersecting && miniRaf) { cancelAnimationFrame(miniRaf); miniRaf = 0; }
  }).observe($('#miniBars'));
  if (reduce) drawBars(mini, 'listening', 0.6, 1);
}
