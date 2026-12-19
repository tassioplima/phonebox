import { API, PANEL_HEADERS, api, curPage, h, pad, pages, t } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- OBS preview
// The picture of the scene OBS has on air (/api/obs/preview, taken with obs-websocket's GetSourceScreenshot) so a stream
// can be watched from the phone. Same picture handling as the Camera widget: one request at a time, two image layers so
// the picture never blanks between frames, and nothing is asked while the widget is out of sight (the agent only takes
// pictures while a preview widget is on an enabled page, and a hidden widget must not keep OBS busy).
const STATES = { offline: 'obsPreview.offline', disabled: 'obsPreview.disabled', nopicture: 'obsPreview.noPicture', off: 'obsPreview.save' };

W['obs-preview'] = {
  needs: ['tick'],
  create(box, { o, page }) {
    box.classList.add('cam');
    const layers = [h('img', 'cam-img'), h('img', 'cam-img')];
    for (const img of layers) { img.alt = ''; img.style.objectFit = o.fit === 'cover' ? 'cover' : 'contain'; }
    const note = h('div', 'empty cam-note', t('w.loading'));
    const badge = h('div', 'cam-cap');
    badge.hidden = true;
    box.append(...layers, badge, note);

    const fps = Math.max(1, Math.min(5, +o.fps || 2));
    const width = Math.max(160, Math.min(1280, +o.width || 640));
    let alive = true, running = false, inflight = null, front = 0, info = null, infoAt = 0;
    const urls = [null, null];

    const visible = () => alive && box.isConnected && !document.hidden && !document.body.classList.contains('night')
      && pages[curPage] === page && !box.closest('.stack-item:not(.active)');
    const say = (text) => { note.textContent = text || ''; note.hidden = !text; };
    const clear = () => {
      for (let i = 0; i < 2; i++) {
        layers[i].classList.remove('on');
        layers[i].removeAttribute('src');
        if (urls[i]) { URL.revokeObjectURL(urls[i]); urls[i] = null; }
      }
    };
    const decoded = (img) => (img.decode ? img.decode() : new Promise((done, fail) => { img.onload = done; img.onerror = fail; }));
    const dur = (ms) => { const s = Math.max(0, Math.floor(ms / 1000)); return pad(Math.floor(s / 3600)) + ':' + pad(Math.floor(s / 60) % 60) + ':' + pad(s % 60); };

    // the badge: live / recording, its time and the scene; refreshed every few seconds, not with every picture
    const drawBadge = () => {
      const s = info?.snapshot;
      if (o.badge === false || !s?.connected) { badge.hidden = true; return; }
      const since = Date.now() - infoAt;
      const state = s.streaming ? `🔴 ${t('obsPreview.live')} ${dur(s.streamMs + since)}`
        : s.recording ? `⏺ ${s.recordPaused ? t('obsPreview.paused') : t('obsPreview.rec')} ${dur(s.recordMs + since)}` : '';
      badge.textContent = [state, s.scene].filter(Boolean).join(' · ');
      badge.hidden = !badge.textContent;
    };
    const loadInfo = async () => {
      if (Date.now() - infoAt < 5000) return;
      infoAt = Date.now();
      try { info = await api('/obs'); } catch (_) { info = null; }
    };

    const one = async () => {
      const ctl = new AbortController();
      inflight = ctl;
      let late;
      const deadline = new Promise((_, fail) => { late = setTimeout(() => { ctl.abort(); fail(new Error('timeout')); }, 8000); });
      deadline.catch(() => {});
      try {
        const r = await Promise.race([fetch(`${API}/obs/preview?width=${width}`, { cache: 'no-store', headers: PANEL_HEADERS, signal: ctl.signal }), deadline]);
        if (r.ok) {
          const url = URL.createObjectURL(await Promise.race([r.blob(), deadline]));
          const back = 1 - front, next = layers[back];
          next.src = url;
          try { await Promise.race([decoded(next), deadline]); } catch (_) {
            URL.revokeObjectURL(url);
            clear();
            say(t('obsPreview.noPicture'));
            return 1500;
          }
          if (!visible()) { next.removeAttribute('src'); URL.revokeObjectURL(url); return 0; }
          if (urls[back]) URL.revokeObjectURL(urls[back]);
          urls[back] = url;
          next.classList.add('on');
          layers[front].classList.remove('on');
          front = back;
          say('');
          await loadInfo();
          drawBadge();
          return 1000 / fps;
        }
        const body = await Promise.race([r.json().catch(() => ({})), deadline]);
        clear();
        badge.hidden = true;
        say(t(STATES[body.state] || 'obsPreview.noPicture'));
        return body.state === 'off' || body.state === 'disabled' ? 5000 : 2000;
      } catch (_) {
        clear();
        badge.hidden = true;
        say(t('w.offline'));
        return 3000;
      } finally { clearTimeout(late); inflight = null; }
    };

    const loop = async () => {
      if (running) return;
      running = true;
      try {
        while (visible()) {
          const started = Date.now();
          const wait = await one();
          if (!visible()) break;
          await new Promise((done) => setTimeout(done, Math.max(0, wait - (Date.now() - started))));
        }
      } finally {
        running = false;
        if (!visible()) { clear(); say(t('w.loading')); }
      }
    };

    return {
      update() { if (visible()) loop(); },
      destroy() {
        alive = false;
        if (inflight) inflight.abort();
        clear();
      },
    };
  },
};
