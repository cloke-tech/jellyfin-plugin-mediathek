/* Adds "Speichern" to Jellyfin's details page of Mediathek programmes. */
(() => {
  'use strict';
  let run = 0;
  const lower = x => Array.isArray(x) ? x.map(lower) : x && typeof x === 'object' ? Object.fromEntries(Object.entries(x).map(([k, v]) => [k[0].toLowerCase() + k.slice(1), lower(v)])) : x;
  const call = async (path, type = 'GET') => lower(await ApiClient.ajax({ type, url: ApiClient.getUrl('Mediathek/' + path), dataType: type === 'DELETE' ? undefined : 'json', headers: { accept: 'application/json; profile="CamelCase"' } }));
  const reason = async e => { try { return (await e.json()).error; } catch { return ''; } };
  const size = b => b >= 1e9 ? (b / 1e9).toFixed(1).replace('.', ',') + ' GB' : Math.round(b / 1e6) + ' MB';
  const saved = k => localStorage.getItem('mediathek.' + k) === 'true';

  function dialog(info) {
    const back = document.createElement('div');
    back.className = 'mtBack';
    back.innerHTML = `<style>
      .mtBack{position:fixed;inset:0;z-index:1100;background:rgba(0,0,0,.65);display:grid;place-items:center;padding:1em}
      .mtBox{width:min(30em,100%);max-height:100%;overflow:auto;box-sizing:border-box;padding:1.4em 1.6em 1.6em;border-radius:.6em}
      .mtBox h2{margin:0 0 1em}.mtBox .selectContainer{margin-bottom:1.2em}.mtBox .checkboxContainer{margin-bottom:.9em}
      .mtBox select{width:100%}.mtRow{display:flex;flex-wrap:wrap;gap:.7em;margin-top:1.4em}.mtRow button{flex:1 1 12em;margin:0;justify-content:center;text-align:center}
      .mtNote{min-height:1.4em;margin:.8em 0 0}</style>
      <div class="mtBox dialog" role="dialog" aria-modal="true" aria-label="Sendung speichern">
      <h2>Sendung speichern</h2>
      <div class="selectContainer mtV"><label class="selectLabel" for="mtV">Fassung</label><select is="emby-select" id="mtV" class="emby-select-withcolor emby-select"></select></div>
      <div class="selectContainer"><label class="selectLabel" for="mtQ">Qualität</label><select is="emby-select" id="mtQ" class="emby-select-withcolor emby-select"></select></div>
      <label class="checkboxContainer"><input is="emby-checkbox" type="checkbox" id="mtL"><span>Senderlogo entfernen</span></label>
      <label class="checkboxContainer"><input is="emby-checkbox" type="checkbox" id="mtB"><span>Schwarze Balken abschneiden</span></label>
      <p class="mtNote fieldDescription" role="status"></p>
      <div class="mtRow"><button is="emby-button" type="button" class="raised button-submit mtS"><span>In die Bibliothek</span></button>
      <button is="emby-button" type="button" class="raised mtD"><span>Auf dieses Gerät</span></button>
      <button is="emby-button" type="button" class="raised button-cancel mtC"><span>Schließen</span></button></div></div>`;
    document.body.append(back);
    const $ = s => back.querySelector(s), version = $('#mtV'), quality = $('#mtQ'), logo = $('#mtL'), bars = $('#mtB'), note = $('.mtNote'), server = $('.mtS'), device = $('.mtD');
    const before = document.activeElement;
    const keys = e => { if (e.key === 'Escape') { e.stopPropagation(); close(); } };
    const close = () => { back.remove(); removeEventListener('keydown', keys, true); removeEventListener('hashchange', close); before?.focus?.(); };
    addEventListener('keydown', keys, true); addEventListener('hashchange', close);
    back.onclick = e => { if (e.target === back) close(); };
    $('.mtC').onclick = close;
    for (const v of info.versions) version.add(new Option(v.name, v.key));
    $('.mtV').hidden = info.versions.length < 2; $('.mtV').style.display = info.versions.length < 2 ? 'none' : '';
    logo.checked = saved('logo'); bars.checked = saved('bars');
    const hint = () => { note.textContent = logo.checked || bars.checked ? 'Das Bild wird dafür auf dem Server neu berechnet. In 1080p dauert das grob ein Viertel der Laufzeit.' : ''; };
    logo.onchange = () => { localStorage.setItem('mediathek.logo', logo.checked); hint(); };
    bars.onchange = () => { localStorage.setItem('mediathek.bars', bars.checked); hint(); };
    server.style.display = info.canSaveOnServer ? '' : 'none'; device.style.display = info.canSave ? '' : 'none';
    const lock = on => { quality.disabled = server.disabled = device.disabled = on; };
    async function load() {
      const key = version.value; lock(true); quality.replaceChildren(new Option('Wird geladen …')); hint();
      try {
        const item = await call('Items/' + key); if (key !== version.value) return;
        quality.replaceChildren(...item.sources.map(s => new Option(s.label + (s.size ? ' · ' + size(s.size) : ''), s.key)));
        if (item.sources.length) { lock(false); if (!info.hasDownloadPath) { server.disabled = true; note.textContent = 'Für die Bibliothek fehlt noch der Ordner: Dashboard, Mediathek.'; } }
        else { quality.add(new Option('Nicht verfügbar')); note.textContent = 'Diese Fassung ist abgelaufen oder in deinem Land gesperrt.'; }
      } catch { note.textContent = 'Der Sender antwortet gerade nicht. Versuche es gleich noch einmal.'; }
    }
    version.onchange = load; load();
    const wish = () => `?source=${encodeURIComponent(quality.value)}&logo=${logo.checked}&bars=${bars.checked}`;
    const names = { load: 'Lädt', wait: 'Wartet auf die Bildbearbeitung', analyse: 'Sucht Logo und Balken', clean: 'Berechnet das Bild neu', copy: 'Speichert' };
    async function follow(id, done) {
      while (back.isConnected) {
        const job = (await call('Downloads')).find(j => j.id === id);
        if (!job) return;
        if (job.state === 'done') { done(job); return; }
        if (job.state === 'failed' || job.state === 'cancelled') { lock(false); note.textContent = job.error || 'Abgebrochen.'; return; }
        note.textContent = (job.state === 'queued' ? 'In der Warteschlange' : (names[job.phase] || 'Läuft') + (job.progress ? ` · ${job.progress.toLocaleString('de-DE')} %` : ''));
        await new Promise(r => setTimeout(r, 1500));
      }
    }
    const act = work => async () => { lock(true); try { await work(); } catch (e) { note.textContent = await reason(e) || 'Das hat nicht geklappt.'; lock(false); } };
    const fetchFile = url => { const a = document.createElement('a'); a.href = ApiClient.getUrl(url); a.download = ''; document.body.append(a); a.click(); a.remove(); };
    server.onclick = act(async () => {
      const job = await call(`Items/${version.value}/Download${wish()}`, 'POST'); note.textContent = 'Der Download läuft auf dem Server weiter, auch wenn du dieses Fenster schließt.';
      setTimeout(() => follow(job.id, j => { note.textContent = 'Fertig. Die Sendung erscheint gleich in der Bibliothek.' + (j.note ? ' ' + j.note : ''); lock(false); }).catch(() => {}), 3500);
    });
    device.onclick = act(async () => {
      const r = await call(`Items/${version.value}/Link${wish()}`, 'POST');
      if (r.url) { fetchFile(r.url); close(); return; }
      await follow(r.job, async j => { fetchFile((await call(`Downloads/${j.id}/Link`, 'POST')).url); note.textContent = 'Der Download startet.' + (j.note ? ' ' + j.note : ''); lock(false); });
    });
    ($('.mtV').hidden ? quality : version).focus();
  }

  async function update() {
    const m = /^#\/details(?:\.html)?\?(.*)/.exec(location.hash), id = m && new URLSearchParams(m[1]).get('id'), mine = ++run;
    if (!id) return;
    for (let n = 0; n < 60 && !(window.ApiClient?.accessToken?.()); n++) await new Promise(r => setTimeout(r, 200));
    let info; try { info = await call('Native/' + id); } catch { return; }
    if (!info || !info.key || !(info.canSave || info.canSaveOnServer)) return;
    for (let n = 0; n < 75 && mine === run; n++) {
      const row = document.querySelector('.page:not(.hide) .mainDetailButtons');
      if (row) {
        let b = row.querySelector('.mtSave');
        if (!b) {
          const holder = document.createElement('div'); holder.innerHTML = '<button is="emby-button"></button>'; b = holder.firstChild;
          b.type = 'button'; b.className = 'button-flat mtSave detailButton emby-button'; b.title = 'Speichern (auch ohne Senderlogo)'; b.setAttribute('aria-label', b.title);
          b.innerHTML = '<div class="detailButton-content"><span class="material-icons detailButton-icon download" aria-hidden="true"></span></div>';
          row.insertBefore(b, row.querySelector('.btnMoreCommands'));
        }
        b.onclick = () => dialog(info); b.dataset.item = id;
        return;
      }
      await new Promise(r => setTimeout(r, 200));
    }
  }
  const start = () => {
    // The page is reused for other titles; a button of the last one must not stay.
    const id = new URLSearchParams(location.hash.split('?')[1] || '').get('id');
    for (const b of document.querySelectorAll('.mtSave')) if (b.dataset.item !== id) b.remove();
    update();
  };
  addEventListener('hashchange', start); addEventListener('popstate', start);
  for (const name of ['pushState', 'replaceState']) {
    const original = history[name];
    history[name] = function (...a) { const at = location.hash, r = original.apply(this, a); if (location.hash !== at) setTimeout(start); return r; };
  }
  start();
})();
