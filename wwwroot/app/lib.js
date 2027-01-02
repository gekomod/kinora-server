// Czyste funkcje, testowane w Node (test/lib.test.js).
(function (root) {
  var TICKS = 10000000;
  var NEW_DAYS = 14;

  function isLocal(host) {
    return host.indexOf('.') < 0 || /\.(local|lan|home)$/.test(host) ||
      /^(10\.|127\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.)/.test(host);
  }

  // Adresy do sprawdzenia, gdy nie podano http:// ani https://.
  function serverCandidates(input) {
    var text = String(input || '').trim().replace(/\/+$/, '');
    if (!text || /\s/.test(text)) return [];
    if (text.indexOf('://') >= 0) return /^https?:\/\/[^\/]+/i.test(text) ? [text] : [];
    var authority = text.split('/')[0];
    var host = authority.replace(/:\d+$/, '').toLowerCase();
    if (!host) return [];
    var local = isLocal(host);
    var order = local ? ['http', 'https'] : ['https', 'http'];
    var list = [];
    if (!/:\d+$/.test(authority) && local && text.indexOf('/') < 0) list.push('http://' + text + ':8096', 'https://' + text + ':8920');
    order.forEach(function (s) { list.push(s + '://' + text); });
    return list;
  }

  function isNew(item, now) {
    var data = item.UserData || {};
    if (data.Played || data.PlaybackPositionTicks > 0) return false;
    var added = Date.parse(item.DateLastMediaAdded || item.DateCreated || '');
    return !isNaN(added) && (now - added) / 86400000 < NEW_DAYS;
  }

  function pad(n) { return (n < 10 ? '0' : '') + n; }

  function formatTime(seconds) {
    var s = Math.max(0, Math.floor(seconds));
    var m = Math.floor(s / 60) % 60;
    return s >= 3600 ? Math.floor(s / 3600) + ':' + pad(m) + ':' + pad(s % 60) : m + ':' + pad(s % 60);
  }

  function formatDuration(ticks) {
    var m = Math.floor(ticks / TICKS / 60);
    return m >= 60 ? Math.floor(m / 60) + ' h ' + (m % 60) + ' min' : m + ' min';
  }

  function ageLabel(rating) {
    var v = String(rating || '').trim();
    if (!v) return null;
    var n = v.replace(/^PL-/, '').replace(/\+$/, '');
    return /^\d+$/.test(n) ? n + '+' : v;
  }

  function parseTime(t) {
    return t.trim().split(':').reduce(function (sum, part) { return sum * 60 + parseFloat(part.replace(',', '.')); }, 0);
  }

  // Napisy VTT -> [{start, end, text}] w sekundach.
  function parseVtt(source) {
    var cues = [];
    String(source).replace(/\r/g, '').split(/\n\n+/).forEach(function (block) {
      var lines = block.split('\n');
      for (var i = 0; i < lines.length; i++) {
        var m = lines[i].match(/^\s*([\d:.,]+)\s+-->\s+([\d:.,]+)/);
        if (!m) continue;
        var text = lines.slice(i + 1).join('\n').replace(/<[^>]*>|\{\\[^}]*\}/g, '').trim();
        if (text) cues.push({ start: parseTime(m[1]), end: parseTime(m[2]), text: text });
        break;
      }
    });
    return cues;
  }

  // Napisy po kawałku: serwer Kinory nie musi wtedy czytać całego filmu. Inny serwer oddaje od razu całość.
  // get(od, długość) zwraca obietnicę z tekstem; at(sekunda, teraz) dobiera to, czego brakuje wokół tego miejsca.
  var PART = 60, SOON = 30;
  function subtitleParts(get) {
    var done = {}, known = {}, whole = false, busy = false, again = 0;
    var me = { cues: [], at: function (second, now) {
      if (whole || busy || now < again) return;
      second = Math.max(0, second);
      var part = Math.floor(second / PART);
      if (done[part]) { part++; if (done[part] || part * PART - second > SOON) return; }
      busy = true;
      get(part * PART, PART).then(function (text) {
        busy = false;
        if (!text) { again = now + 10000; return; }
        whole = !/^\s*WEBVTT[^\n]*\n+NOTE part\b/.test(String(text).replace(/\r/g, ''));
        done[part] = true;
        parseVtt(text).forEach(function (c) {
          var key = c.start + '|' + c.text;
          if (!whole && known[key]) return;
          known[key] = true;
          me.cues.push(c);
        });
      }, function () { busy = false; again = now + 10000; });
    } };
    return me;
  }

  // Znalezione napisy: najpierw pasujące do pliku, potem popularne.
  function sortSubtitles(list) {
    return list.map(function (s, i) { return { s: s, i: i }; }).sort(function (a, b) {
      return (b.s.IsHashMatch ? 1 : 0) - (a.s.IsHashMatch ? 1 : 0) || (b.s.DownloadCount || 0) - (a.s.DownloadCount || 0) || a.i - b.i;
    }).map(function (x) { return x.s; });
  }

  // Ścieżka, której wcześniej nie było. Numery ścieżek mogą się przesunąć, więc ich nie porównujemy.
  function newSubtitle(before, after) {
    function external(s) { return s.Type === 'Subtitle' && s.IsExternal; }
    function key(s) { return JSON.stringify([s.Path, s.DisplayTitle, s.Language, s.Codec]); }
    var known = before.filter(external).map(key);
    return after.filter(external).filter(function (s) {
      var i = known.indexOf(key(s));
      if (i >= 0) known.splice(i, 1);
      return i < 0;
    })[0] || null;
  }

  // Blokada przed dziećmi, nie szyfrowanie: tokeny i tak leżą w pamięci aplikacji.
  function pinHash(userId, pin) {
    var s = userId + ':' + pin, h = 2166136261;
    for (var i = 0; i < s.length; i++) h = Math.imul(h ^ s.charCodeAt(i), 16777619);
    return (h >>> 0).toString(16);
  }

  // Dźwięk, którego telewizor nie odtworzy. LG nie zna też Opus i Vorbis poza plikami WebM, a w AVI także AAC i Dolby Digital Plus.
  function needsAudioTranscode(codec, lg, container) {
    if (/^(dts|dca|truehd|mlp)/i.test(codec || '')) return true;
    return !!lg && (/^(opus|vorbis)/i.test(codec || '') ? !/^webm/i.test(container || '') : /^avi/i.test(container || '') && /^(aac|eac3)/i.test(codec || ''));
  }

  // Serwer Kinory oznacza filmy DivX i Xvid z nierównym zapisem klatek. Samsung je otwiera, ale obraz się tnie, a telewizor nie zgłasza błędu.
  function needsVideoTranscode(video, lg) { return !lg && !!video && video.UnevenFrames === true; }

  var YT_ID = /^[A-Za-z0-9_-]{11}$/;
  function youtubeId(url) {
    var m = String(url || '').match(/^https?:\/\/(?:www\.|m\.)?(?:youtu\.be\/([^?&#\/]+)|youtube\.com\/watch\?(?:[^#]*&)?v=([^&#]+))/i);
    var id = m && (m[1] || m[2]);
    return id && YT_ID.test(id) ? id : null;
  }

  function words(text) {
    return String(text).toLowerCase().split(/[^0-9a-z\u00c0-\u024f\u0400-\u04ff]+/).filter(Boolean);
  }

  // Pierwszy wynik wyszukiwania, który ma w nazwie cały tytuł i słowo „zwiastun” lub „trailer”.
  function pickTrailer(page, titles) {
    var wanted = titles.filter(Boolean).map(words).filter(function (w) { return w.length; });
    var re = /"videoRenderer":\{"videoId":"([A-Za-z0-9_-]{11})"[\s\S]*?"title":\{"runs":\[\{"text":"((?:[^"\\]|\\.)*)"/g;
    var m;
    while ((m = re.exec(page))) {
      var found = words(m[2].replace(/\\u0026/g, ' '));
      var has = function (w) { return found.indexOf(w) >= 0; };
      if ((has('zwiastun') || has('trailer')) && wanted.some(function (t) { return t.every(has); })) return m[1];
    }
    return null;
  }

  // Karta „Następny odcinek”. Gdy napisy końcowe trwają do końca pliku, stoi od ich początku i po 10 s uruchamia odcinek.
  // Bez nich (albo gdy jest po nich jeszcze scena) stoi na ostatnie 30 s i nic nie ucina.
  function toEnd(credits, duration) { return !!credits && duration - credits.end <= 15; }
  function nextCard() {
    var shown = null, last = 0, cancelled = false;
    return {
      cancel: function () { cancelled = true; },
      cancelled: function () { return cancelled; },
      // null: karty nie ma; left: sekundy do następnego odcinka; go: czas go włączyć, nie czekając na koniec pliku.
      tick: function (credits, duration, position) {
        var early = toEnd(credits, duration);
        var from = early ? credits.start : duration >= 120 ? duration - 30 : Infinity;
        if (cancelled || !(duration > 0) || position < from) { shown = null; return null; }
        // Liczy się czas filmu, więc pauza zatrzymuje odliczanie, a przewinięcie zaczyna je od nowa.
        if (shown === null || Math.abs(position - last) > 3) shown = position;
        last = position;
        var left = Math.max(0, duration - position), wait = 10 - (position - shown);
        return early ? { left: Math.min(left, Math.max(0, wait)), go: wait <= 0 } : { left: left, go: false };
      }
    };
  }
  var lib = { nextCard: nextCard, toEnd: toEnd,
    sortSubtitles: sortSubtitles, newSubtitle: newSubtitle, needsAudioTranscode: needsAudioTranscode, needsVideoTranscode: needsVideoTranscode, youtubeId: youtubeId, pickTrailer: pickTrailer,
    TICKS: TICKS, serverCandidates: serverCandidates, isNew: isNew, formatTime: formatTime,
    formatDuration: formatDuration, ageLabel: ageLabel, parseVtt: parseVtt, subtitleParts: subtitleParts, pinHash: pinHash
  };
  if (typeof module !== 'undefined') module.exports = lib;
  else root.Lib = lib;
})(this);
