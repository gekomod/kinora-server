// Przejście przez Kinorę w przeglądarce z udawanym serwerem: komputer i telefon.
// Użycie: node tests/web/run.js <film.mp4> [port]; ENGINE=webkit sprawdza silnik Safari, CHANNEL=chrome wybiera przeglądarkę.
// HLS=<katalog z main.m3u8> sprawdza też film przerobiony przez serwer; HLS_NATIVE=1 wymaga, by przeglądarka zagrała go sama.
const assert = require('node:assert');
const fs = require('fs');
const path = require('path');
const playwright = require('playwright');
const mock = require('./mock.js');

const dist = path.join(__dirname, '..', '..', 'wwwroot', 'app');
const engine = process.env.ENGINE || 'chromium', port = +(process.argv[3] || 8097), origin = 'http://127.0.0.1:' + port;
const TYPES = { '.js': 'text/javascript', '.css': 'text/css', '.png': 'image/png', '.html': 'text/html', '.webmanifest': 'application/manifest+json', '.ts': 'video/mp2t', '.m3u8': 'application/vnd.apple.mpegurl' };
const sizes = {
  komputer: { viewport: { width: 1440, height: 810 } },
  telefon: { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }
};

async function walk(browser, name, options) {
  const context = await browser.newContext({ ...options, locale: 'pl-PL' });
  const page = await context.newPage(), errors = [], phone = !!options.hasTouch;
  page.setDefaultTimeout(15000);
  page.on('pageerror', (e) => errors.push(e.message));
  const press = (s) => phone ? page.tap(s) : page.click(s);
  const fits = async (where) => assert.ok(await page.evaluate(() => { const m = document.querySelector('main') || document.body; return m.scrollWidth <= m.clientWidth + 1; }), where + ' wystaje w bok');
  const paused = () => page.evaluate(() => document.querySelector('video').paused);
  const hidden = () => page.evaluate(() => document.querySelector('.osd').classList.contains('hidden'));

  // Adres serwera jest znany: od razu nazwa i hasło, bez „Zmień serwer”.
  await page.goto(origin + '/app');
  await page.waitForSelector('input[type=password]');
  assert.ok(!(await page.textContent('#app')).includes('Zmień serwer'));
  await page.fill('input[type=text]', 'test');
  await page.fill('input[type=password]', 'test1234');
  await press('.btn.primary');
  await page.waitForSelector('.person');
  await press('.person');
  await page.waitForSelector('.hero');
  await fits('start');

  // „Wstecz” przeglądarki wraca o jeden ekran i nie wychodzi ze strony.
  await page.evaluate(() => open('detail', { id: 'm1' }));
  await page.waitForSelector('[data-key=play]');
  await fits('karta filmu');
  await page.goBack();
  await page.waitForSelector('[data-key=hero]');
  assert.strictEqual(await page.evaluate(() => App.stack.length), 1);

  await page.evaluate(() => open('detail', { id: 'm1' }));
  await press('[data-key=play]');
  await page.waitForFunction(() => { const v = document.querySelector('video'); return v && v.currentTime > 0.5 && !v.paused; }).catch(async (e) => {
    console.error('film nie gra:', await page.evaluate(() => {
      const v = document.querySelector('video'), t = document.createElement('video');
      return JSON.stringify({ src: v && v.currentSrc.replace(/ApiKey=[^&]*/i, ''), error: v && v.error && v.error.code + ' ' + v.error.message, ready: v && v.readyState, network: v && v.networkState, paused: v && v.paused, time: v && v.currentTime,
        h264: t.canPlayType('video/mp4; codecs="avc1.64001f"'), aac: t.canPlayType('audio/mp4; codecs="mp4a.40.2"'), ekran: (document.querySelector('.player') || document.body).innerText.slice(0, 200) });
    }), errors);
    throw e;
  });
  await page.evaluate(() => { document.querySelector('video').loop = true; });
  if (phone) {
    // Dotknięcie pokazuje i chowa sterowanie, filmu nie zatrzymuje.
    await page.waitForFunction(() => document.querySelector('.osd').classList.contains('hidden'));
    await page.touchscreen.tap(200, 250);
    assert.strictEqual(await hidden(), false);
    await page.waitForTimeout(400);
    await page.touchscreen.tap(200, 250);
    assert.strictEqual(await hidden(), true);
    assert.strictEqual(await paused(), false);
    await page.waitForTimeout(400);
    await page.touchscreen.tap(200, 250);
    const bar = await page.locator('.bar .track').boundingBox();
    await page.touchscreen.tap(bar.x + bar.width / 2, bar.y + bar.height / 2);
    await page.waitForFunction(() => { const v = document.querySelector('video'); return v.currentTime > v.duration * 0.4; });
  } else {
    await page.mouse.click(700, 250);
    assert.strictEqual(await paused(), true);
    await page.keyboard.press(' ');
    await page.waitForFunction(() => !document.querySelector('video').paused);
    // Esc przy widocznym sterowaniu wychodzi z filmu za pierwszym razem.
    await page.mouse.move(600, 260);
    assert.strictEqual(await hidden(), false);
    await page.keyboard.press('Escape');
    assert.strictEqual(await page.evaluate(() => document.querySelectorAll('.player').length), 0);
    await page.waitForSelector('[data-key=play]');
    await page.evaluate(() => open('player', { id: 'm1' }));
    await page.waitForSelector('.player');
  }
  await page.goBack();
  await page.waitForSelector('[data-key=play]');
  assert.strictEqual(await page.evaluate(() => document.querySelectorAll('video').length), 0);

  // Odmowa odtwarzania bez dotknięcia: film czeka na „Odtwarzaj”.
  await page.evaluate(() => {
    const real = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function () { HTMLMediaElement.prototype.play = real; return Promise.reject(new DOMException('', 'NotAllowedError')); };
    open('player', { id: 'm1' });
  });
  await page.waitForFunction(() => /Odtwarzaj/.test((document.querySelector('.osd .primary') || {}).textContent));
  await press('.osd .primary');
  await page.waitForFunction(() => !document.querySelector('video').paused);
  await page.goBack();

  // Dźwięk, którego przeglądarki nie grają, zawsze idzie przez serwer. Same milczą, bez błędu.
  assert.deepStrictEqual(await page.evaluate(() => [WEB.hears('aac'), WEB.hears('dts'), WEB.hears('truehd'), WEB.sees({ Codec: 'h264' }, 'mp4'), WEB.sees({ Codec: 'h264', BitDepth: 10 }, 'mp4'), WEB.sees({ Codec: 'mpeg4' }, 'avi'), WEB.copies({ Codec: 'h264', BitDepth: 8 }), WEB.copies({ Codec: 'hevc' })]),
    [true, false, false, true, false, false, true, false]);

  // Czołówka: przycisk jest tylko w jej trakcie i przenosi na jej koniec. Odcinek bez czołówki go nie ma.
  mock.trouble.intro = true;
  await page.evaluate(() => open('player', { id: 'e1', fromStart: true }));
  await page.waitForSelector('.skip:not(.hidden)');
  await page.waitForTimeout(300);
  assert.ok(await page.evaluate(() => { const a = document.querySelector('.skip').getBoundingClientRect(), b = document.querySelector('.osd .bar').getBoundingClientRect(); return a.left >= 0 && a.right <= innerWidth && a.bottom <= b.top; }), 'przycisk czołówki nie zasłania paska');
  if (process.env.SHOTS) await page.screenshot({ path: path.join(process.env.SHOTS, 'czolowka-' + name + '.png') });
  await press('.skip');
  await page.waitForFunction(() => { const v = document.querySelector('video'); return v.currentTime >= 20 && !v.paused && document.querySelector('.skip').classList.contains('hidden'); });
  await page.goBack();
  await page.evaluate(() => open('player', { id: 'e2', fromStart: true }));
  await page.waitForFunction(() => { const v = document.querySelector('video'); return v && v.currentTime > 2; });
  assert.ok(await page.evaluate(() => document.querySelector('.skip').classList.contains('hidden')));
  await page.goBack();
  mock.trouble.intro = false;

  // Karta następnego odcinka: mieści się na ekranie, „Anuluj” ją chowa, „Odtwórz teraz” włącza odcinek.
  mock.trouble.credits = [30, 59];
  for (const button of [1, 0]) {
    await page.evaluate(() => open('player', { id: 'e1', fromStart: true }));
    await page.waitForFunction(() => { const v = document.querySelector('video'); return v && v.currentTime > 0.5; });
    await page.evaluate(() => { document.querySelector('video').currentTime = 31; });
    await page.waitForSelector('.next:not(.hidden)');
    assert.ok(await page.evaluate(() => { const a = document.querySelector('.next').getBoundingClientRect(); return a.left >= 0 && a.top >= 0 && a.right <= innerWidth && a.bottom <= innerHeight; }), 'karta mieści się na ekranie');
    if (process.env.SHOTS && button) await page.screenshot({ path: path.join(process.env.SHOTS, 'nastepny-' + name + '.png') });
    await press('.next-buttons .btn:nth-child(' + (button + 1) + ')');
    if (button) await page.waitForSelector('.next', { state: 'hidden' });
    else await page.waitForFunction(() => { const t = document.querySelector('.osd h2'); return t && t.textContent.includes('Rośnie zagrożenie'); });
    await page.goBack();
  }
  mock.trouble.credits = null;

  // Film przerobiony przez serwer (HLS): Safari gra go samo, pozostałe przez hls.js. Start od środka, jak przy wznawianiu.
  if (process.env.HLS) {
    const how = await page.evaluate((url) => new Promise((done) => {
      const v = WEB.video(), native = !!v.canPlayType('application/vnd.apple.mpegurl');
      if (!native && !Hls.isSupported()) return done('brak HLS');
      const wait = setTimeout(() => done('HLS nie gra: ' + v.currentTime + ' ' + v.readyState), 12000);
      const over = (text) => { clearTimeout(wait); WEB.detach(); v.removeAttribute('src'); v.load(); v.remove(); done(text); };
      document.body.appendChild(v);
      v.addEventListener('loadedmetadata', () => { if (Math.abs(v.currentTime - 30) > 1) v.currentTime = 30; WEB.play(v, () => over('HLS zablokowany')); });
      v.addEventListener('timeupdate', () => { if (v.currentTime > 31 && v.videoWidth) over((v.src.startsWith('blob:') ? 'hls.js' : 'wbudowany') + ' OK'); });
      WEB.attach(v, url, 30, () => over('HLS błąd ' + (v.error && v.error.message)));
    }), origin + '/hls/main.m3u8?ApiKey=x');
    console.log('HLS:', how);
    assert.match(how, process.env.HLS_NATIVE ? /^wbudowany OK/ : /OK$|^brak HLS$/);
  }

  // Prośba o film spoza biblioteki, potem jej wycofanie z listy własnych próśb.
  mock.asks.length = 0;
  await page.evaluate(() => tab('search'));
  await page.fill('input.search', 'film');
  await page.evaluate(() => document.querySelector('input.search').submit());
  await page.waitForFunction(() => document.querySelector('[data-key=ask-m77] em') && document.querySelector('.grid [data-key=m0]'));
  await fits('prośby');
  if (process.env.SHOTS) await page.screenshot({ path: path.join(process.env.SHOTS, 'prosby-' + name + '.png') });
  await press('[data-key=ask-m77]');
  await press('.dialog .primary');
  await page.waitForFunction(() => /Czeka na zgodę/.test((document.querySelector('[data-key=ask-m77] em') || {}).textContent));
  await page.evaluate(() => { const i = document.querySelector('input.search'); i.value = ''; i.submit(); });
  await page.waitForFunction(() => /Twoje prośby/.test(document.querySelector('.asks').textContent) && !document.querySelector('.grid [data-key=m0]'));
  await press('[data-key=ask-m77]');
  await press('.dialog .primary');
  await page.waitForFunction(() => !document.querySelector('.asks').textContent);

  for (const screen of ['library', 'favorites', 'search', 'settings']) {
    await page.evaluate((s) => tab(s), screen);
    await page.waitForSelector('main header');
    await page.waitForTimeout(200);
    await fits(screen);
  }
  await page.reload();
  await page.waitForSelector('.hero');
  assert.deepStrictEqual(errors, []);
  await context.close();
  console.log('OK', engine, name);
}

// Każdy tekst na ekranie ma tłumaczenie na angielski i niemiecki.
const { TEXTS } = require(path.join(dist, 'i18n.js'));
const source = fs.readdirSync(dist).filter((f) => f.endsWith('.js') && f !== 'hls.js').map((f) => fs.readFileSync(path.join(dist, f), 'utf8')).join('\n');
assert.deepStrictEqual([...source.matchAll(/\bT\('((?:[^'\\]|\\.)*)'/g)].map((m) => m[1].replace(/\\'/g, "'")).filter((t) => !TEXTS[t]), []);

(async () => {
  const server = await mock.start(port, process.argv[2]);
  // Aplikacja, film i API spod jednego adresu, jak w Kinora-Server.
  const [api] = server.server.listeners('request');
  server.server.removeAllListeners('request');
  server.server.on('request', (q, a) => {
    const [, root, name] = new URL(q.url, 'http://x').pathname.split('/');
    const file = root === 'app' ? path.join(dist, name || 'index.html') : root === 'hls' ? path.join(process.env.HLS, name) : null;
    if (!file) return api(q, a);
    if (!fs.existsSync(file)) { a.statusCode = 404; return a.end(); }
    a.setHeader('Content-Type', TYPES[path.extname(file)]);
    a.end(file.endsWith('index.html') ? fs.readFileSync(file, 'utf8').replace(/\{v\}/g, 'test') : fs.readFileSync(file));
  });
  const browser = await playwright[engine].launch(engine === 'chromium' ? { channel: process.env.CHANNEL, args: ['--mute-audio'] } : {});
  try { for (const [name, options] of Object.entries(sizes)) await walk(browser, name, options); } finally { await browser.close(); server.server.close(); }
})().then(() => process.exit(0), (e) => { console.error(e); process.exit(1); });
