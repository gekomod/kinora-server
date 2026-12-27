window.APP_VERSION='0.1.79';
;
// Kinora w przeglądarce: to, czego nie ma w wersji na telewizory. Reszta kodu jest wspólna (katalog tizen/).
window.WEB = (function () {
  var ua = navigator.userAgent;
  var apple = /iPhone|iPad|iPod/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1);
  var safari = apple || (/Safari\//.test(ua) && !/Chrome|Chromium|Edg|Android/.test(ua));
  var chromium = /Chrome\/|Chromium\//.test(ua);
  var video = null, hls = null, touchAt = 0, guard = false, skip = 0, sliding = false;

  function can(type) {
    if (window.MediaSource && MediaSource.isTypeSupported(type)) return true;
    return !!document.createElement('video').canPlayType(type);
  }
  function device() {
    var system = /iPhone/.test(ua) ? 'iPhone' : apple ? 'iPad' : /Android/.test(ua) ? 'Android' : /Windows/.test(ua) ? 'Windows' : /Mac/.test(ua) ? 'Mac' : 'Linux';
    var browser = /Edg\//.test(ua) ? 'Edge' : /Firefox\/|FxiOS/.test(ua) ? 'Firefox' : /Chrome\/|CriOS/.test(ua) ? 'Chrome' : 'Safari';
    return browser + ', ' + system;
  }

  // ---------- co przeglądarka zagra sama ----------
  function codec(v) { return String(v || '').toLowerCase(); }
  function eightBit(v) { return !v.BitDepth || v.BitDepth <= 8; }
  function hears(name) {
    var c = codec(name);
    if (!c || c === 'aac' || c === 'mp3') return true;
    if (c === 'ac3') return can('audio/mp4; codecs="ac-3"');
    if (c === 'eac3') return can('audio/mp4; codecs="ec-3"');
    if (c === 'flac') return can('audio/mp4; codecs="flac"');
    if (c === 'opus') return can('audio/mp4; codecs="opus"') || can('audio/webm; codecs="opus"');
    if (c === 'vorbis') return can('audio/webm; codecs="vorbis"');
    return false; // DTS, TrueHD i inne
  }
  function sees(v, container) {
    if (!v) return true;
    var c = codec(v.Codec), box = codec(container);
    var boxOk = /mp4|m4v|mov/.test(box) || (/mkv|matroska/.test(box) && chromium) || (/webm/.test(box) && can('video/webm; codecs="vp9"'));
    if (!boxOk) return false;
    if (c === 'h264') return eightBit(v);
    if (c === 'hevc') return can(eightBit(v) ? 'video/mp4; codecs="hvc1.1.6.L120.90"' : 'video/mp4; codecs="hvc1.2.4.L150.B0"');
    if (c === 'av1') return can('video/mp4; codecs="av01.0.08M.10"');
    if (c === 'vp9') return can('video/webm; codecs="vp9"');
    if (c === 'vp8') return can('video/webm; codecs="vp8"');
    return false;
  }
  function copies(v) { return !!v && codec(v.Codec) === 'h264' && eightBit(v); }

  // ---------- „Wstecz” przeglądarki ----------
  // Jeden dodatkowy wpis w historii, dopóki jest dokąd wracać w aplikacji.
  function deeper() { return App.stack.length > 1 || !!Modal.close; }
  function sync() {
    if (deeper() && !guard) { guard = true; history.pushState({ kinora: 1 }, ''); }
    else if (!deeper() && guard) { guard = false; skip++; history.back(); }
  }
  window.addEventListener('popstate', function () {
    if (skip) { skip--; return; }
    guard = false;
    if (Modal.close) Modal.close(); else back();
    sync();
  });

  // ---------- pełny ekran ----------
  function canFull() { return !!(document.fullscreenEnabled || document.webkitFullscreenEnabled); }
  function full() {
    var root = document.documentElement;
    if (document.fullscreenElement || document.webkitFullscreenElement) (document.exitFullscreen || document.webkitExitFullscreen).call(document);
    else (root.requestFullscreen || root.webkitRequestFullscreen).call(root);
  }

  // ---------- dotyk ----------
  var from = null;
  function touch(e) {
    touchAt = Date.now();
    document.documentElement.classList.remove('keys');
    if (!Player || !e.target.closest) return;
    var t = e.changedTouches[0], type = e.type === 'touchstart' ? 'down' : e.type === 'touchmove' ? 'move' : 'up';
    if (type === 'down') from = { x: t.clientX, y: t.clientY, many: e.touches.length > 1 };
    if (sliding || e.target.closest('.player .bar')) {
      sliding = type !== 'up';
      Player.pointer(type, { target: e.target, clientX: t.clientX });
      if (e.cancelable) e.preventDefault();
    } else if (type === 'up' && from && !from.many && Math.abs(t.clientX - from.x) + Math.abs(t.clientY - from.y) < 20 && e.target.closest('.player') && !e.target.closest('.osd:not(.hidden), .osd-top, .web-back, .center')) {
      // Safari nie zgłasza kliknięcia w samym filmie, więc dotknięcie obsługujemy sami.
      if (e.cancelable) e.preventDefault();
      Player.pointer('click', { target: document.querySelector('.player'), clientX: t.clientX });
    }
  }

  return {
    server: location.origin,
    device: device, hears: hears, sees: sees, copies: copies, canFull: canFull, full: full,
    touched: function () { return Date.now() - touchAt < 900; },
    // Jeden element na cały czas: iPhone pozwala grać z dźwiękiem tylko temu, który „widział” dotknięcie.
    video: function () {
      if (!video) { video = document.createElement('video'); video.setAttribute('playsinline', ''); }
      return video;
    },
    play: function (v, blocked) {
      var p = v.play();
      if (p) p.catch(function (e) { if (e && e.name === 'NotAllowedError') blocked(); });
    },
    attach: function (v, url, at, failed) {
      if (!/\.m3u8(\?|$)/.test(url) || (safari && v.canPlayType('application/vnd.apple.mpegurl')) || !window.Hls || !Hls.isSupported()) { v.src = url; return; }
      var tries = 0;
      // Serwer przygotowuje kolejne kawałki filmu na bieżąco, więc pierwszy może przyjść po kilkunastu sekundach.
      hls = new Hls({ startPosition: at, maxBufferLength: 30, fragLoadPolicy: { default: { maxTimeToFirstByteMs: 60000, maxLoadTimeMs: 120000, timeoutRetry: { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 }, errorRetry: { maxNumRetry: 4, retryDelayMs: 1000, maxRetryDelayMs: 8000 } } } });
      hls.on(Hls.Events.ERROR, function (_, data) {
        if (!data.fatal) return;
        if (data.type === Hls.ErrorTypes.MEDIA_ERROR && tries++ < 2) hls.recoverMediaError(); else failed();
      });
      hls.loadSource(url);
      hls.attachMedia(v);
    },
    detach: function () { if (hls) { hls.destroy(); hls = null; } },
    // Klawiatura komputera. Zwraca true, gdy klawisz zostaje dla przeglądarki albo jest już obsłużony.
    key: function (e) {
      if (e.ctrlKey || e.metaKey || e.altKey) return true;
      if (e.keyCode === 9) { document.documentElement.classList.add('keys'); return true; }
      if (e.target.tagName === 'INPUT') return false;
      document.documentElement.classList.add('keys');
      if (!Player || Modal.close) return false;
      if (e.key === ' ') { e.preventDefault(); Player.key(KEYS.PLAY_PAUSE); return true; }
      if (e.key === 'f' && canFull()) { full(); return true; }
      return false;
    },
    start: function () {
      var draw = window.render;
      window.render = function () {
        draw();
        var screen = document.querySelector('#app > .screen');
        if (App.stack.length > 1 && !screen.querySelector('.rail')) {
          var b = add(screen, h('<button class="web-back" tabindex="-1">' + '<svg class="icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="M15 5l-7 7 7 7"/></svg></button>'));
          b.setAttribute('aria-label', T('Wstecz'));
          on(b, back);
        }
        if (App.profile) try { sessionStorage.setItem('kinora.who', App.profile.userId); } catch (e) { /* tryb prywatny */ }
        sync();
      };
      new MutationObserver(sync).observe(document.getElementById('modal'), { childList: true });
      ['touchstart', 'touchmove', 'touchend'].forEach(function (type) { document.addEventListener(type, touch, { passive: false }); });
      // Tab przesuwa też nasze zaznaczenie.
      document.addEventListener('focusin', function (e) {
        var el = e.target.closest('.f');
        if (el && el !== Nav.current && Nav.scope().contains(el)) Nav.focus(el, true);
      });
      document.addEventListener('dblclick', function (e) { if (Player && canFull() && !WEB.touched() && !e.target.closest('.osd, .osd-top, .web-back')) full(); });
      var bless = function () { if (!Player) WEB.video().load(); document.removeEventListener('click', bless, true); };
      document.addEventListener('click', bless, true);

      // Odświeżenie strony nie pyta drugi raz „Kto ogląda?”. PIN zawsze trzeba podać.
      var list = profiles(), who = null;
      try { who = sessionStorage.getItem('kinora.who'); } catch (e) { /* tryb prywatny */ }
      var last = list.filter(function (p) { return p.userId === who; })[0] || (list.length === 1 ? list[0] : null);
      if (last && !last.pin) enter(last); else if (list.length) reset('profiles'); else reset('login', {});
    }
  };
})();

;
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

  var lib = {
    sortSubtitles: sortSubtitles, newSubtitle: newSubtitle, needsAudioTranscode: needsAudioTranscode, needsVideoTranscode: needsVideoTranscode, youtubeId: youtubeId, pickTrailer: pickTrailer,
    TICKS: TICKS, serverCandidates: serverCandidates, isNew: isNew, formatTime: formatTime,
    formatDuration: formatDuration, ageLabel: ageLabel, parseVtt: parseVtt, pinHash: pinHash
  };
  if (typeof module !== 'undefined') module.exports = lib;
  else root.Lib = lib;
})(this);

;
// Mały klient Jellyfin, odpowiednik data/Jellyfin.kt z aplikacji na Androida.
var store = {
  get: function (key, fallback) {
    try { var v = localStorage.getItem('kinora.' + key); return v === null ? fallback : JSON.parse(v); } catch (e) { return fallback; }
  },
  set: function (key, value) { try { localStorage.setItem('kinora.' + key, JSON.stringify(value)); } catch (e) { /* brak miejsca */ } }
};

// Ten sam kod działa na Samsungu (Tizen), LG (webOS) i w przeglądarce (WEB, katalog web/).
var WEB = window.WEB || null;
function tvName() { return WEB ? WEB.device() : window.PalmSystem ? 'LG TV' : 'Samsung TV'; }

function deviceId(userName) {
  var id = store.get('installId');
  if (!id) { id = Date.now().toString(36) + Math.random().toString(36).slice(2, 10); store.set('installId', id); }
  return id + '-' + Lib.pinHash('device', String(userName || '').toLowerCase());
}

function Jellyfin(server, token, userId, userName) {
  this.server = server;
  this.token = token || null;
  this.userId = userId || '';
  this.userName = userName || '';
}

Jellyfin.prototype.url = function (path, query) {
  var parts = [];
  Object.keys(query || {}).forEach(function (k) {
    var v = query[k];
    if (v !== null && v !== undefined && v !== '') parts.push(k + '=' + encodeURIComponent(v));
  });
  return this.server + '/' + path + (parts.length ? '?' + parts.join('&') : '');
};

Jellyfin.prototype.request = function (method, path, query, body, wait) {
  var headers = {
    Authorization: 'MediaBrowser Client="Kinora", Device="' + tvName() + '", DeviceId="' + deviceId(this.userName) +
      '", Version="' + (window.APP_VERSION || '0.1') + '"' + (this.token ? ', Token="' + this.token + '"' : '')
  };
  if (body) headers['Content-Type'] = 'application/json';
  var url = this.url(path, query);
  var timeout = new Promise(function (_, reject) { setTimeout(function () { reject(new Error('timeout')); }, wait || 15000); });
  var call = fetch(url, { method: method, headers: headers, body: body ? JSON.stringify(body) : undefined }).then(function (r) {
    if (!r.ok) { var e = new Error('HTTP ' + r.status); e.status = r.status; throw e; }
    return r.text();
  }).then(function (t) { try { return t ? JSON.parse(t) : null; } catch (e) { return t; } });
  return Promise.race([call, timeout]);
};

Jellyfin.prototype.get = function (path, query) { return this.request('GET', path, query); };
Jellyfin.prototype.items = function (path, query) {
  return this.get(path, Object.assign({ userId: this.userId }, query)).then(function (r) { return r.Items || []; });
};
// Lista bez opakowania w Items (np. LocalTrailers).
Jellyfin.prototype.items0 = function (path) { return this.get(path, { userId: this.userId }); };
Jellyfin.prototype.login = function (name, password) {
  var server = this.server;
  this.userName = name;
  return this.request('POST', 'Users/AuthenticateByName', null, { Username: name, Pw: password }).then(function (r) { return profileOf(server, r); });
};
function profileOf(server, r) {
  return { server: server, userId: r.User.Id, userName: r.User.Name, token: r.AccessToken, imageTag: r.User.PrimaryImageTag || null };
}
// Logowanie kodem: telewizor pokazuje cyfry, a zatwierdza je ktoś już zalogowany.
Jellyfin.prototype.quickStart = function () { return this.request('POST', 'QuickConnect/Initiate', null, {}); };
// Profil po zatwierdzeniu, wcześniej null.
Jellyfin.prototype.quickPoll = function (secret) {
  var self = this;
  return this.get('QuickConnect/Connect', { secret: secret }).then(function (r) {
    if (!r.Authenticated) return null;
    return self.request('POST', 'Users/AuthenticateWithQuickConnect', null, { Secret: secret }).then(function (a) { return profileOf(self.server, a); });
  });
};

var DATES = 'DateCreated,DateLastMediaAdded';
Jellyfin.prototype.views = function () {
  return this.items('UserViews').then(function (list) {
    return list.filter(function (v) { return [undefined, null, 'movies', 'tvshows', 'boxsets', 'homevideos', 'mixed'].indexOf(v.CollectionType) >= 0; });
  });
};
Jellyfin.prototype.resume = function () { return this.items('UserItems/Resume', { mediaTypes: 'Video', limit: 12 }); };
Jellyfin.prototype.nextUp = function () { return this.items('Shows/NextUp', { limit: 16 }); };
Jellyfin.prototype.latest = function (parentId) {
  return this.get('Items/Latest', { userId: this.userId, parentId: parentId, limit: 16, fields: DATES });
};
Jellyfin.prototype.featured = function () {
  return this.items('Items', { recursive: true, includeItemTypes: 'Movie,Series', sortBy: 'Random', imageTypes: 'Backdrop', fields: 'Overview,Genres,RemoteTrailers,OriginalTitle', limit: 6 });
};
Jellyfin.prototype.favorites = function () {
  return this.items('Items', { recursive: true, filters: 'IsFavorite', includeItemTypes: 'Movie,Series,Episode', fields: DATES });
};
Jellyfin.prototype.browse = function (parentId, collectionType, sort, filter, start) {
  var type = collectionType === 'movies' ? 'Movie' : collectionType === 'tvshows' ? 'Series' : parentId ? null : 'Movie,Series';
  return this.get('Items', {
    userId: this.userId, parentId: parentId, sortBy: sort.by, sortOrder: sort.order, recursive: type ? true : null,
    includeItemTypes: type, filters: filter, startIndex: start || 0, limit: 60, fields: DATES
  });
};
Jellyfin.prototype.search = function (term) {
  return this.items('Items', { searchTerm: term, recursive: true, includeItemTypes: 'Movie,Series,Episode', limit: 40, fields: DATES });
};
Jellyfin.prototype.item = function (id) { return this.get('Items/' + id, { userId: this.userId }); };
Jellyfin.prototype.seasons = function (id) { return this.items('Shows/' + id + '/Seasons'); };
Jellyfin.prototype.episodes = function (id, seasonId) {
  return this.items('Shows/' + id + '/Episodes', { seasonId: seasonId, fields: 'Overview' });
};
Jellyfin.prototype.nextEpisode = function (seriesId) {
  return this.items('Shows/NextUp', { seriesId: seriesId, enableResumable: true, limit: 1 }).then(function (l) { return l[0] || null; });
};
Jellyfin.prototype.similar = function (id) { return this.items('Items/' + id + '/Similar', { limit: 12 }); };
Jellyfin.prototype.setFavorite = function (id, on) { return this.request(on ? 'POST' : 'DELETE', 'UserFavoriteItems/' + id, { userId: this.userId }); };
Jellyfin.prototype.report = function (kind, itemId, sourceId, seconds, paused, session) {
  var path = { start: 'Sessions/Playing', progress: 'Sessions/Playing/Progress', stop: 'Sessions/Playing/Stopped' }[kind];
  return this.request('POST', path, null, {
    ItemId: itemId, MediaSourceId: sourceId, PositionTicks: Math.round(seconds * Lib.TICKS), IsPaused: paused,
    PlayMethod: session ? 'Transcode' : 'DirectPlay', PlaySessionId: session || undefined, CanSeek: true
  });
};
// Strumień HLS przygotowany przez serwer. copyHevc: obraz może zostać bez zmian, przerabiany jest tylko dźwięk.
Jellyfin.prototype.transcode = function (itemId, sourceId, audioIndex, copyHevc) {
  var server = this.server;
  return this.request('POST', 'Items/' + itemId + '/PlaybackInfo', { userId: this.userId }, {
    UserId: this.userId, MediaSourceId: sourceId, AudioStreamIndex: audioIndex, MaxStreamingBitrate: 80000000,
    EnableDirectPlay: false, EnableDirectStream: false, EnableTranscoding: true,
    AllowVideoStreamCopy: true, AllowAudioStreamCopy: true, AutoOpenLiveStream: true,
    DeviceProfile: {
      MaxStreamingBitrate: 80000000,
      TranscodingProfiles: [{
        Type: 'Video', Container: 'ts', Protocol: 'hls', Context: 'Streaming', VideoCodec: copyHevc ? 'h264,hevc' : 'h264',
        AudioCodec: WEB ? 'aac' : 'aac,ac3', MaxAudioChannels: '6', BreakOnNonKeyFrames: true
      }],
      SubtitleProfiles: [{ Format: 'vtt', Method: 'External' }]
    }
  }).then(function (r) {
    var source = r && r.MediaSources && r.MediaSources[0];
    if (!source || !source.TranscodingUrl) throw new Error('transcoding refused');
    return { url: server + source.TranscodingUrl, session: r.PlaySessionId };
  });
};
Jellyfin.prototype.stopTranscode = function (session) {
  return this.request('DELETE', 'Videos/ActiveEncodings', { deviceId: deviceId(this.userName), playSessionId: session });
};
// Najpierw zawsze oryginalny plik: static=true wyłącza przetwarzanie po stronie serwera.
Jellyfin.prototype.streamUrl = function (itemId, sourceId) {
  return this.url('Videos/' + itemId + '/stream', { static: true, mediaSourceId: sourceId, ApiKey: this.token });
};
Jellyfin.prototype.subtitleUrl = function (itemId, sourceId, index) {
  return this.url('Videos/' + itemId + '/' + sourceId + '/Subtitles/' + index + '/0/Stream.vtt', { ApiKey: this.token });
};
var SUBTITLE_CODES = { pl: 'pol', en: 'eng', de: 'ger' };
// Szuka wtyczka serwera, np. OpenSubtitles.
Jellyfin.prototype.findSubtitles = function (itemId, language) {
  return this.request('GET', 'Items/' + itemId + '/RemoteSearch/Subtitles/' + (SUBTITLE_CODES[language] || 'eng'), null, null, 30000)
    .then(function (list) { return Lib.sortSubtitles(list || []); });
};
// Serwer pobiera napisy i zapisuje je przy filmie. Plik widać dopiero po odświeżeniu w tle, a o nieudanym pobraniu
// serwer nie mówi, więc czekamy na nową ścieżkę: { all: ścieżki, added: nowa } albo null, gdy się nie pojawiła.
Jellyfin.prototype.addSubtitle = function (itemId, sourceId, subtitleId) {
  var api = this, before = null, tries = 20;
  function streams() {
    return api.item(itemId).then(function (it) {
      var sources = it.MediaSources || [];
      var source = sources.filter(function (s) { return s.Id === sourceId; })[0] || sources[0];
      return (source && source.MediaStreams) || [];
    });
  }
  function check() {
    return streams().then(function (all) {
      var added = Lib.newSubtitle(before, all);
      if (added) return { all: all, added: added };
      if (--tries <= 0) return null;
      return new Promise(function (resolve) { setTimeout(resolve, window.SUBTITLE_PAUSE || 1500); }).then(check);
    });
  }
  return streams().then(function (all) {
    before = all;
    return api.request('POST', 'Items/' + itemId + '/RemoteSearch/Subtitles/' + encodeURIComponent(subtitleId), null, null, 30000);
  }).then(check);
};
Jellyfin.prototype.image = function (id, kind, width) {
  return this.url('Items/' + id + '/Images/' + kind, kind === 'Logo' ? { maxWidth: width } : { fillWidth: width, maxWidth: width });
};
Jellyfin.prototype.poster = function (item, width) {
  if (item.ImageTags && item.ImageTags.Primary) return this.image(item.Id, 'Primary', width || 400);
  return item.SeriesId ? this.image(item.SeriesId, 'Primary', width || 400) : null;
};
Jellyfin.prototype.backdrop = function (item) {
  if (item.BackdropImageTags && item.BackdropImageTags.length) return this.image(item.Id, 'Backdrop', 1920);
  return item.ParentBackdropItemId ? this.image(item.ParentBackdropItemId, 'Backdrop', 1920) : null;
};
Jellyfin.prototype.logo = function (item) {
  if (item.ImageTags && item.ImageTags.Logo) return this.image(item.Id, 'Logo', 600);
  return item.ParentLogoItemId ? this.image(item.ParentLogoItemId, 'Logo', 600) : null;
};
Jellyfin.prototype.avatar = function (profile) {
  return profile.imageTag ? this.url('UserImage', { userId: profile.userId, tag: profile.imageTag }) : null;
};

// Pierwszy adres, pod którym odpowiada Jellyfin, albo null.
function findServer(input) {
  return Lib.serverCandidates(input).reduce(function (chain, address) {
    return chain.then(function (found) {
      if (found) return found;
      return new Jellyfin(address).get('System/Info/Public').then(
        function (info) { return info && info.Id ? address : null; },
        function () { return null; });
    });
  }, Promise.resolve(null));
}

;
// Języki: kluczem jest tekst polski, obok angielski i niemiecki.
var TEXTS = {
  'Nie można połączyć z serwerem': ['Cannot connect to the server', 'Keine Verbindung zum Server'],
  'Spróbuj ponownie': ['Try again', 'Erneut versuchen'],
  'Start': ['Home', 'Start'],
  'Szukaj': ['Search', 'Suche'],
  'Biblioteka': ['Library', 'Bibliothek'],
  'Moja lista': ['My list', 'Meine Liste'],
  'Ustawienia': ['Settings', 'Einstellungen'],
  'NOWE': ['NEW', 'NEU'],
  'O': ['E', 'F'],
  'Zaloguj się do Kinora': ['Sign in to Kinora', 'Bei Kinora anmelden'],
  'Połącz z serwerem': ['Connect to your server', 'Mit dem Server verbinden'],
  'Wpisz sam adres, bez http i https': ['Type just the address, no http needed', 'Nur die Adresse eingeben, ohne http und https'],
  'Łączenie…': ['Connecting…', 'Verbinden…'],
  'Błędna nazwa użytkownika lub hasło': ['Wrong username or password', 'Benutzername oder Passwort falsch'],
  'np. 192.168.1.10 lub filmy.mojadomena.pl': ['e.g. 192.168.1.10 or movies.example.com', 'z. B. 192.168.1.10 oder filme.example.com'],
  'Pod tym adresem nie ma serwera Jellyfin': ['No Jellyfin server found at this address', 'Unter dieser Adresse gibt es keinen Jellyfin-Server'],
  'Dalej': ['Next', 'Weiter'],
  'Nazwa użytkownika': ['Username', 'Benutzername'],
  'Hasło': ['Password', 'Passwort'],
  'Zapamiętaj mnie': ['Remember me', 'Angemeldet bleiben'],
  'Zaloguj się': ['Sign in', 'Anmelden'],
  'Zaloguj kodem': ['Sign in with a code', 'Mit Code anmelden'],
  'Wpisz ten kod w panelu serwera Kinora: Urządzenia → Szybkie logowanie. W Jellyfin: profil → Quick Connect.': ['Enter this code in the Kinora server panel: Urządzenia → Szybkie logowanie. In Jellyfin: profile → Quick Connect.', 'Gib diesen Code im Kinora-Server-Panel ein: Urządzenia → Szybkie logowanie. In Jellyfin: Profil → Quick Connect.'],
  'Logowanie kodem jest wyłączone na tym serwerze': ['Signing in with a code is turned off on this server', 'Die Anmeldung mit Code ist auf diesem Server deaktiviert'],
  'Kod wygasł. Spróbuj jeszcze raz.': ['The code has expired. Try again.', 'Der Code ist abgelaufen. Versuche es noch einmal.'],
  'Zmień serwer': ['Change server', 'Server wechseln'],
  'Błędny PIN': ['Wrong PIN', 'Falsche PIN'],
  'Nie pamiętam PIN-u': ['I forgot the PIN', 'PIN vergessen'],
  'Anuluj': ['Cancel', 'Abbrechen'],
  'Kto ogląda?': ['Who\'s watching?', 'Wer schaut?'],
  'PIN profilu {0}': ['PIN for {0}', 'PIN für {0}'],
  'Usunąć profil {0} z tego telewizora? Dodasz go ponownie, logując się hasłem.': ['Remove the profile {0} from this TV? You can add it again with the password.', 'Profil {0} von diesem Fernseher entfernen? Mit dem Passwort kannst du es wieder hinzufügen.'],
  'Usuń profil': ['Remove profile', 'Profil entfernen'],
  'Dodaj': ['Add', 'Hinzufügen'],
  'Gotowe': ['Done', 'Fertig'],
  'Zarządzaj profilami': ['Manage profiles', 'Profile verwalten'],
  'Oglądaj teraz': ['Watch now', 'Jetzt ansehen'],
  'Szczegóły': ['Details', 'Details'],
  'Kontynuuj oglądanie': ['Continue watching', 'Weiterschauen'],
  'Ostatnio dodane': ['Recently added', 'Neu hinzugefügt'],
  'Następne odcinki': ['Next up', 'Nächste Folgen'],
  'Ostatnio dodane: {0}': ['Latest: {0}', 'Neu in {0}'],
  'A–Z': ['A–Z', 'A–Z'],
  'Od najnowszych': ['Newest', 'Neueste zuerst'],
  'Ocena': ['Rating', 'Bewertung'],
  'Wszystko': ['All', 'Alle'],
  'Nieobejrzane': ['Unwatched', 'Ungesehen'],
  'Rozpoczęte': ['In progress', 'Angefangen'],
  'Ulubione': ['Favorites', 'Favoriten'],
  'Sortuj: {0}': ['Sort: {0}', 'Sortierung: {0}'],
  'Filtr: {0}': ['Filter: {0}', 'Filter: {0}'],
  'Tytuły: {0}': ['Titles: {0}', 'Titel: {0}'],
  'Nic tu jeszcze nie ma': ['Nothing here yet', 'Hier ist noch nichts'],
  'Pokaż więcej': ['Show more', 'Mehr anzeigen'],
  'Tytuł filmu, bajki lub serialu': ['Movie or show title', 'Titel eines Films oder einer Serie'],
  'Nic nie znaleziono': ['Nothing found', 'Nichts gefunden'],
  'Sezony: {0}': ['Seasons: {0}', 'Staffeln: {0}'],
  'SERIAL': ['SERIES', 'SERIE'],
  'FILM': ['MOVIE', 'FILM'],
  'Wznów od {0}': ['Resume {0}', 'Fortsetzen ab {0}'],
  'Od początku': ['From the beginning', 'Von Anfang an'],
  'Na mojej liście': ['On my list', 'Auf meiner Liste'],
  '+ Moja lista': ['+ My list', '+ Meine Liste'],
  'Obsada: {0}': ['Cast: {0}', 'Besetzung: {0}'],
  'Podobne': ['Similar', 'Ähnliche Titel'],
  'Konto i profile': ['Account and profiles', 'Konto und Profile'],
  '{0}  •  przełącz, dodaj lub usuń profil': ['{0}  •  switch, add or remove profiles', '{0}  •  Profile wechseln, hinzufügen oder entfernen'],
  'Nowy PIN (4 cyfry)': ['New PIN (4 digits)', 'Neue PIN (4 Ziffern)'],
  'Powtórz nowy PIN': ['Repeat the new PIN', 'Neue PIN wiederholen'],
  'Zmień PIN': ['Change PIN', 'PIN ändern'],
  'Ustaw PIN profilu': ['Set a profile PIN', 'Profil-PIN festlegen'],
  'Włączony': ['On', 'Aktiv'],
  'Dla dziecka załóż w Jellyfin osobnego użytkownika tylko z bajkami, a swój profil zabezpiecz PIN-em': ['For a child, create a separate Jellyfin user with kids libraries only, and protect your own profile with a PIN', 'Lege für ein Kind in Jellyfin einen eigenen Benutzer nur mit Kinderinhalten an und schütze dein Profil mit einer PIN'],
  'Obecny PIN': ['Current PIN', 'Aktuelle PIN'],
  'Usuń PIN': ['Remove PIN', 'PIN entfernen'],
  'Język aplikacji': ['App language', 'App-Sprache'],
  'Jak w telewizorze': ['Same as TV', 'Wie am Fernseher'],
  'Preferowany dźwięk': ['Preferred audio', 'Bevorzugte Tonspur'],
  'Preferowane napisy': ['Preferred subtitles', 'Bevorzugte Untertitel'],
  'Jak w pliku': ['As in the file', 'Wie in der Datei'],
  'Wyłączone': ['Off', 'Aus'],
  'Polski': ['Polish', 'Polnisch'],
  'Angielski': ['English', 'Englisch'],
  'Niemiecki': ['German', 'Deutsch'],
  'Następny odcinek': ['Next episode', 'Nächste Folge'],
  'Włączaj automatycznie': ['Play automatically', 'Automatisch abspielen'],
  'Nie włączaj': ['Do not play', 'Nicht abspielen'],
  'Wygaszacz ekranu': ['Screensaver', 'Bildschirmschoner'],
  'Włączony, po 2 minutach': ['On, after 2 minutes', 'An, nach 2 Minuten'],
  'Zwiastun na banerze': ['Trailer on the banner', 'Trailer im Banner'],
  'Z dźwiękiem, po 10 s': ['With sound, after 10 s', 'Mit Ton, nach 10 s'],
  'Bez dźwięku, po 10 s': ['Muted, after 10 s', 'Ohne Ton, nach 10 s'],
  'Wyłączony': ['Off', 'Aus'],
  'O aplikacji': ['About', 'Über die App'],
  'Kinora {0} dla telewizora': ['Kinora {0} for TV:', 'Kinora {0} für TV:'],
  'Odtwarzaj': ['Play', 'Abspielen'],
  'Pauza': ['Pause', 'Pause'],
  'Napisy: {0}': ['Subtitles: {0}', 'Untertitel: {0}'],
  'wyłączone': ['off', 'aus'],
  'Napisy': ['Subtitles', 'Untertitel'],
  'Szukaj napisów…': ['Search for subtitles…', 'Untertitel suchen…'],
  'Szukanie…': ['Searching…', 'Suche läuft…'],
  'Pobieranie napisów…': ['Downloading subtitles…', 'Untertitel werden heruntergeladen…'],
  'pasują do pliku': ['matches the file', 'passt zur Datei'],
  'Pobrania: {0}': ['Downloads: {0}', 'Downloads: {0}'],
  'Nie znaleziono napisów. Jeśli tak jest zawsze, sprawdź w Jellyfin wtyczkę z napisami, np. OpenSubtitles.': ['No subtitles found. If this always happens, check the subtitle plugin in Jellyfin, e.g. OpenSubtitles.', 'Keine Untertitel gefunden. Wenn das immer so ist, prüfe in Jellyfin das Untertitel-Plugin, z. B. OpenSubtitles.'],
  'Ten użytkownik nie może pobierać napisów. Administrator włączy to w Jellyfin, w ustawieniach użytkownika.': ['This user may not download subtitles. An administrator can allow it in the Jellyfin user settings.', 'Dieser Benutzer darf keine Untertitel herunterladen. Ein Administrator kann das in den Jellyfin-Benutzereinstellungen erlauben.'],
  'Napisy się nie pojawiły. Serwer mógł ich nie pobrać, np. z powodu limitu OpenSubtitles.': ['The subtitles did not appear. The server may have failed to download them, e.g. because of the OpenSubtitles limit.', 'Die Untertitel sind nicht erschienen. Der Server konnte sie vielleicht nicht herunterladen, z. B. wegen des OpenSubtitles-Limits.'],
  'Dźwięk': ['Audio', 'Ton'],
  'Dźwięk: {0}': ['Audio: {0}', 'Ton: {0}'],
  'Telewizor nie potrafi odtworzyć tego pliku.': ['This TV cannot play this file.', 'Der Fernseher kann diese Datei nicht abspielen.'],
  'Serwer też nie przygotował pliku. Sprawdź w Jellyfin, czy ten użytkownik może transkodować.': ['The server could not prepare it either. Check in Jellyfin that this user is allowed to transcode.', 'Auch der Server konnte sie nicht vorbereiten. Prüfe in Jellyfin, ob dieser Benutzer transkodieren darf.'],
  'Transkodowanie jest wyłączone w Ustawieniach.': ['Transcoding is turned off in Settings.', 'Transkodieren ist in den Einstellungen ausgeschaltet.'],
  'Transkodowanie': ['Transcoding', 'Transkodierung'],
  'Tylko gdy trzeba': ['Only when needed', 'Nur wenn nötig'],
  'Nigdy': ['Never', 'Nie'],
  'Wstecz': ['Back', 'Zurück'],
  'Jak w przeglądarce': ['Same as the browser', 'Wie im Browser'],
  'Kinora {0} w przeglądarce': ['Kinora {0} in the browser', 'Kinora {0} im Browser'],
  'Pełny ekran': ['Full screen', 'Vollbild'],
  'Przeglądarka nie potrafi odtworzyć tego pliku.': ['This browser cannot play this file.', 'Der Browser kann diese Datei nicht abspielen.']
};
var LANGUAGES = ['pl', 'en', 'de'];
function lang() {
  var chosen = store.get('settings', {}).language;
  if (LANGUAGES.indexOf(chosen) >= 0) return chosen;
  var device = String(navigator.language || '').slice(0, 2).toLowerCase();
  return LANGUAGES.indexOf(device) >= 0 ? device : 'en';
}
function T(text, value) {
  var code = lang(), row = TEXTS[text];
  var out = code === 'pl' || !row ? text : row[code === 'en' ? 0 : 1];
  return value === undefined ? out : out.replace('{0}', function () { return value; });
}
if (typeof module !== 'undefined') module.exports = { TEXTS: TEXTS };

;
// Pilot: fokus przeskakuje do najbliższego elementu .f w danym kierunku.
var KEYS = { LEFT: 37, UP: 38, RIGHT: 39, DOWN: 40, OK: 13, BACK: 10009, LG_BACK: 461, ESC: 27, BACKSPACE: 8, IME_DONE: 65376, IME_CANCEL: 65385,
  PLAY_PAUSE: 10252, PLAY: 415, PAUSE: 19, STOP: 413, FF: 417, RW: 412 };

var Nav = {
  current: null,
  scope: function () {
    var modal = document.getElementById('modal');
    return modal.firstChild ? modal : document.getElementById('app');
  },
  list: function () {
    return [].slice.call(Nav.scope().querySelectorAll('.f')).filter(function (e) { return e.offsetParent !== null || e.getClientRects().length; });
  },
  // quiet: zaznaczenie kursorem, bez przewijania ekranu pod kursorem.
  focus: function (el, quiet) {
    if (!el) return;
    if (Nav.current) Nav.current.classList.remove('focus');
    Nav.current = el;
    el.classList.add('focus');
    if (el.tagName !== 'INPUT' && document.activeElement) document.activeElement.blur();
    if (el.tagName === 'INPUT') el.focus();
    if (!quiet) Nav.reveal(el);
    if (Nav.changed) Nav.changed(el);
    var top = !quiet && el.closest('[data-top]');
    if (top) top.closest('.scroll').scrollTop = 0;
  },
  // scrollIntoView z „nearest” jest dopiero od Chrome 61, a Tizen 4.0 ma Chrome 56.
  reveal: function (el) {
    var margin = 24;
    for (var box = el.parentElement; box; box = box.parentElement) {
      var vertical = box.classList.contains('scroll'), horizontal = box.classList.contains('row');
      if (!vertical && !horizontal) continue;
      var r = el.getBoundingClientRect(), c = box.getBoundingClientRect();
      if (vertical) {
        if (r.top < c.top + margin) box.scrollTop -= c.top + margin - r.top;
        else if (r.bottom > c.bottom - margin) box.scrollTop += r.bottom - c.bottom + margin;
      } else if (r.left < c.left + 50) box.scrollLeft -= c.left + 50 - r.left;
      else if (r.right > c.right - 50) box.scrollLeft += r.right - c.right + 50;
    }
  },
  first: function () {
    var scope = Nav.scope();
    Nav.focus(scope.querySelector('.f[data-first]') || Nav.list()[0]);
  },
  ensure: function () {
    if (!Nav.current || !Nav.scope().contains(Nav.current)) Nav.first();
  },
  move: function (dir) {
    Nav.ensure();
    if (!Nav.current) return;
    var from = Nav.current.getBoundingClientRect();
    var horizontal = dir === 'left' || dir === 'right';
    var sign = dir === 'left' || dir === 'up' ? -1 : 1;
    var best = null, bestScore = Infinity;
    var list = Nav.list(), row = horizontal && Nav.current.closest('.row');
    // Najpierw ten sam rząd: przewinięte kafelki leżą dalej niż menu boczne, więc menu by wygrywało.
    var rowNext = row && list.filter(function (el) {
      var r = el.getBoundingClientRect();
      return el !== Nav.current && row.contains(el) && (r.left + r.width / 2 - from.left - from.width / 2) * sign > 4;
    });
    if (rowNext && rowNext.length) list = rowNext;
    list.forEach(function (el) {
      if (el === Nav.current) return;
      // Góra i dół nie przeskakują między menu bocznym a treścią.
      if (!horizontal && !el.closest('.rail') !== !Nav.current.closest('.rail')) return;
      var r = el.getBoundingClientRect();
      var dx = (r.left + r.width / 2) - (from.left + from.width / 2);
      var dy = (r.top + r.height / 2) - (from.top + from.height / 2);
      var main = (horizontal ? dx : dy) * sign;
      var gap = horizontal ? Math.max(0, r.top - from.bottom, from.top - r.bottom) : Math.max(0, r.left - from.right, from.left - r.right);
      // Musi leżeć w wybranym kierunku; w bok tylko w tym samym rzędzie albo po sąsiedzku.
      if (main <= 4) return;
      if (horizontal && gap > 0 && !el.closest('.rail') && !Nav.current.closest('.rail')) return;
      var side = Math.abs(horizontal ? dy : dx);
      var score = horizontal ? main + gap * 4 + side : main * 3 + gap * 2 + side * 0.3;
      if (score < bestScore) { bestScore = score; best = el; }
    });
    // Wejście do menu bocznego zaczyna się od bieżącej zakładki.
    if (best && best.closest('.rail') && !Nav.current.closest('.rail')) best = Nav.scope().querySelector('.tab.active') || best;
    Nav.focus(best);
  }
};

;
// Pilot Magic (LG) działa jak mysz: najechanie zaznacza, kółko przewija, a w odtwarzaczu można klikać po pasku.
var Pointer = (function () {
  var WHEEL_STEP = 220;
  var x = null, y = null, row = null, arrows = null, okAt = 0, downAt = 0;

  function player() { return Player && !Modal.close ? Player : null; }
  function hideArrows() {
    row = null;
    if (arrows) arrows.forEach(function (a) { a.style.display = 'none'; });
  }
  // Strzałki przy brzegach rzędu, który nie mieści się na ekranie.
  function showArrows(target) {
    if (target.closest('.arrow')) return;
    var found = target.closest('.row');
    if (!found || found.scrollWidth <= found.clientWidth + 2 || !Nav.scope().contains(found)) { hideArrows(); return; }
    row = found;
    var r = row.getBoundingClientRect();
    arrows[0].style.left = r.left + 'px';
    arrows[1].style.left = (r.right - 70) + 'px';
    arrows.forEach(function (a) { a.style.display = 'block'; a.style.top = (r.top + r.height / 2 - 60) + 'px'; });
  }
  function move(e) {
    // Zdarzenie bez ruchu (treść przesunęła się pod kursorem) nie zabiera zaznaczenia.
    if (e.clientX === x && e.clientY === y || WEB && WEB.touched()) return;
    x = e.clientX; y = e.clientY;
    if (player()) { Player.pointer('move', e); }
    var el = e.target.closest('.f');
    var typing = document.activeElement && document.activeElement.tagName === 'INPUT';
    if (el && el !== Nav.current && el.tagName !== 'INPUT' && !typing && Nav.scope().contains(el)) Nav.focus(el, true);
    showArrows(e.target);
  }
  function wheel(e) {
    var delta = e.deltaY || e.deltaX || -e.wheelDelta || 0;
    if (!delta) return;
    e.preventDefault();
    var sign = delta > 0 ? 1 : -1;
    if (player()) { Player.wheel(-sign); return; }
    var box = e.target.closest('.scroll') || Nav.scope().querySelector('.scroll');
    var line = e.target.closest('.row');
    var vertical = box && box.scrollHeight > box.clientHeight;
    if (vertical && !e.deltaX) box.scrollTop += sign * WHEEL_STEP;
    else if (line) line.scrollLeft += sign * WHEEL_STEP;
    hideArrows();
  }
  function click(e) {
    // Ten sam przycisk OK przyszedł już jako klawisz: drugi raz nie klikamy.
    if (downAt && Date.now() - okAt < 350 && downAt >= okAt - 50) { e.stopPropagation(); e.preventDefault(); return; }
    var el = e.target.closest('.f');
    if (downAt && el && Nav.scope().contains(el)) Nav.focus(el, true);
    if (player() && Date.now() - okAt >= 350) Player.pointer('click', e);
  }

  return {
    start: function () {
      arrows = [-1, 1].map(function (dir) {
        var a = document.createElement('div');
        a.className = 'arrow ' + (dir < 0 ? 'left' : 'right');
        a.textContent = dir < 0 ? '\u2039' : '\u203a';
        a.addEventListener('click', function () { if (row) row.scrollLeft += dir * row.clientWidth * 0.8; });
        document.body.appendChild(a);
        return a;
      });
      document.addEventListener('mousemove', move);
      if (!WEB) document.addEventListener('wheel', wheel); // przeglądarka przewija sama
      document.addEventListener('mousedown', function (e) { downAt = Date.now(); if (player()) Player.pointer('down', e); });
      document.addEventListener('mouseup', function (e) { if (player()) Player.pointer('up', e); });
      document.addEventListener('click', click, true);
      // LG zgłasza schowanie kursora.
      document.addEventListener('cursorStateChange', function (e) { if (e.detail && !e.detail.visibility) hideArrows(); });
    },
    reset: hideArrows,
    // Wywoływane dla klawiszy; true, gdy to powtórka kliknięcia, które właśnie obsłużyliśmy.
    swallow: function (code) {
      if (code !== KEYS.OK) { if (code === KEYS.LEFT || code === KEYS.RIGHT || code === KEYS.UP || code === KEYS.DOWN) hideArrows(); return false; }
      if (Date.now() - downAt < 350) return true;
      okAt = Date.now();
      return false;
    }
  };
})();

;
// Wygaszacz: po dłuższej bezczynności tła z filmów i seriali. Nigdy w czasie odtwarzania.
var Saver = (function () {
  var DELAY = 2 * 60 * 1000, SLIDE = 12000;
  var timer = null, slideTimer = null, el = null, items = [], index = 0, x = null, y = null, swallowUntil = 0;

  function delay() { return window.SAVER_DELAY || DELAY; }
  function busy() { return (Player && Player.playing()) || document.hidden; }
  function arm() {
    clearTimeout(timer);
    timer = setTimeout(function () {
      if (busy() || settings().saver === false) arm(); else show();
    }, delay());
  }
  function clock() {
    var now = new Date();
    return now.getHours() + ':' + ('0' + now.getMinutes()).slice(-2);
  }
  function next() {
    if (!el) return;
    el.querySelector('time').textContent = clock();
    var item = items.length ? items[index % items.length] : null;
    var url = item && App.api && App.api.backdrop(item);
    // Napis i zegar wędrują, żeby nic nie świeciło stale w jednym miejscu.
    el.querySelector('.caption').className = 'caption spot' + (index % 4);
    index++;
    if (url) {
      var img = new Image();
      img.onload = function () {
        if (!el) return;
        var old = el.querySelectorAll('img');
        img.alt = '';
        el.insertBefore(img, el.firstChild);
        el.querySelector('h2').textContent = item.Name;
        el.querySelector('p').textContent = item.ProductionYear || '';
        for (var i = 0; i < old.length; i++) old[i].className = 'old';
        setTimeout(function () { for (var j = 0; j < old.length; j++) if (old[j].parentNode) old[j].parentNode.removeChild(old[j]); }, 1600);
      };
      img.src = url;
    }
    slideTimer = setTimeout(next, SLIDE);
  }
  function show() {
    if (el) return;
    HeroTrailer.stop();
    el = h('<div class="saver"><div class="caption"><h2></h2><p></p><time></time></div></div>');
    document.body.appendChild(el);
    items = [];
    index = 0;
    var mine = el;
    // Bez zalogowanego profilu nie pokazujemy zbiorów: tylko logo i zegar.
    if (!App.api) { el.querySelector('h2').textContent = 'KINORA'; next(); return; }
    App.api.items('Items', { recursive: true, includeItemTypes: 'Movie,Series', sortBy: 'Random', imageTypes: 'Backdrop', limit: 30 })
      .catch(function () { return []; })
      .then(function (list) {
        if (el !== mine) return;
        items = list;
        if (!list.length) el.querySelector('h2').textContent = 'KINORA';
        next();
      });
  }
  function hide() {
    if (!el) return;
    clearTimeout(slideTimer);
    document.body.removeChild(el);
    el = null;
    if (Nav.changed && Nav.current) Nav.changed(Nav.current);
  }
  // Każde dotknięcie pilota: liczymy czas od nowa. Gdy wygaszacz widać, tylko go zamyka.
  function input(e) {
    if (e.type === 'mousemove') {
      if (e.clientX === x && e.clientY === y) return;
      x = e.clientX; y = e.clientY;
    }
    arm();
    if (el) {
      hide();
      swallowUntil = Date.now() + (e.type === 'mousemove' ? 0 : 600);
    } else if (Date.now() >= swallowUntil || e.type === 'keydown') return;
    e.stopPropagation();
    e.preventDefault();
  }

  return {
    start: function () {
      ['keydown', 'mousemove', 'mousedown', 'mouseup', 'click', 'wheel'].forEach(function (type) { window.addEventListener(type, input, true); });
      document.addEventListener('visibilitychange', function () { hide(); arm(); });
      arm();
    },
    poke: function () { hide(); arm(); }
  };
})();

;
// Ekrany aplikacji. Każdy to funkcja (el, params) wypełniająca #app.
var App = { stack: [], profile: null, session: null, api: null, memory: {} };

function esc(s) {
  return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) {
    return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
  });
}
function h(html) { var t = document.createElement('template'); t.innerHTML = html.trim(); return t.content.firstChild; }
function on(el, fn) { el.addEventListener('click', fn); return el; }
function add(parent, child) { parent.appendChild(child); return child; }
function btn(label, fn, cls, first) {
  return on(h('<button class="f btn ' + (cls || '') + '"' + (first ? ' data-first' : '') + '>' + esc(label) + '</button>'), fn);
}
var LOGO = '<svg class="logo" viewBox="0 0 100 84"><path fill="#23867f" d="M18 0H42L22 84H0z"/><path fill="#7fd6c9" d="M68 0H100L55 42 30 46z"/><path fill="#2f9c93" d="M30 46L55 40 90 84H58z"/></svg>';
function svg(body) {
  return '<svg class="icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">' + body + '</svg>';
}
// Ikony rysowane, bo czcionki telewizorów nie mają części znaków.
var STAR = '<path d="M12 3l2.7 5.6 6.1.8-4.5 4.3 1.1 6.1L12 16.9 6.6 19.8l1.1-6.1-4.5-4.3 6.1-.8z"/>';
var ICONS = {
  home: svg('<path d="M3 11l9-8 9 8M5 9.5V21h5v-6h4v6h5V9.5"/>'),
  search: svg('<circle cx="11" cy="11" r="7"/><path d="M16.5 16.5L21 21"/>'),
  library: svg('<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M8 4v16M16 4v16M3 12h5M16 12h5"/>'),
  star: svg(STAR),
  settings: svg('<circle cx="12" cy="12" r="3"/><circle cx="12" cy="12" r="7"/><path d="M12 2v3M12 19v3M2 12h3M19 12h3M4.9 4.9L7 7M17 17l2.1 2.1M19.1 4.9L17 7M7 17l-2.1 2.1"/>'),
  play: svg('<path fill="currentColor" d="M7 4l13 8-13 8z"/>'),
  pause: svg('<path stroke-width="4" d="M8 5v14M16 5v14"/>'),
  restart: svg('<path d="M4 12a8 8 0 1 0 3-6.2M4 3v5h5"/>'),
  check: svg('<path d="M4 12.5l5 5L20 6.5"/>'),
  boxOn: svg('<rect x="3" y="3" width="18" height="18" rx="3"/><path d="M7 12.5l3.5 3.5L17 9"/>'),
  boxOff: svg('<rect x="3" y="3" width="18" height="18" rx="3"/>'),
  lock: svg('<rect x="5" y="11" width="14" height="10" rx="2"/><path d="M8 11V7a4 4 0 0 1 8 0v4"/>'),
  erase: svg('<path d="M8 5h13v14H8l-6-7zM11.5 9.5l5 5M16.5 9.5l-5 5"/>'),
  close: svg('<path d="M5 5l14 14M19 5L5 19"/>')
};
function label(element, icon, text) { element.innerHTML = ICONS[icon] + '<span>' + esc(text) + '</span>'; return element; }
var BRAND = '<div class="brand">' + LOGO + '<span>KINORA</span></div>';

function profiles() { return store.get('profiles', []); }
function saveProfile(p) {
  var list = profiles(), i = list.findIndex(function (x) { return x.server === p.server && x.userId === p.userId; });
  if (i >= 0) list[i] = p; else list.push(p);
  store.set('profiles', list);
}
function removeProfile(p) {
  store.set('profiles', profiles().filter(function (x) { return !(x.server === p.server && x.userId === p.userId); }));
}
function settings() { return Object.assign({ language: '', audio: '', subtitles: '', autoplay: true, transcode: 'auto', trailers: WEB ? 'off' : 'sound', saver: true }, store.get('settings', {})); }

// ---------- nawigacja między ekranami ----------
var Screens = {};
function render() {
  var top = App.stack[App.stack.length - 1];
  var el = h('<div class="screen"></div>');
  var app = document.getElementById('app');
  app.innerHTML = '';
  app.appendChild(el);
  Nav.current = null;
  Screens[top.name](el, top.params || {}, top);
  Nav.first();
}
function open(name, params) {
  var top = App.stack[App.stack.length - 1];
  if (top && Nav.current) top.focusKey = Nav.current.getAttribute('data-key');
  App.stack.push({ name: name, params: params });
  render();
}
function reset(name, params) { App.stack = [{ name: name, params: params }]; render(); }
function tab(name, params) {
  if (name === 'home') reset('home');
  else { App.stack = [{ name: 'home' }, { name: name, params: params }]; render(); }
}
function back() {
  if (App.stack.length > 1) { App.stack.pop(); render(); return true; }
  return false;
}
// Po wczytaniu danych wracamy na element, z którego wyszliśmy.
function restoreFocus(state) {
  var el = state.focusKey && document.querySelector('#app [data-key="' + state.focusKey + '"]');
  if (el) Nav.focus(el);
  else if (!Nav.current || !document.body.contains(Nav.current) || Nav.current.closest('.rail')) Nav.first();
}

function failed(el, error, retry) {
  if (error && error.status === 401 && App.profile) {
    var p = App.profile;
    removeProfile(p);
    App.profile = App.api = App.session = null;
    reset('login', { server: p.server, user: p.userName });
    return;
  }
  el.innerHTML = '<div class="center"><p>' + T('Nie można połączyć z serwerem') + '</p></div>';
  add(el.firstChild, btn(T('Spróbuj ponownie'), retry || render, 'primary'));
  Nav.first();
}
// Odpowiedź, która przyszła po zmianie ekranu, jest pomijana.
function load(el, promise, fill) {
  el.appendChild(h('<div class="spinner"></div>'));
  promise.then(function (data) {
    if (!document.body.contains(el)) return;
    el.querySelector('.spinner').remove();
    fill(data);
  }).catch(function (e) { if (document.body.contains(el)) failed(el, e); });
}

// Menu boczne + treść.
function shell(el, active) {
  var rail = add(el, h('<nav class="rail">' + LOGO + '</nav>'));
  [['home', 'home', 'Start'], ['search', 'search', 'Szukaj'], ['library', 'library', 'Biblioteka'], ['favorites', 'star', 'Moja lista'], ['settings', 'settings', 'Ustawienia']].forEach(function (t) {
    add(rail, on(h('<button class="f tab' + (t[0] === active ? ' active' : '') + '" data-key="tab-' + t[0] + '"><b>' + ICONS[t[1]] + '</b>' + T(t[2]) + '</button>'), function () { tab(t[0]); }));
  });
  return add(el, h('<main class="scroll"></main>'));
}

function card(item, wide, keyPrefix) {
  var api = App.api;
  var img = wide ? (api.backdrop(item) || api.poster(item, 600)) : api.poster(item);
  var data = item.UserData || {};
  var progress = item.RunTimeTicks && data.PlaybackPositionTicks ? Math.min(100, data.PlaybackPositionTicks * 100 / item.RunTimeTicks) : 0;
  var title = item.Type === 'Episode' ? (item.SeriesName || '') + ' · S' + (item.ParentIndexNumber || 0) + ':' + T('O') + (item.IndexNumber || 0) : item.Name;
  // Szeroki kafel ma kadr z filmu, więc tytuł musi być na nim: logo, a bez niego napis.
  var logo = wide && api.logo(item), name = '<strong>' + esc(item.SeriesName || item.Name) + '</strong>';
  var node = h('<button class="f card' + (wide ? ' wide' : '') + '" data-key="' + (keyPrefix || '') + item.Id + '">' +
    '<div class="art">' + (wide ? '' : '<i>' + esc(item.Name) + '</i>') + (img ? '<img class="pic" src="' + esc(img) + '" alt="">' : '') +
    (wide ? '<div class="shade-up"></div>' + (logo ? '<img class="title-logo" src="' + esc(logo) + '" alt="">' : name) : '') +
    (Lib.isNew(item, Date.now()) ? '<em>' + T('NOWE') + '</em>' : '') +
    (progress ? '<u><s style="width:' + progress + '%"></s></u>' : '') + '</div>' +
    '<span>' + esc(title) + '</span></button>');
  var pic = node.querySelector('.pic'), mark = node.querySelector('.title-logo');
  if (pic) pic.onerror = function () { pic.remove(); };
  if (mark) mark.onerror = function () { mark.parentNode.replaceChild(h(name), mark); };
  return on(node, function () {
    if (wide) open('player', { id: item.Id });
    else if (item.Type === 'BoxSet' || item.Type === 'Folder') open('library', { id: item.Id, name: item.Name });
    else open('detail', { id: item.Id });
  });
}
function row(parent, title, items, wide, prefix) {
  if (!items.length) return;
  var section = add(parent, h('<section><h2>' + esc(title) + '</h2><div class="row"></div></section>'));
  items.forEach(function (i) { add(section.lastChild, card(i, wide, prefix)); });
}

// ---------- logowanie ----------
Screens.login = function (el, params) {
  var server = params.server && params.server.indexOf('://') > 0 ? params.server : WEB ? WEB.server : null;
  el.innerHTML = '<div class="aurora"></div><div class="login">' + BRAND +
    '<h1>' + (server ? T('Zaloguj się do Kinora') : T('Połącz z serwerem')) + '</h1>' +
    '<p class="muted">' + (server ? esc(server) : T('Wpisz sam adres, bez http i https')) + '</p><form></form><p class="error"></p></div>';
  var form = el.querySelector('form'), error = el.querySelector('.error'), busy = false;
  form.onsubmit = function (e) { e.preventDefault(); };
  function input(type, hint, value, first) {
    var i = add(form, h('<input class="f" type="' + type + '" placeholder="' + hint + '"' + (first ? ' data-first' : '') + ' autocapitalize="off" autocorrect="off" spellcheck="false">'));
    i.value = value || '';
    return i;
  }
  function attempt(promise) {
    busy = true;
    error.textContent = T('Łączenie…');
    promise.then(function () { busy = false; }, function (e) {
      busy = false;
      error.textContent = e.status === 401 ? T('Błędna nazwa użytkownika lub hasło') : T('Nie można połączyć z serwerem');
    });
  }
  if (!server) {
    var address = input('text', T('np. 192.168.1.10 lub filmy.mojadomena.pl'), '', true);
    var connect = function () {
      if (busy || !address.value.trim()) return;
      attempt(findServer(address.value).then(function (found) {
        if (!found) { error.textContent = T('Pod tym adresem nie ma serwera Jellyfin'); return; }
        App.stack[App.stack.length - 1].params = { server: found };
        render();
      }));
    };
    address.submit = connect;
    add(form, btn(T('Dalej'), connect, 'primary'));
  } else {
    var user = input('text', T('Nazwa użytkownika'), params.user, true);
    var password = input('password', T('Hasło'));
    user.setAttribute('autocomplete', 'username');
    password.setAttribute('autocomplete', 'current-password');
    var remember = true;
    var check = add(form, btn('', function () {
      remember = !remember;
      label(check, remember ? 'boxOn' : 'boxOff', T('Zapamiętaj mnie'));
    }));
    label(check, 'boxOn', T('Zapamiętaj mnie'));
    var done = function (p) {
      if (remember) saveProfile(p); else App.session = p;
      App.profile = App.api = null;
      reset('profiles');
    };
    var login = function () {
      if (busy || !user.value.trim()) return;
      attempt(new Jellyfin(server).login(user.value.trim(), password.value).then(done));
    };
    var quick = function () {
      if (busy) return;
      // Własny identyfikator urządzenia: serwer nie może wylogować przy tym innego profilu z tego telewizora.
      var api = new Jellyfin(server, null, '', 'kod-' + Date.now());
      busy = true;
      error.textContent = T('Łączenie…');
      api.quickStart().then(function (q) {
        busy = false;
        error.textContent = '';
        codeDialog(api, q, done, function (text) { error.textContent = text; });
      }, function (e) {
        busy = false;
        error.textContent = e.status ? T('Logowanie kodem jest wyłączone na tym serwerze') : T('Nie można połączyć z serwerem');
      });
    };
    password.submit = login;
    user.submit = function () { Nav.focus(password); };
    add(form, btn(T('Zaloguj się'), login, 'primary'));
    add(form, btn(T('Zaloguj kodem'), quick));
    if (!WEB) add(form, btn(T('Zmień serwer'), function () { App.stack[App.stack.length - 1].params = {}; render(); }));
  }
};

// ---------- logowanie kodem ----------
function codeDialog(api, q, done, failed) {
  var modal = document.getElementById('modal'), before = Nav.current, timer = null, open = true;
  modal.innerHTML = '<div class="shade"><div class="dialog pin"><h2>' + esc(T('Zaloguj kodem')) + '</h2><p class="code">' + esc(String(q.Code).replace(/^(...)(...)$/, '$1 $2')) + '</p><p class="muted">' +
    esc(T('Wpisz ten kod w panelu serwera Kinora: Urządzenia → Szybkie logowanie. W Jellyfin: profil → Quick Connect.')) + '</p></div></div>';
  function close() { open = false; clearTimeout(timer); modal.innerHTML = ''; Modal.close = null; if (before && document.body.contains(before)) Nav.focus(before); else Nav.first(); }
  add(modal.querySelector('.dialog'), btn(T('Anuluj'), close));
  Modal.close = close;
  Nav.first();
  function poll() {
    api.quickPoll(q.Secret).then(function (p) {
      if (!open) return;
      if (!p) { timer = setTimeout(poll, 3000); return; }
      close();
      done(p);
    }, function (e) {
      if (!open) return;
      // Chwilowy brak sieci nie przerywa czekania; odpowiedź serwera z błędem oznacza, że kod wygasł.
      if (!e.status) { timer = setTimeout(poll, 3000); return; }
      close();
      failed(T('Kod wygasł. Spróbuj jeszcze raz.'));
    });
  }
  timer = setTimeout(poll, 2000);
}

// ---------- PIN ----------
// onEntered zwraca false, gdy PIN jest błędny.
function pinDialog(title, onEntered, onForgot) {
  var modal = document.getElementById('modal');
  var before = Nav.current;
  var digits = '';
  modal.innerHTML = '<div class="shade"><div class="dialog pin"><h2>' + esc(title) + '</h2><div class="dots"></div><p class="error"></p><div class="pad"></div></div></div>';
  var dots = modal.querySelector('.dots'), pad = modal.querySelector('.pad'), error = modal.querySelector('.error');
  function draw() {
    dots.innerHTML = [0, 1, 2, 3].map(function (i) { return '<i' + (i < digits.length ? ' class="full"' : '') + '></i>'; }).join('');
  }
  function close() { modal.innerHTML = ''; Modal.close = Modal.digit = null; if (before && document.body.contains(before)) Nav.focus(before); else Nav.first(); }
  function press(c) {
    error.textContent = '';
    digits += c;
    draw();
    if (digits.length === 4) {
      var entered = digits;
      digits = '';
      var ok = onEntered(entered, close);
      if (ok === false && modal.firstChild) { draw(); error.textContent = T('Błędny PIN'); }
    }
  }
  '123456789 0⌫'.split('').forEach(function (c) {
    if (c === ' ') { add(pad, h('<i></i>')); return; }
    var key = add(pad, btn(c, function () { if (c === '⌫') { digits = digits.slice(0, -1); draw(); } else press(c); }, 'key', c === '1'));
    if (c === '⌫') key.innerHTML = ICONS.erase;
  });
  if (onForgot) add(modal.querySelector('.dialog'), btn(T('Nie pamiętam PIN-u'), function () { close(); onForgot(); }));
  Modal.close = close;
  Modal.digit = press;
  draw();
  Nav.first();
}
var Modal = { close: null, digit: null };

function confirmDialog(title, text, yes, action) {
  var modal = document.getElementById('modal');
  var before = Nav.current;
  modal.innerHTML = '<div class="shade"><div class="dialog"><h2>' + esc(title) + '</h2><p>' + esc(text) + '</p><div class="actions"></div></div></div>';
  function close() { modal.innerHTML = ''; Modal.close = null; if (before && document.body.contains(before)) Nav.focus(before); else Nav.first(); }
  var actions = modal.querySelector('.actions');
  add(actions, btn(yes, function () { close(); action(); }, 'primary'));
  add(actions, btn(T('Anuluj'), close, '', true));
  Modal.close = close;
  Nav.first();
}

// ---------- „Kto ogląda?” ----------
function enter(p) {
  App.profile = p;
  App.api = new Jellyfin(p.server, p.token, p.userId, p.userName);
  App.memory = {};
  reset('home');
}
Screens.profiles = function (el, params) {
  var list = profiles();
  if (App.session && !list.some(function (p) { return p.userId === App.session.userId; })) list.push(App.session);
  if (!list.length) { App.stack = [{ name: 'login', params: {} }]; render(); return; }
  el.innerHTML = '<div class="aurora"></div><div class="profiles">' + BRAND + '<h1>' + T('Kto ogląda?') + '</h1><div class="who"></div><div class="actions"></div></div>';
  var who = el.querySelector('.who');
  var managing = params.managing;
  list.forEach(function (p, i) {
    var avatar = new Jellyfin(p.server).avatar(p);
    var tile = add(who, h('<button class="f person"' + (i === 0 ? ' data-first' : '') + '><div class="face c' + (i % 5) + '">' + (managing ? ICONS.close : esc(p.userName.charAt(0).toUpperCase())) +
      (avatar && !managing ? '<img src="' + esc(avatar) + '" alt="">' : '') + '</div><span>' + (p.pin ? ICONS.lock + ' ' : '') + esc(p.userName) + '</span></button>'));
    var drop = function () { removeProfile(p); if (App.session && App.session.userId === p.userId) App.session = null; render(); };
    var go = function () { if (managing) drop(); else enter(p); };
    on(tile, function () {
      if (!p.pin) { go(); return; }
      pinDialog(T('PIN profilu {0}', p.userName), function (pin, close) {
        if (Lib.pinHash(p.userId, pin) !== p.pin) return false;
        close();
        go();
      }, function () {
        confirmDialog(T('Nie pamiętam PIN-u'), T('Usunąć profil {0} z tego telewizora? Dodasz go ponownie, logując się hasłem.', p.userName), T('Usuń profil'), drop);
      });
    });
  });
  add(who, on(h('<button class="f person"><div class="face plus">+</div><span>' + T('Dodaj') + '</span></button>'), function () {
    open('login', { server: list[list.length - 1].server });
  }));
  add(el.querySelector('.actions'), btn(managing ? T('Gotowe') : T('Zarządzaj profilami'), function () {
    App.stack[App.stack.length - 1].params = { managing: !managing };
    render();
  }));
};

// ---------- start ----------
Screens.home = function (el, params, state) {
  var api = App.api, main = shell(el, 'home');
  var data = App.memory.home && Date.now() - App.memory.home.at < 30000 ? Promise.resolve(App.memory.home.data) :
    api.views().then(function (views) {
      return Promise.all([api.featured(), api.latest(), api.resume(), api.nextUp()].concat(views.map(function (v) { return api.latest(v.Id); }))).then(function (r) {
        var d = { views: views, featured: r[0], recent: r[1], resume: r[2], next: r[3], byView: r.slice(4) };
        App.memory.home = { at: Date.now(), data: d };
        return d;
      });
    });
  load(main, data, function (d) {
    var hero = d.featured[state.hero || 0] || d.featured[0];
    if (hero) {
      var box = add(main, h('<div class="hero" data-top></div>'));
      var timer = null;
      // Baner sam się przesuwa; czeka, gdy gra zwiastun albo otwarty jest odtwarzacz.
      var advance = function () {
        if (!document.body.contains(box)) return;
        if (HeroTrailer.node || document.querySelector('.player')) { schedule(); return; }
        var focused = box.querySelector('.f.focus');
        var key = focused && focused.getAttribute('data-key');
        state.hero = (state.hero + 1) % d.featured.length;
        paint(d.featured[state.hero]);
        // W przeglądarce strona mogła być przewinięta palcem lub kółkiem: baner nie wraca wtedy na górę.
        if (key) Nav.focus(box.querySelector('[data-key="' + key + '"]'), !!WEB);
      };
      var schedule = function () {
        clearTimeout(timer);
        // Dłużej niż 10 s do startu zwiastuna, żeby zdążył ruszyć.
        if (d.featured.length > 1) timer = setTimeout(advance, window.HERO_DELAY || 16000);
      };
      var paint = function (item) {
        state.hero = d.featured.indexOf(item);
        schedule();
        var logo = api.logo(item);
        var facts = (item.Genres || []).slice(0, 2).concat([item.ProductionYear, item.Type !== 'Series' && item.RunTimeTicks ? Lib.formatDuration(item.RunTimeTicks) : null]).filter(Boolean);
        box.innerHTML = '<img class="bg" src="' + esc(api.backdrop(item) || '') + '" alt=""><div class="fade"></div><div class="info">' +
          (logo ? '<img class="title-logo" src="' + esc(logo) + '" alt="">' : '<h1>' + esc(item.Name) + '</h1>') +
          '<p class="muted">' + esc(facts.join('  •  ')) + '</p><p class="overview">' + esc(item.Overview || '') + '</p><div class="actions"></div></div>';
        box.trailerItem = item;
        var actions = box.querySelector('.actions');
        var play = add(actions, btn('', function () {
          open(item.Type === 'Series' ? 'detail' : 'player', { id: item.Id });
        }, 'primary', true));
        label(play, 'play', T('Oglądaj teraz'));
        play.setAttribute('data-key', 'hero');
        add(actions, btn(T('Szczegóły'), function () { open('detail', { id: item.Id }); })).setAttribute('data-key', 'hero-info');
        if (d.featured.length > 1) add(actions, btn('›', function () {
          state.hero = (d.featured.indexOf(item) + 1) % d.featured.length;
          paint(d.featured[state.hero]);
          Nav.focus(box.querySelector('[data-key="hero-next"]'));
        })).setAttribute('data-key', 'hero-next');
      };
      paint(hero);
    }
    var tiles = add(main, h('<div class="row tiles"></div>'));
    d.views.forEach(function (v) {
      add(tiles, on(h('<button class="f tile" data-key="view-' + v.Id + '">' + esc(v.Name) + '</button>'), function () {
        open('library', { id: v.Id, name: v.Name, type: v.CollectionType });
      }));
    });
    row(main, T('Kontynuuj oglądanie'), d.resume, true, 'resume-');
    row(main, T('Ostatnio dodane'), d.recent, false, 'recent-');
    row(main, T('Następne odcinki'), d.next, false, 'next-');
    d.views.forEach(function (v, i) { row(main, T('Ostatnio dodane: {0}', v.Name), d.byView[i], false, v.Id + '-'); });
    restoreFocus(state);
  });
};

// ---------- biblioteka ----------
var SORTS = [
  { label: 'A–Z', by: 'SortName', order: 'Ascending' },
  { label: 'Ostatnio dodane', by: 'DateCreated', order: 'Descending' },
  { label: 'Od najnowszych', by: 'PremiereDate,SortName', order: 'Descending' },
  { label: 'Ocena', by: 'CommunityRating,SortName', order: 'Descending' }
];
var FILTERS = [['Wszystko', null], ['Nieobejrzane', 'IsUnplayed'], ['Rozpoczęte', 'IsResumable'], ['Ulubione', 'IsFavorite']];

Screens.library = function (el, params, state) {
  var api = App.api, main = shell(el, 'library');
  state.sort = state.sort || 0;
  state.filter = state.filter || 0;
  main.innerHTML = '<header data-top><h1>' + esc(params.name || T('Biblioteka')) + '</h1><p class="muted count"></p><div class="actions libs"></div><div class="actions tools"></div></header><div class="grid"></div>';
  var grid = main.querySelector('.grid'), count = main.querySelector('.count');
  api.views().then(function (views) {
    var libs = main.querySelector('.libs');
    [{ Id: null, Name: T('Wszystko') }].concat(views).forEach(function (v) {
      add(libs, btn(v.Name, function () {
        App.stack[App.stack.length - 1] = { name: 'library', params: { id: v.Id, name: v.Id ? v.Name : null, type: v.CollectionType } };
        render();
      }, (params.id || null) === v.Id ? 'primary' : '')).setAttribute('data-key', 'lib-' + v.Id);
    });
  }).catch(function () {});
  var tools = main.querySelector('.tools');
  function cycle(key, length, label) {
    var b = add(tools, btn(label(), function () {
      state[key] = (state[key] + 1) % length;
      b.textContent = label();
      fill(0);
    }, '', key === 'sort'));
  }
  cycle('sort', SORTS.length, function () { return T('Sortuj: {0}', T(SORTS[state.sort].label)); });
  cycle('filter', FILTERS.length, function () { return T('Filtr: {0}', T(FILTERS[state.filter][0])); });
  var request = 0;
  function fill(start) {
    var mine = ++request;
    if (!start) grid.innerHTML = '<div class="spinner"></div>';
    api.browse(params.id, params.type, SORTS[state.sort], FILTERS[state.filter][1], start).then(function (r) {
      if (mine !== request || !document.body.contains(grid)) return;
      var spinner = grid.querySelector('.spinner, .more');
      if (spinner) spinner.remove();
      var shown = start + r.Items.length;
      count.textContent = T('Tytuły: {0}', r.TotalRecordCount);
      r.Items.forEach(function (i) { add(grid, card(i)); });
      if (!r.Items.length && !start) grid.innerHTML = '<p class="muted">' + T('Nic tu jeszcze nie ma') + '</p>';
      if (shown < r.TotalRecordCount) add(grid, btn(T('Pokaż więcej'), function () {
        var last = grid.querySelectorAll('.card');
        Nav.focus(last[last.length - 1]);
        fill(shown);
      }, 'more'));
      if (!start) restoreFocus(state);
    }).catch(function (e) { if (mine === request && document.body.contains(grid)) failed(grid, e); });
  }
  fill(0);
};

Screens.favorites = function (el, params, state) {
  var main = shell(el, 'favorites');
  main.innerHTML = '<header data-top><h1>' + T('Moja lista') + '</h1></header>';
  load(main, App.api.favorites(), function (items) {
    var grid = add(main, h('<div class="grid"></div>'));
    items.forEach(function (i) { add(grid, card(i)); });
    if (!items.length) grid.innerHTML = '<p class="muted">' + T('Nic tu jeszcze nie ma') + '</p>';
    restoreFocus(state);
  });
};

Screens.search = function (el, params, state) {
  var main = shell(el, 'search');
  main.innerHTML = '<header data-top><h1>' + T('Szukaj') + '</h1><input class="f search" data-first placeholder="' + T('Tytuł filmu, bajki lub serialu') + '"></header><div class="grid"></div>';
  var input = main.querySelector('input'), grid = main.querySelector('.grid');
  function run() {
    var term = input.value.trim();
    state.term = term;
    if (!term) { grid.innerHTML = ''; return; }
    App.api.search(term).then(function (items) {
      if (state.term !== term || !document.body.contains(grid)) return;
      grid.innerHTML = items.length ? '' : '<p class="muted">' + T('Nic nie znaleziono') + '</p>';
      items.forEach(function (i) { add(grid, card(i)); });
      restoreFocus(state);
    }).catch(function (e) { failed(grid, e); });
  }
  input.submit = run;
  if (state.term) { input.value = state.term; run(); }
};

// ---------- karta filmu i serialu ----------
Screens.detail = function (el, params, state) {
  var api = App.api;
  var main = add(el, h('<main class="scroll detail"></main>'));
  var data = api.item(params.id).then(function (item) {
    // Odcinek otwieramy na karcie jego serialu.
    var seriesId = item.Type === 'Series' ? item.Id : item.Type === 'Episode' ? item.SeriesId : null;
    if (!seriesId) return { item: item };
    return Promise.all([item.Type === 'Series' ? item : api.item(seriesId), api.seasons(seriesId), api.nextEpisode(seriesId)]).then(function (r) {
      return { item: r[0], seasons: r[1], next: item.Type === 'Episode' ? item : r[2] };
    });
  });
  load(main, data, function (d) {
    var item = d.item, series = !!d.seasons;
    var facts = [item.ProductionYear, series ? T('Sezony: {0}', d.seasons.length) : item.RunTimeTicks ? Lib.formatDuration(item.RunTimeTicks) : null]
      .concat((item.Genres || []).slice(0, 2)).filter(Boolean);
    var age = Lib.ageLabel(item.OfficialRating);
    var logo = api.logo(item);
    var head = add(main, h('<div class="hero" data-top><img class="bg" src="' + esc(api.backdrop(item) || '') + '" alt=""><div class="fade"></div><div class="info">' +
      '<b class="kind">' + (series ? T('SERIAL') : T('FILM')) + '</b>' +
      (logo ? '<img class="title-logo" src="' + esc(logo) + '" alt="">' : '<h1>' + esc(item.Name) + '</h1>') +
      '<p>' + esc(facts.join('  •  ')) + (age ? ' <span class="badge">' + esc(age) + '</span>' : '') +
      (item.CommunityRating ? ' <span class="badge">' + ICONS.star + ' ' + item.CommunityRating.toFixed(1) + '</span>' : '') + '</p>' +
      '<p class="overview">' + esc(item.Overview || '') + '</p><div class="actions"></div></div></div>'));
    var actions = head.querySelector('.actions');
    var target = series ? d.next : item;
    var position = target && target.UserData ? target.UserData.PlaybackPositionTicks : 0;
    if (!series || target) {
      var playIt = add(actions, btn('', function () { open('player', { id: target.Id }); }, 'primary', true));
      label(playIt, 'play', position ? T('Wznów od {0}', Lib.formatTime(position / Lib.TICKS)) : T('Oglądaj teraz')).setAttribute('data-key', 'play');
      if (position) label(add(actions, btn('', function () { open('player', { id: target.Id, fromStart: true }); })), 'restart', T('Od początku'));
    }
    var favorite = !!(item.UserData && item.UserData.IsFavorite);
    var favText = function () { fav.innerHTML = favorite ? ICONS.check + '<span>' + T('Na mojej liście') + '</span>' : '<span>' + T('+ Moja lista') + '</span>'; };
    var fav = add(actions, btn('', function () {
      favorite = !favorite;
      favText();
      api.setFavorite(item.Id, favorite).catch(function () { favorite = !favorite; favText(); });
    }));
    favText();
    fav.setAttribute('data-key', 'fav');

    if (series && d.seasons.length) {
      var picker = add(main, h('<div class="actions seasons"></div>'));
      var list = add(main, h('<div class="episodes"></div>'));
      var show = function (season) {
        state.season = season.Id;
        [].forEach.call(picker.children, function (b) { b.classList.toggle('primary', b.getAttribute('data-key') === 'season-' + season.Id); });
        list.innerHTML = '';
        api.episodes(item.Id, season.Id).then(function (episodes) {
          if (state.season !== season.Id || !document.body.contains(list)) return;
          list.innerHTML = '';
          episodes.forEach(function (e) {
            var seen = e.UserData && e.UserData.Played;
            var thumb = api.poster(e, 500);
            add(list, on(h('<button class="f episode' + (target && target.Id === e.Id ? ' current' : '') + '" data-key="' + e.Id + '">' +
              (thumb ? '<img src="' + esc(thumb) + '" alt="">' : '<i></i>') + '<div><h3>' + (e.IndexNumber || '') + '. ' + esc(e.Name) + (seen ? ' ' + ICONS.check : '') + '</h3>' +
              '<p class="muted">' + (e.RunTimeTicks ? Lib.formatDuration(e.RunTimeTicks) : '') + '</p><p>' + esc(e.Overview || '') + '</p></div></button>'), function () {
              open('player', { id: e.Id });
            }));
          });
          restoreFocus(state);
        }).catch(function (e) { failed(list, e); });
      };
      d.seasons.forEach(function (s) {
        add(picker, btn(s.Name, function () { show(s); })).setAttribute('data-key', 'season-' + s.Id);
      });
      var wanted = state.season || (target && target.SeasonId);
      show(d.seasons.filter(function (s) { return s.Id === wanted; })[0] || d.seasons[0]);
    }
    var people = (item.People || []).filter(function (p) { return p.Type === 'Actor'; }).slice(0, 8);
    if (people.length) add(main, h('<p class="cast muted">' + esc(T('Obsada: {0}', people.map(function (p) { return p.Name; }).join(', '))) + '</p>'));
    api.similar(item.Id).then(function (items) { if (document.body.contains(main)) row(main, T('Podobne'), items, false, 'similar-'); }).catch(function () {});
    restoreFocus(state);
  });
};

// ---------- ustawienia ----------
Screens.settings = function (el) {
  var main = shell(el, 'settings');
  main.innerHTML = '<header data-top><h1>' + T('Ustawienia') + '</h1></header><div class="settings"></div>';
  var box = main.querySelector('.settings');
  var p = App.profile;
  function item(title, hint, fn) {
    var b = add(box, on(h('<button class="f option"><h3></h3><p class="muted"></p></button>'), function () { fn(); }));
    b.firstChild.textContent = title;
    b.lastChild.textContent = hint;
    return b;
  }
  item(T('Konto i profile'), T('{0}  •  przełącz, dodaj lub usuń profil', p.userName), function () { reset('profiles'); }).setAttribute('data-first', '');

  var stored = profiles().some(function (x) { return x.userId === p.userId && x.server === p.server; });
  if (stored) {
    var setPin = function (pin) {
      p = App.profile = Object.assign({}, p, { pin: pin });
      saveProfile(p);
      render();
    };
    var ask = function (title, then) {
      pinDialog(title, function (pin, close) {
        if (p.pin !== Lib.pinHash(p.userId, pin)) return false;
        close();
        then();
      });
    };
    var fresh = function () {
      pinDialog(T('Nowy PIN (4 cyfry)'), function (first, close) {
        close();
        pinDialog(T('Powtórz nowy PIN'), function (second, closeAgain) {
          if (first !== second) return false;
          closeAgain();
          setPin(Lib.pinHash(p.userId, first));
        });
      });
    };
    item(p.pin ? T('Zmień PIN') : T('Ustaw PIN profilu'), p.pin ? T('Włączony') : T('Dla dziecka załóż w Jellyfin osobnego użytkownika tylko z bajkami, a swój profil zabezpiecz PIN-em'), function () {
      if (p.pin) ask(T('Obecny PIN'), fresh); else fresh();
    });
    if (p.pin) item(T('Usuń PIN'), '', function () { ask(T('Obecny PIN'), function () { setPin(null); }); });
  }
  var s = settings();
  function choice(title, key, options) {
    var index = function () { return Math.max(0, options.findIndex(function (o) { return o[0] === s[key]; })); };
    var b = item(title, options[index()][1], function () {
      s[key] = options[(index() + 1) % options.length][0];
      store.set('settings', s);
      b.lastChild.textContent = options[index()][1];
    });
  }
  var system = WEB ? T('Jak w przeglądarce') : T('Jak w telewizorze');
  var language = item(T('Język aplikacji'), { '': system, pl: 'Polski', en: 'English', de: 'Deutsch' }[s.language] || system, function () {
    var order = [''].concat(LANGUAGES);
    s.language = order[(order.indexOf(s.language) + 1) % order.length];
    store.set('settings', s);
    App.memory = {};
    render();
    Nav.focus(document.querySelector('#app [data-key="language"]'));
  });
  language.setAttribute('data-key', 'language');
  var spoken = [['pl', T('Polski')], ['en', T('Angielski')], ['de', T('Niemiecki')]];
  choice(T('Preferowany dźwięk'), 'audio', [['', T('Jak w pliku')]].concat(spoken));
  choice(T('Preferowane napisy'), 'subtitles', [['', T('Wyłączone')]].concat(spoken));
  choice(T('Następny odcinek'), 'autoplay', [[true, T('Włączaj automatycznie')], [false, T('Nie włączaj')]]);
  choice(T('Transkodowanie'), 'transcode', [['auto', T('Tylko gdy trzeba')], ['off', T('Nigdy')]]);
  choice(T('Zwiastun na banerze'), 'trailers', [['sound', T('Z dźwiękiem, po 10 s')], ['muted', T('Bez dźwięku, po 10 s')], ['off', T('Wyłączony')]]);
  if (!WEB) choice(T('Wygaszacz ekranu'), 'saver', [[true, T('Włączony, po 2 minutach')], [false, T('Wyłączony')]]);
  item(T('O aplikacji'), (WEB ? T('Kinora {0} w przeglądarce', window.APP_VERSION || '') : T('Kinora {0} dla telewizora', window.APP_VERSION || '') + ' ' + tvName()) + '  •  GPL-3.0  •  github.com/gekomod/kinora', function () {});
};

;
// Zwiastun na banerze: włącza się, gdy fokus zostaje na jednej pozycji przez 10 s.
// YouTube nie działa w stronie otwartej z pliku (błąd 153), więc jego odtwarzacz siedzi na stronie https.
var TRAILER_PAGE = 'https://gekomod.github.io/kinora/trailer.html';

var youtubeCache = {};
function searchYoutube(item) {
  if (youtubeCache[item.Id] !== undefined) return Promise.resolve(youtubeCache[item.Id]);
  var code = lang(), region = { pl: 'PL', en: 'US', de: 'DE' }[code];
  var query = item.Name + ' ' + (item.ProductionYear || '') + (code === 'pl' ? ' zwiastun' : ' trailer');
  var titles = [item.Name, item.OriginalTitle];
  var text = function (r) { return r.ok ? r.text() : ''; };
  // Najpierw API strony (bez ekranu zgody na ciasteczka), potem zwykłe wyniki. Żadne nie jest oficjalne.
  return fetch('https://www.youtube.com/youtubei/v1/search?prettyPrint=false', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ context: { client: { clientName: 'WEB', clientVersion: '2.20250101.00.00', hl: code, gl: region } }, query: query })
  }).then(text).catch(function () { return ''; }).then(function (page) {
    var id = Lib.pickTrailer(page, titles);
    if (id) return id;
    return fetch('https://www.youtube.com/results?search_query=' + encodeURIComponent(query)).then(text)
      .then(function (html) { return Lib.pickTrailer(html, titles); });
  }).then(function (id) { youtubeCache[item.Id] = id; return id; }, function () { return null; });
}

// Kolejność: plik zwiastuna na serwerze, link z metadanych, wyszukiwanie (tylko Samsung).
function findTrailer(api, item) {
  return api.items0('Items/' + item.Id + '/LocalTrailers').catch(function () { return []; }).then(function (local) {
    if (local && local.length) {
      var source = local[0].MediaSources && local[0].MediaSources[0];
      return { file: api.streamUrl(local[0].Id, source ? source.Id : local[0].Id) };
    }
    var linked = (item.RemoteTrailers || []).map(function (t) { return Lib.youtubeId(t.Url); }).filter(Boolean)[0];
    if (linked) return { youtube: linked };
    if (window.PalmSystem || WEB) return null; // LG i przeglądarka: bez wyszukiwania, bo YouTube nie ma do niego oficjalnego API
    return searchYoutube(item).then(function (id) { return id ? { youtube: id } : null; });
  });
}

var HeroTrailer = {
  item: null, box: null, node: null, timer: null, watchdog: null,
  // Wywoływane przy każdej zmianie fokusu.
  update: function (focused) {
    var box = focused && focused.closest('.hero');
    var item = box && box.trailerItem;
    if (!item || settings().trailers === 'off') { HeroTrailer.stop(); return; }
    if (HeroTrailer.item === item && HeroTrailer.box === box) return;
    HeroTrailer.stop();
    HeroTrailer.item = item;
    HeroTrailer.box = box;
    HeroTrailer.timer = setTimeout(function () {
      findTrailer(App.api, item).then(function (trailer) {
        if (trailer && HeroTrailer.item === item && document.body.contains(box)) HeroTrailer.play(box, trailer);
      });
    }, window.TRAILER_DELAY || 10000);
  },
  play: function (box, trailer) {
    var muted = settings().trailers === 'muted';
    var node;
    if (trailer.file) {
      node = document.createElement('video');
      node.muted = muted;
      node.addEventListener('playing', function () { node.classList.add('on'); clearTimeout(HeroTrailer.watchdog); });
      node.addEventListener('ended', HeroTrailer.remove);
      node.addEventListener('error', HeroTrailer.remove);
      node.src = trailer.file;
    } else {
      node = document.createElement('iframe');
      node.setAttribute('allow', 'autoplay; encrypted-media');
      node.setAttribute('tabindex', '-1');
      node.src = (window.TRAILER_PAGE_TEST || TRAILER_PAGE) + '#v=' + trailer.youtube + (muted ? '&muted=1' : '') + '&l=' + lang();
    }
    node.className = 'trailer';
    box.insertBefore(node, box.querySelector('.fade'));
    HeroTrailer.node = node;
    if (trailer.file) quietPlay(node);
    // Nic nie gra po 15 s: zostaje sam obrazek.
    HeroTrailer.watchdog = setTimeout(HeroTrailer.remove, 15000);
  },
  remove: function () {
    clearTimeout(HeroTrailer.watchdog);
    var node = HeroTrailer.node;
    HeroTrailer.node = null;
    if (!node) return;
    if (node.tagName === 'VIDEO') { node.pause(); node.removeAttribute('src'); node.load(); }
    node.remove();
  },
  stop: function () {
    clearTimeout(HeroTrailer.timer);
    HeroTrailer.remove();
    HeroTrailer.item = HeroTrailer.box = null;
  }
};

window.addEventListener('message', function (e) {
  var node = HeroTrailer.node;
  if (!node || node.tagName !== 'IFRAME' || e.source !== node.contentWindow) return;
  if (e.data === 'kinora:playing') { node.classList.add('on'); clearTimeout(HeroTrailer.watchdog); }
  if (e.data === 'kinora:ended' || e.data === 'kinora:error') HeroTrailer.remove();
});

;
// Menu napisów w odtwarzaczu: wybór ścieżki i szukanie nowych przez serwer.
// options: { itemId, sourceId, streams, selected, pick(i), added(stream), closed() }
function openSubtitles(options) {
  var modal = document.getElementById('modal');
  var before = Nav.current;
  // run: odpowiedź na poprzednie pytanie nie może nadpisać nowszego ekranu.
  var run = 0, open = true, downloading = false;
  var spoken = [['pl', T('Polski')], ['en', T('Angielski')], ['de', T('Niemiecki')]];
  var preferred = settings().subtitles || lang();

  function close() {
    if (!open) return;
    open = false;
    modal.innerHTML = '';
    Modal.close = null;
    if (before && document.body.contains(before)) Nav.focus(before); else Nav.first();
    options.closed();
  }
  function dialog(title) {
    modal.innerHTML = '<div class="shade"><div class="dialog wide"><h2>' + esc(title) + '</h2><div class="actions"></div><div class="scroll list"></div></div></div>';
    return modal.querySelector('.list');
  }
  function option(list, title, details, fn, first) {
    return add(list, on(h('<button class="f option"' + (first ? ' data-first' : '') + '><b>' + esc(title) + '</b>' + (details ? '<p class="muted">' + esc(details) + '</p>' : '') + '</button>'), fn));
  }

  function tracks() {
    run++;
    var list = dialog(T('Napisy'));
    [-1].concat(options.streams.map(function (_, i) { return i; })).forEach(function (i) {
      var s = options.streams[i], on = i === options.selected;
      var row = option(list, s ? s.DisplayTitle || s.Language || String(i + 1) : T('Wyłączone'), '', function () { close(); options.pick(i); }, on);
      if (on) row.insertAdjacentHTML('afterbegin', ICONS.check);
    });
    option(list, T('Szukaj napisów…'), '', function () { search(preferred); }).insertAdjacentHTML('afterbegin', ICONS.search);
    Modal.close = close;
    Nav.first();
  }

  function message(list, text) { list.innerHTML = '<p class="note">' + esc(text) + '</p>'; }
  function failure(e) {
    return e && e.status === 403 ? T('Ten użytkownik nie może pobierać napisów. Administrator włączy to w Jellyfin, w ustawieniach użytkownika.') : T('Nie można połączyć z serwerem');
  }

  function search(language) {
    var mine = ++run;
    var list = dialog(T('Szukaj napisów…'));
    spoken.forEach(function (l) {
      add(modal.querySelector('.actions'), btn(l[1], function () { if (!downloading) search(l[0]); }, l[0] === language ? 'primary' : '', l[0] === language));
    });
    message(list, T('Szukanie…'));
    Modal.close = tracks;
    Nav.first();
    App.api.findSubtitles(options.itemId, language).then(function (found) {
      if (!open || mine !== run) return;
      if (!found.length) { message(list, T('Nie znaleziono napisów. Jeśli tak jest zawsze, sprawdź w Jellyfin wtyczkę z napisami, np. OpenSubtitles.')); return; }
      list.innerHTML = '';
      found.forEach(function (s) {
        var details = [s.IsHashMatch ? T('pasują do pliku') : '', typeof s.DownloadCount === 'number' ? T('Pobrania: {0}', String(s.DownloadCount)) : ''].filter(Boolean).join('  •  ');
        option(list, s.Name, details, function () { download(s, list, mine); });
      });
    }).catch(function (e) { if (open && mine === run) message(list, failure(e)); });
  }

  // Zamknięcie okna nie przerywa pobierania: napisy włączą się, gdy będą gotowe.
  function download(subtitle, list, mine) {
    if (downloading) return;
    downloading = true;
    message(list, T('Pobieranie napisów…'));
    Nav.first();
    App.api.addSubtitle(options.itemId, options.sourceId, subtitle.Id).then(function (streams) {
      downloading = false;
      // Lista ścieżek jest już nieaktualna, więc menu zamykamy zawsze.
      if (streams) { close(); options.added(streams.all, streams.added); }
      else if (open && mine === run) message(list, T('Napisy się nie pojawiły. Serwer mógł ich nie pobrać, np. z powodu limitu OpenSubtitles.'));
    }).catch(function (e) { downloading = false; if (open && mine === run) message(list, failure(e)); });
  }

  tracks();
  return { close: close };
}

;
// Odtwarzacz: AVPlay na Samsungu, <video> na LG (i w testach w przeglądarce).
// Starsze Chromium nie zwraca z play() obietnicy.
function quietPlay(video) { var p = video.play(); if (p) p.catch(function () {}); }
function createEngine(url, events) {
  var av = window.webapis && window.webapis.avplay;
  if (!av) {
    var layer = document.getElementById('av'); // tylko w wersji dla Samsunga
    if (layer) layer.style.display = 'none';
    var v = WEB ? WEB.video() : document.createElement('video'), heard = [];
    var listen = function (name, fn) { v.addEventListener(name, fn); heard.push([name, fn]); };
    v.className = 'video';
    document.body.insertBefore(v, document.body.firstChild);
    return {
      start: function (at) {
        listen('loadedmetadata', function () {
          if (at > 0 && Math.abs(v.currentTime - at) > 1) v.currentTime = at;
          events.ready();
          if (WEB) WEB.play(v, events.blocked); else quietPlay(v);
        });
        listen('timeupdate', function () { events.time(v.currentTime); });
        listen('ended', events.ended);
        listen('waiting', function () { events.buffering(true); });
        listen('playing', function () { events.buffering(false); });
        listen('error', events.error);
        if (WEB) WEB.attach(v, url, at, events.error); else v.src = url;
      },
      duration: function () { return v.duration || 0; },
      play: function () { quietPlay(v); },
      pause: function () { v.pause(); },
      seek: function (t, done) { v.currentTime = t; done(); },
      // Przełączanie ścieżek w <video> zależy od modelu telewizora.
      canSelectAudio: function () { return !!v.audioTracks && v.audioTracks.length > 1; },
      audioTracks: function () { return Array.prototype.map.call(v.audioTracks || [], function (x, i) { return i; }); },
      setAudio: function (index) { for (var i = 0; v.audioTracks && i < v.audioTracks.length; i++) v.audioTracks[i].enabled = i === index; },
      suspend: function () { v.pause(); },
      restore: function () {},
      close: function () {
        heard.forEach(function (x) { v.removeEventListener(x[0], x[1]); });
        if (WEB) WEB.detach();
        v.removeAttribute('src'); v.load(); v.remove();
      }
    };
  }
  return {
    start: function (at) {
      try {
        av.open(url);
        av.setListener({
          oncurrentplaytime: function (ms) { events.time(ms / 1000); },
          onbufferingstart: function () { events.buffering(true); },
          onbufferingcomplete: function () { events.buffering(false); },
          onstreamcompleted: events.ended,
          onerror: events.error
        });
        av.setDisplayRect(0, 0, 1920, 1080);
        av.setDisplayMethod('PLAYER_DISPLAY_MODE_LETTER_BOX');
        av.prepareAsync(function () {
          var go = function () { try { av.play(); events.ready(); } catch (e) { events.error(); } };
          if (at > 0) av.seekTo(Math.floor(at * 1000), go, go); else go();
        }, events.error);
      } catch (e) { events.error(); }
    },
    duration: function () { try { return av.getDuration() / 1000; } catch (e) { return 0; } },
    play: function () { try { av.play(); } catch (e) { /* jeszcze się ładuje */ } },
    pause: function () { try { av.pause(); } catch (e) { /* jeszcze się ładuje */ } },
    seek: function (t, done) { try { av.seekTo(Math.floor(t * 1000), done, done); } catch (e) { done(); } },
    canSelectAudio: function () { return true; },
    audioTracks: function () {
      try { return av.getTotalTrackInfo().filter(function (x) { return x.type === 'AUDIO'; }).map(function (x) { return x.index; }); } catch (e) { return []; }
    },
    setAudio: function (index) { try { av.setSelectTrack('AUDIO', index); } catch (e) { /* TV nie obsługuje tej ścieżki */ } },
    suspend: function () { try { av.suspend(); } catch (e) { /* nic nie gra */ } },
    restore: function () { try { av.restore(); av.pause(); } catch (e) { /* nic nie gra */ } },
    close: function () { try { av.stop(); av.close(); } catch (e) { /* już zamknięty */ } }
  };
}

var LANGS = { pl: ['pol', 'pl'], en: ['eng', 'en'], de: ['ger', 'deu', 'de'] };
var TEXT_SUBS = ['subrip', 'srt', 'ass', 'ssa', 'vtt', 'webvtt', 'mov_text', 'text'];
var Player = null;

Screens.player = function (el, params) {
  var api = App.api;
  el.className = 'screen player';
  el.innerHTML = '<div class="subs"></div><div class="spinner"></div><div class="osd-top hidden"></div><div class="osd hidden"><h2></h2><div class="bar f"><span class="now"></span><div class="track"><s></s><b class="tip hidden"></b></div><span class="total"></span></div><div class="actions"></div></div>';
  var osd = el.querySelector('.osd'), top = el.querySelector('.osd-top'), subs = el.querySelector('.subs'), spinner = el.querySelector('.spinner');
  var engine = null, item = null, sourceId = null, container = null, position = 0, paused = false, ready = false, closed = false;
  var cues = [], audio = 0, subtitle = -1, audioStreams = [], subStreams = [], hideTimer = null, reportTimer = null;
  var pending = null, seekTimer = null, dragging = false, steps = 0, stepAt = 0, stepDir = 0;
  // 0: oryginalny plik, 1: serwer przerabia dźwięk, 2: serwer przerabia całość.
  var level = 0, jerky = false, picture = null, session = null, run = 0, menu = null;

  function report(kind) {
    if (ready) api.report(kind, item.Id, sourceId, position, paused, session).catch(function () {});
  }
  function draw() {
    var duration = engine ? engine.duration() : 0;
    var shown = pending !== null ? pending : position;
    osd.querySelector('.now').textContent = Lib.formatTime(shown);
    osd.querySelector('.total').textContent = Lib.formatTime(duration);
    osd.querySelector('s').style.width = (duration ? Math.min(100, shown * 100 / duration) : 0) + '%';
  }
  function showOsd() {
    osd.classList.remove('hidden');
    el.classList.add('controls');
    top.classList.remove('hidden');
    draw();
    clearTimeout(hideTimer);
    if (!paused && !dragging) hideTimer = setTimeout(hideOsd, 5000);
  }
  function hideOsd() {
    osd.classList.add('hidden');
    el.classList.remove('controls');
    top.classList.add('hidden');
    Nav.focus(null);
  }
  // Logo filmu lub serialu w lewym górnym rogu; bez logo na serwerze zostaje tytuł.
  function showLogo(it) {
    var id = it.ImageTags && it.ImageTags.Logo ? it.Id : it.ParentLogoItemId;
    var title = h('<h1></h1>');
    title.textContent = it.SeriesName || it.Name;
    if (!id) { top.appendChild(title); return; }
    var img = h('<img alt="">');
    img.onerror = function () { if (top.contains(img)) top.replaceChild(title, img); };
    img.src = api.image(id, 'Logo', 600);
    top.appendChild(img);
  }
  function setPaused(value) {
    if (!ready) return;
    paused = value;
    if (paused) engine.pause(); else engine.play();
    label(playButton, paused ? 'play' : 'pause', paused ? T('Odtwarzaj') : T('Pauza'));
    report('progress');
    showOsd();
  }
  // Czas nad paskiem w miejscu, do którego przewijamy.
  function showTip(at) {
    var tip = osd.querySelector('.tip'), duration = engine ? engine.duration() : 0;
    tip.classList.toggle('hidden', at === null);
    if (at === null) return;
    tip.textContent = Lib.formatTime(at);
    tip.style.left = (duration ? Math.min(100, at * 100 / duration) : 0) + '%';
  }
  // Pilot na pasku: krok 10 s, a przy szybkim naciskaniu lub przytrzymaniu coraz większy.
  function scrub(dir) {
    if (!ready) return;
    var now = Date.now();
    steps = dir === stepDir && now - stepAt < 400 ? steps + 1 : 1;
    stepAt = now;
    stepDir = dir;
    seekBy(dir * (steps <= 8 ? 10 : steps <= 20 ? 30 : Math.max(60, Math.round((engine.duration() || 0) / 60))), 800);
    showTip(pending);
  }
  // Kolejne naciśnięcia zbieramy w jedno przewinięcie.
  function seekBy(delta, wait) {
    if (!ready) return;
    var duration = engine.duration() || Infinity;
    pending = Math.max(0, Math.min(duration - 1, (pending !== null ? pending : position) + delta));
    showOsd();
    clearTimeout(seekTimer);
    seekTimer = setTimeout(commitSeek, wait || 400);
  }
  function commitSeek() {
    var target = pending;
    clearTimeout(seekTimer);
    showTip(null);
    if (target === null || !ready) return;
    engine.seek(target, function () { position = target; if (pending === target) pending = null; draw(); report('progress'); });
  }
  // Czas pod kursorem na pasku.
  function timeAt(clientX) {
    var r = osd.querySelector('.track').getBoundingClientRect();
    var duration = engine.duration() || 0;
    return Math.max(0, Math.min(duration - 1, (clientX - r.left) / r.width * duration));
  }
  function pointer(type, e) {
    if (el.querySelector('.center')) return;
    var onBar = !!e.target.closest('.bar');
    if (type === 'down' && onBar && ready) {
      dragging = true;
      clearTimeout(seekTimer);
      pending = timeAt(e.clientX);
      showOsd();
    } else if (type === 'move') {
      if (dragging) pending = timeAt(e.clientX);
      showOsd();
      showTip(ready && (onBar || dragging) ? timeAt(e.clientX) : null);
    } else if (type === 'up' && dragging) {
      dragging = false;
      pending = timeAt(e.clientX);
      commitSeek();
      showOsd();
    } else if (type === 'click' && !e.target.closest('.osd, .osd-top, .web-back')) {
      // Palcem: dotknięcie pokazuje i chowa sterowanie.
      if (WEB && WEB.touched()) { if (osd.classList.contains('hidden')) showOsd(); else hideOsd(); }
      else setPaused(!paused);
    }
  }
  function trackName(list, i, off) {
    return i < 0 || !list[i] ? off : (list[i].DisplayTitle || list[i].Language || String(i + 1));
  }
  function pickSubtitle(i) {
    subtitle = i;
    cues = [];
    subs.textContent = '';
    subButton.textContent = T('Napisy: {0}', trackName(subStreams, i, T('wyłączone')));
    if (i < 0) return;
    fetch(api.subtitleUrl(item.Id, sourceId, subStreams[i].Index)).then(function (r) { return r.ok ? r.text() : ''; }).then(function (text) {
      if (subtitle === i) cues = Lib.parseVtt(text);
    }).catch(function () {});
  }
  function textSubtitles(streams) {
    return streams.filter(function (s) { return s.Type === 'Subtitle' && TEXT_SUBS.indexOf(String(s.Codec).toLowerCase()) >= 0; });
  }
  function openMenu() {
    if (!item || !sourceId || menu) return;
    menu = openSubtitles({
      itemId: item.Id, sourceId: sourceId, streams: subStreams, selected: subtitle,
      pick: pickSubtitle,
      added: function (all, added) {
        if (closed) return;
        subStreams = textSubtitles(all);
        pickSubtitle(subStreams.indexOf(added));
      },
      closed: function () { menu = null; if (!closed) showOsd(); }
    });
  }
  function supported(i) {
    if (WEB) return !audioStreams[i] || WEB.hears(audioStreams[i].Codec);
    return !audioStreams[i] || !Lib.needsAudioTranscode(audioStreams[i].Codec, !!window.PalmSystem, container);
  }
  // Poziom, na którym serwer zmienia sam dźwięk. Przeglądarka dostaje tak tylko H.264, resztę serwer przerabia w całości.
  function audioLevel() { return WEB && !WEB.copies(picture) ? 2 : 1; }
  function canTranscode() { return settings().transcode !== 'off'; }
  // Od czego zacząć: 0 oryginał, 1 dźwięk z serwera, 2 obraz i dźwięk z serwera.
  function firstLevel() { return !canTranscode() ? 0 : jerky ? 2 : supported(audio) && !(WEB && !WEB.sees(picture, container)) ? 0 : audioLevel(); }
  // Serwer nie przygotował filmu, który tylko by się zacinał: lepszy taki obraz niż żaden.
  function original() {
    if (!jerky || level !== 2) return false;
    jerky = false;
    start(firstLevel());
    return true;
  }
  function chooseAudio(i) {
    audio = i;
    var needed = level === 2 ? 2 : canTranscode() && (!supported(i) || (i > 0 && !engine.canSelectAudio()) || (WEB && !WEB.sees(picture, container))) ? audioLevel() : 0;
    // Zmiana ścieżki w strumieniu z serwera wymaga nowego strumienia.
    if (needed || level || !engine) { report('stop'); start(needed); } else pickAudio(i);
  }
  function pickAudio(i) {
    audio = i;
    var tracks = engine.audioTracks();
    if (tracks[i] !== undefined) engine.setAudio(tracks[i]);
    audioButton.textContent = T('Dźwięk: {0}', trackName(audioStreams, i, '—'));
  }
  function preferred(streams, language) {
    var codes = LANGS[language] || [];
    return streams.findIndex(function (s) { return codes.indexOf(String(s.Language).toLowerCase()) >= 0; });
  }
  function fail() {
    if (closed || el.querySelector('.center')) return;
    if (menu) menu.close();
    spinner.remove();
    var why = canTranscode() ? T('Serwer też nie przygotował pliku. Sprawdź w Jellyfin, czy ten użytkownik może transkodować.') : T('Transkodowanie jest wyłączone w Ustawieniach.');
    var box = add(el, h('<div class="center"><p>' + (WEB ? T('Przeglądarka nie potrafi odtworzyć tego pliku.') : T('Telewizor nie potrafi odtworzyć tego pliku.')) + '<br>' + why + '</p></div>'));
    add(box, btn(T('Wstecz'), back, 'primary', true));
    Nav.first();
  }
  function finished() {
    var next = settings().autoplay && item.Type === 'Episode' && item.SeriesId && item.SeasonId ?
      api.episodes(item.SeriesId, item.SeasonId).then(function (list) {
        var i = list.findIndex(function (e) { return e.Id === item.Id; });
        return i >= 0 ? list[i + 1] : null;
      }).catch(function () { return null; }) : Promise.resolve(null);
    next.then(function (n) {
      if (closed) return;
      if (n) { close(); App.stack[App.stack.length - 1] = { name: 'player', params: { id: n.Id, fromStart: true } }; render(); }
      else back();
    });
  }
  function stopServer() {
    if (session) api.stopTranscode(session).catch(function () {});
    session = null;
  }
  function close() {
    if (closed) return;
    report('stop');
    stopServer();
    closed = true;
    if (menu) menu.close();
    clearTimeout(hideTimer); clearTimeout(seekTimer); clearInterval(reportTimer);
    if (engine) engine.close();
    document.body.classList.remove('playing');
    App.memory.home = null;
    Player = null;
  }

  var actions = el.querySelector('.actions');
  var playButton = add(actions, btn('', function () { setPaused(!paused); }, 'primary', true));
  label(playButton, 'pause', T('Pauza'));
  add(actions, btn('−10 s', function () { seekBy(-10); }));
  add(actions, btn('+30 s', function () { seekBy(30); }));
  var audioButton = add(actions, btn(T('Dźwięk'), function () { if (audioStreams.length) chooseAudio((audio + 1) % audioStreams.length); showOsd(); }));
  var subButton = add(actions, btn(T('Napisy: {0}', T('wyłączone')), openMenu));

  if (WEB && WEB.canFull()) add(actions, btn(T('Pełny ekran'), WEB.full));

  var bar = osd.querySelector('.bar');
  // Klawisze, gdy zaznaczony jest pasek; true, gdy klawisz został obsłużony.
  function barKey(code) {
    if (code === KEYS.LEFT) scrub(-1);
    else if (code === KEYS.RIGHT) scrub(1);
    else if (code === KEYS.OK) { if (pending !== null) { commitSeek(); showOsd(); } else setPaused(!paused); }
    else if (code === KEYS.DOWN) { showOsd(); Nav.focus(playButton); }
    else if ((code === KEYS.BACK || code === KEYS.ESC) && pending !== null) { clearTimeout(seekTimer); pending = null; showTip(null); showOsd(); }
    else return false;
    return true;
  }

  Player = {
    close: close,
    pointer: pointer,
    // Buforowanie też liczy się jako odtwarzanie; ekran z błędem już nie.
    playing: function () { return !paused && !el.querySelector('.center'); },
    wheel: function (dir) { if (!el.querySelector('.center')) seekBy(dir * 10); },
    suspend: function () { if (engine && ready) { report('progress'); engine.suspend(); } },
    restore: function () { if (engine && ready) { engine.restore(); paused = true; label(playButton, 'play', T('Odtwarzaj')); showOsd(); } },
    // Zwraca true, gdy klawisz został obsłużony.
    key: function (code) {
      if (el.querySelector('.center')) return false;
      var hiddenNow = osd.classList.contains('hidden');
      if (code === KEYS.PLAY_PAUSE) setPaused(!paused);
      else if (code === KEYS.PLAY) setPaused(false);
      else if (code === KEYS.PAUSE) setPaused(true);
      else if (code === KEYS.STOP) back();
      else if (code === KEYS.FF) seekBy(30);
      else if (code === KEYS.RW) seekBy(-10);
      else if (!hiddenNow && Nav.current === bar && barKey(code)) return true;
      else if (code === KEYS.BACK || code === KEYS.ESC) { if (hiddenNow || paused) return false; hideOsd(); }
      else if (hiddenNow && (code === KEYS.LEFT || code === KEYS.RIGHT)) { showOsd(); Nav.focus(bar); scrub(code === KEYS.LEFT ? -1 : 1); }
      else if (hiddenNow && code === KEYS.UP) { showOsd(); Nav.focus(bar); }
      else if (hiddenNow && code === KEYS.OK) { setPaused(!paused); Nav.focus(playButton); }
      else if (hiddenNow) { showOsd(); Nav.focus(playButton); }
      else { showOsd(); return false; }
      return true;
    }
  };

  function heading() {
    var name = item.Type === 'Episode' ? item.SeriesName + ' · S' + item.ParentIndexNumber + ':' + T('O') + item.IndexNumber + ' ' + item.Name : item.Name;
    osd.querySelector('h2').textContent = name + (level ? ' · ' + T('Transkodowanie') : '');
  }
  // Uruchamia (lub uruchamia od nowa) odtwarzanie od bieżącego miejsca.
  function start(wanted) {
    var mine = ++run;
    level = wanted;
    ready = false;
    pending = null;
    showTip(null);
    dragging = false;
    clearTimeout(seekTimer);
    clearInterval(reportTimer);
    if (engine) engine.close();
    engine = null;
    stopServer();
    spinner.style.display = '';
    heading();
    var stream = level ? api.transcode(item.Id, sourceId, audioStreams[audio] ? audioStreams[audio].Index : undefined, level === 1) :
      Promise.resolve({ url: api.streamUrl(item.Id, sourceId), session: null });
    stream.then(function (to) {
      if (closed || mine !== run) return;
      session = to.session;
      engine = createEngine(to.url, {
        ready: function () {
          if (closed || mine !== run || ready) return;
          // Wybrana ścieżka, której <video> nie potrafi włączyć: poda ją serwer.
          if (!level && audio > 0 && !engine.canSelectAudio()) {
            if (canTranscode()) { start(audioLevel()); return; }
            audio = 0;
          }
          ready = true;
          spinner.style.display = 'none';
          // W strumieniu z serwera jest już tylko wybrana ścieżka.
          if (!level && audio > 0) pickAudio(audio); else audioButton.textContent = T('Dźwięk: {0}', trackName(audioStreams, audio, '—'));
          paused = false;
          label(playButton, 'pause', T('Pauza'));
          report('start');
          reportTimer = setInterval(function () { report('progress'); }, 10000);
          showOsd();
          Nav.focus(playButton);
        },
        time: function (t) {
          if (mine !== run) return;
          position = t;
          var cue = cues.filter(function (c) { return t >= c.start && t <= c.end; });
          var text = cue.map(function (c) { return c.text; }).join('\n');
          if (subs.textContent !== text) subs.textContent = text;
          if (!osd.classList.contains('hidden')) draw();
        },
        // Przeglądarka nie pozwoliła włączyć filmu bez dotknięcia: czekamy na „Odtwarzaj”.
        blocked: function () {
          if (closed || mine !== run) return;
          paused = true;
          label(playButton, 'play', T('Odtwarzaj'));
          showOsd();
        },
        buffering: function (on) { if (mine === run) spinner.style.display = on ? '' : 'none'; },
        ended: function () { if (mine === run) finished(); },
        error: function () { if (mine === run) broken(); }
      });
      engine.start(position);
    }).catch(function () { if (mine === run && !original()) fail(); });
  }
  function broken() {
    if (closed || original()) return;
    // Telewizor nie dał rady: prosimy serwer o całość w H.264.
    if (level < 2 && canTranscode()) start(2); else { run++; fail(); }
  }

  api.item(params.id).then(function (it) {
    if (closed) return;
    item = it;
    var source = (it.MediaSources || [])[0];
    if (!source) { fail(); return; }
    sourceId = source.Id;
    container = source.Container;
    var streams = source.MediaStreams || [];
    audioStreams = streams.filter(function (s) { return s.Type === 'Audio'; });
    subStreams = textSubtitles(streams);
    showLogo(it);
    position = params.fromStart || !it.UserData ? 0 : (it.UserData.PlaybackPositionTicks || 0) / Lib.TICKS;
    document.body.classList.add('playing');
    var s = settings();
    audio = Math.max(0, preferred(audioStreams, s.audio));
    // Gdy wybrana ścieżka nie zagra, a w tym samym języku jest inna, bierzemy tę inną.
    if (!supported(audio)) {
      var other = audioStreams.findIndex(function (x, i) { return supported(i) && x.Language === audioStreams[audio].Language; });
      if (other >= 0) audio = other;
    }
    pickSubtitle(preferred(subStreams, s.subtitles));
    var video = streams.filter(function (s) { return s.Type === 'Video'; })[0];
    picture = video;
    jerky = Lib.needsVideoTranscode(video, !!window.PalmSystem);
    start(firstLevel());
  }).catch(function (e) { failed(el, e); });
};

;
(function () {
  var LOCK_AFTER = 5 * 60 * 1000;
  var leftAt = 0;
  try {
    ['MediaPlayPause', 'MediaPlay', 'MediaPause', 'MediaStop', 'MediaFastForward', 'MediaRewind'].forEach(function (k) {
      window.tizen.tvinputdevice.registerKey(k);
    });
  } catch (e) { /* przeglądarka */ }

  function exit() {
    if (WEB) return;
    if (window.PalmSystem) {
      // LG webOS: od 6.0 telewizor pyta o wyjście, starszy pokazuje ekran główny. Tego wymaga LG Content Store.
      if (window.PalmSystem.platformBack) window.PalmSystem.platformBack(); else window.close();
      return;
    }
    try { window.tizen.application.getCurrentApplication().exit(); } catch (e) { /* przeglądarka */ }
  }
  // Każda zmiana ekranu zamyka odtwarzacz.
  var draw = window.render;
  window.render = function () { if (Player) Player.close(); HeroTrailer.stop(); Pointer.reset(); draw(); };
  Nav.changed = HeroTrailer.update;

  document.addEventListener('keydown', function (e) {
    // Na pilocie LG „Wstecz” ma inny kod niż na Samsungu.
    var code = e.keyCode === KEYS.LG_BACK ? KEYS.BACK : e.keyCode;
    if (WEB && WEB.key(e)) return;
    var current = Nav.current;
    var typing = current && current.tagName === 'INPUT' && document.activeElement === current;
    if (typing && code === KEYS.BACK && !keyboardOpen) { current.blur(); typing = false; }

    if (Modal.digit && code >= 48 && code <= 57) { Modal.digit(String(code - 48)); e.preventDefault(); return; }
    if (Modal.digit && code >= 96 && code <= 105) { Modal.digit(String(code - 96)); e.preventDefault(); return; }
    if (code === KEYS.IME_CANCEL) { if (current) current.blur(); return; }
    if (code === KEYS.IME_DONE || (code === KEYS.OK && typing)) {
      // „Gotowe” na klawiaturze ekranowej.
      current.blur();
      if (current.submit) current.submit();
      e.preventDefault();
      return;
    }
    if (typing && (code === KEYS.LEFT || code === KEYS.RIGHT || code === KEYS.BACKSPACE)) return;
    if (Pointer.swallow(code)) { e.preventDefault(); return; }
    if (Player && !Modal.close && Player.key(code)) { e.preventDefault(); return; }

    var dir = code === KEYS.LEFT ? 'left' : code === KEYS.RIGHT ? 'right' : code === KEYS.UP ? 'up' : code === KEYS.DOWN ? 'down' : null;
    if (dir) { Nav.move(dir); e.preventDefault(); return; }
    if (code === KEYS.OK) {
      e.preventDefault();
      Nav.ensure();
      if (Nav.current) {
        if (Nav.current.tagName === 'INPUT') Nav.current.focus(); else Nav.current.click();
      }
      return;
    }
    if (code === KEYS.BACK || code === KEYS.ESC) {
      e.preventDefault();
      if (Modal.close) Modal.close();
      else if (!back()) exit();
    }
  });

  // Po dłuższej przerwie profil z PIN-em wraca do ekranu wyboru.
  document.addEventListener('visibilitychange', function () {
    if (document.hidden) {
      HeroTrailer.stop();
      leftAt = Date.now();
      if (Player && !WEB) Player.suspend();
    } else if (!(WEB && Player) && App.profile && App.profile.pin && Date.now() - leftAt > LOCK_AFTER) {
      App.profile = App.api = null;
      reset('profiles');
    } else if (Player) {
      Player.restore();
    }
  });

  // Klawiatura ekranowa LG: dopóki jest otwarta, „Wstecz” zamyka tylko ją.
  var keyboardOpen = false;
  document.addEventListener('keyboardStateChange', function (e) { keyboardOpen = !!(e.detail && e.detail.visibility); });
  if (!WEB) Saver.start();
  Pointer.start(function () { return keyboardOpen; });

  if (WEB) WEB.start();
  else if (profiles().length) reset('profiles'); else reset('login', {});
})();
