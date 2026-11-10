// The live leaderboard (DESIGN.md 11.2). Text only goes in through textContent: names are typed by
// participants, so nothing they type can become markup.
(function () {
  'use strict';
  var etag = null;
  var failures = 0;

  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== undefined && text !== null) e.textContent = String(text);
    return e;
  }

  function errorText(pct) {
    if (pct === 0) return '0 %';
    return (pct < 0.01 ? pct.toFixed(4) : pct < 1 ? pct.toFixed(3) : pct.toFixed(2)) + ' %';
  }

  function show(data) {
    document.getElementById('event').textContent = data.eventName;
    document.title = data.eventName + ' · Leaderboard';
    var frozen = !!data.frozen;
    var rows = data.rows || [];
    document.getElementById('frozen').hidden = !frozen;
    document.getElementById('empty').hidden = frozen || rows.length > 0;
    document.getElementById('board').hidden = frozen || rows.length === 0;
    var body = document.getElementById('rows');
    var fresh = document.createDocumentFragment();
    rows.forEach(function (r) {
      var tr = el('tr', 'tier-row t' + r.tier);
      tr.appendChild(el('td', 'num rank', r.rank));
      var name = el('td', 'name');
      name.appendChild(el('span', null, r.name));
      if (r.company) name.appendChild(el('span', 'sub show-narrow', r.company));
      tr.appendChild(name);
      tr.appendChild(el('td', 'hide-narrow muted', r.company));
      var tier = el('td');
      tier.appendChild(el('span', 'tier t' + r.tier, 'Tier ' + r.tier));
      tr.appendChild(tier);
      tr.appendChild(el('td', 'num strong', r.time));
      tr.appendChild(el('td', 'num hide-narrow', errorText(r.errorPct)));
      tr.appendChild(el('td', 'num hide-narrow', r.partsPassed + ' / ' + data.parts));
      fresh.appendChild(tr);
    });
    body.replaceChildren(fresh);
  }

  function status(text, bad) {
    var live = document.getElementById('live');
    live.textContent = text;
    live.className = bad ? 'live bad' : 'live';
  }

  function refresh() {
    var headers = etag ? { 'If-None-Match': etag } : {};
    fetch('/api/v1/public/board', { headers: headers, cache: 'no-store' })
      .then(function (r) {
        if (r.status === 304) return null;
        if (!r.ok) throw new Error('HTTP ' + r.status);
        etag = r.headers.get('ETag');
        return r.json();
      })
      .then(function (data) {
        if (data) show(data);
        failures = 0;
        status('Live · updated ' + new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' }));
      })
      .catch(function () {
        failures++;
        status(failures > 1 ? 'Can’t reach the contest PC: retrying…' : 'Reconnecting…', failures > 1);
      });
  }

  refresh();
  setInterval(refresh, 5000);
})();
