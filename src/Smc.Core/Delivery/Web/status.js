// The staff status page (DESIGN.md 11.2): read-only. The code goes in a header, never the URL,
// and lives only in this tab's sessionStorage. All text goes in through textContent.
(function () {
  'use strict';
  var KEY = 'smc-view-code';
  var timer = null;
  var failures = 0;

  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== undefined && text !== null) e.textContent = String(text);
    return e;
  }

  function code() {
    try { return sessionStorage.getItem(KEY) || ''; } catch (e) { return window.__smcCode || ''; }
  }

  function remember(c) {
    try { if (c) sessionStorage.setItem(KEY, c); else sessionStorage.removeItem(KEY); } catch (e) { window.__smcCode = c; }
  }

  function ago(s) {
    if (s === null || s === undefined) return '';
    if (s < 60) return 'just now';
    if (s < 3600) return Math.floor(s / 60) + ' min ago';
    var h = Math.floor(s / 3600);
    return h + ' h ' + Math.floor((s % 3600) / 60) + ' min ago';
  }

  function live(text, bad) {
    var e = document.getElementById('live');
    e.textContent = text;
    e.className = bad ? 'live bad' : 'live';
  }

  function showLogin(message) {
    if (timer) { clearInterval(timer); timer = null; }
    document.getElementById('status').hidden = true;
    document.getElementById('login').hidden = false;
    document.getElementById('login-error').textContent = message || '';
    live('');
    document.getElementById('code').focus();
  }

  function fill(tableId, emptyId, bodyId, items, row) {
    var has = items && items.length > 0;
    document.getElementById(tableId).hidden = !has;
    document.getElementById(emptyId).hidden = has;
    var frag = document.createDocumentFragment();
    (items || []).forEach(function (x) { frag.appendChild(row(x)); });
    document.getElementById(bodyId).replaceChildren(frag);
  }

  function cells(values) {
    var tr = el('tr');
    values.forEach(function (v) {
      if (v instanceof Node) { var td = el('td'); td.appendChild(v); tr.appendChild(td); }
      else if (v && typeof v === 'object') tr.appendChild(el('td', v.cls, v.text));
      else tr.appendChild(el('td', null, v));
    });
    return tr;
  }

  function result(x) {
    var span = el('span', null);
    if (x.tier > 0 && x.status === 'Graded') span.appendChild(el('span', 'tier t' + x.tier, 'Tier ' + x.tier));
    else span.appendChild(el('span', 'badge ' + (x.status === 'Held for review' ? 'warn' : 'grey'), x.status));
    return span;
  }

  function show(d) {
    document.getElementById('login').hidden = true;
    document.getElementById('status').hidden = false;
    document.getElementById('event').textContent = d.eventName;
    document.title = d.eventName + ' · Contest status';
    document.getElementById('frozen').hidden = !d.frozen;

    var c = d.counts;
    var tiles = [
      ['Results', c.results],
      ['On the board', c.ranked],
      ['Held for review', c.review, c.review > 0 ? 'warn' : ''],
      ['Disqualified', c.disqualified],
      ['Voided', c.voided],
      ['Stations', (d.stations || []).length],
    ];
    var tf = document.createDocumentFragment();
    tiles.forEach(function (t) {
      var tile = el('div', 'tile ' + (t[2] || ''));
      tile.appendChild(el('span', 'tile-n', t[1]));
      tile.appendChild(el('span', 'tile-l', t[0]));
      tf.appendChild(tile);
    });
    document.getElementById('tiles').replaceChildren(tf);

    fill('stations-table', 'stations-empty', 'stations', d.stations, function (s) {
      return cells([{ cls: 'strong', text: s.id }, { cls: s.now === 'no heartbeat' ? 'stale' : 'muted', text: s.now || '' }, { cls: s.ago > 120 ? 'stale' : '', text: ago(s.ago) }, { cls: 'num', text: s.results }]);
    });

    var review = d.review || [];
    document.getElementById('review-empty').hidden = review.length > 0;
    var rf = document.createDocumentFragment();
    review.forEach(function (x) {
      var li = el('li', 'item');
      var head = el('div', 'item-head');
      head.appendChild(el('span', 'strong', x.name));
      head.appendChild(el('span', 'muted', ' · ' + x.company + ' · station ' + x.station + ' · ' + ago(x.finishedAgo)));
      head.appendChild(el('span', 'badge ' + (x.status === 'Held for review' ? 'warn' : 'grey'), x.status));
      li.appendChild(head);
      (x.notes || []).forEach(function (n) { li.appendChild(el('p', 'item-note', n)); });
      rf.appendChild(li);
    });
    document.getElementById('review').replaceChildren(rf);

    fill('reservations-table', 'reservations-empty', 'reservations', d.reservations, function (r) {
      return cells([{ cls: 'strong', text: r.name }, { cls: 'hide-narrow muted', text: r.company }, r.station, ago(r.ago)]);
    });

    fill('latest-table', 'latest-empty', 'latest', d.latest, function (x) {
      return cells([{ cls: 'strong', text: x.name }, x.station, result(x), { cls: 'num', text: x.time }, ago(x.finishedAgo)]);
    });

    live('Live · ' + (d.lastResultAgo !== null && d.lastResultAgo !== undefined ? 'last result ' + ago(d.lastResultAgo) : 'updated ' + new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })));
  }

  function refresh() {
    var c = code();
    if (!c) { showLogin(); return; }
    fetch('/api/v1/status', { headers: { 'X-SMC-View-Code': c }, cache: 'no-store' })
      .then(function (r) {
        if (r.status === 401 || r.status === 429) {
          return r.json().then(function (j) { remember(''); showLogin(j.error); return null; });
        }
        if (!r.ok) throw new Error('HTTP ' + r.status);
        return r.json();
      })
      .then(function (d) {
        if (!d) return;
        failures = 0;
        show(d);
        if (!timer) timer = setInterval(refresh, 5000);
      })
      .catch(function () {
        failures++;
        live(failures > 1 ? 'Can’t reach the contest PC: retrying…' : 'Reconnecting…', failures > 1);
        if (!timer) timer = setInterval(refresh, 5000);
      });
  }

  document.getElementById('login').addEventListener('submit', function (e) {
    e.preventDefault();
    var c = document.getElementById('code').value.trim();
    if (!c) { showLogin('Enter the code.'); return; }
    remember(c);
    document.getElementById('login-error').textContent = '';
    refresh();
  });
  document.getElementById('forget').addEventListener('click', function (e) {
    e.preventDefault();
    remember('');
    document.getElementById('code').value = '';
    showLogin('');
  });

  refresh();
})();
