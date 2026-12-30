// Runs Web/overlay.js in a small stand-in for a player page, with its own clock:  node --test tests/overlay.test.mjs
// No packages. OVERLAY=path tests another copy of the script.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

const source = readFileSync(process.env.OVERLAY ?? new URL('../src/Jellyfin.Plugin.SceneXray/Web/overlay.js', import.meta.url), 'utf8');

class El {
  constructor(tag) { this.tagName = tag.toUpperCase(); this.kids = []; this.own = ''; this.attrs = {}; this.on = {}; this.style = {}; this.className = ''; this.parent = null; }
  get classList() {
    const has = c => this.className.split(' ').includes(c);
    return { contains: has, toggle: (c, on) => { this.className = this.className.split(' ').filter(x => x && x !== c).concat(on ? [c] : []).join(' '); } };
  }
  get textContent() { return this.own + this.kids.map(k => k.textContent).join(' '); }
  set textContent(v) { this.own = String(v); this.kids = []; }
  get isConnected() { return this.parent !== null; }
  appendChild(k) { k.parent = this; this.kids.push(k); return k; }
  setAttribute(k, v) { this.attrs[k] = v; }
  addEventListener(k, f) { this.on[k] = f; }
  all() { return this.kids.flatMap(k => (k instanceof El ? [k, ...k.all()] : [])); }
  querySelectorAll(tag) { return this.all().filter(e => e.tagName === tag.toUpperCase()); }
  querySelector(sel) {
    const is = sel[0] === '[' ? e => e.attrs['aria-selected'] === 'true' : sel[0] === '.' ? e => e.classList.contains(sel.slice(1)) : e => e.tagName === sel.toUpperCase();
    return this.all().find(is) ?? null;
  }
  getClientRects() { return [1]; }
  closest() { return null; }
  focus() {}
}

/** A page with a paused video (so the peek shows) and a server whose answer per title the test sets. */
function page() {
  let now = 0, seq = 0;
  const timers = new Map(), body = new El('body'), head = new El('head'), video = Object.assign(new El('video'), { currentTime: 5, paused: true, duration: 100 });
  const p = { answers: {}, asked: [], down: false, keys: {}, document: null };
  const window = {
    addEventListener: (k, f) => { p.keys[k] = f; },
    fetch: async url => {
      const id = /Items\/(\w+)\/Timeline/.exec(url)?.[1];
      if (!id) return { ok: true, status: 200, headers: new Map(), json: async () => ({}) };
      p.asked.push(id);
      if (p.down) throw new Error('offline');
      const a = p.answers[id];
      return { ok: !a.State, status: a.State ? 404 : 200, headers: new Map([['content-type', 'application/json']]), json: async () => a };
    },
  };
  const add = (f, ms, every) => { timers.set(++seq, { f, at: now + ms, every }); return seq; };
  vm.runInNewContext(source, {
    window, console, URL, TextDecoder, ArrayBuffer,
    location: { href: 'http://jf/web/', origin: 'http://jf' },
    localStorage: { getItem: () => null, setItem() {} },
    Image: class {}, XMLHttpRequest: class { open() {} send() {} setRequestHeader() {} },
    Date: class extends Date { static now() { return now; } },
    setTimeout: (f, ms) => add(f, ms), clearTimeout: id => timers.delete(id), setInterval: (f, ms) => add(f, ms, ms),
    document: p.document = {
      hidden: false, head, body, activeElement: null, currentScript: { src: 'http://jf/SceneXray/overlay.js?v=1' },
      createElement: t => new El(t), createTextNode: t => ({ textContent: t }),
      querySelectorAll: s => (s.includes('htmlvideoplayer') ? [video] : []),
    },
  });
  p.settle = () => new Promise(r => setImmediate(r));
  p.run = async ms => {
    for (const end = now + ms; ;) {
      const next = [...timers].filter(([, t]) => t.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
      if (!next) { now = end; break; }
      const [id, t] = next;
      now = t.at;
      if (t.every) t.at += t.every; else timers.delete(id);
      t.f();
      await p.settle();
    }
  };
  p.report = async (what, id) => { window.fetch('http://jf/Sessions/Playing' + what, { body: JSON.stringify({ ItemId: id, PositionTicks: 5e7 }) }); await p.settle(); };
  const box = c => body.all().find(e => e.className.split(' ').includes(c));
  p.peek = () => ({ shown: box('sxr-peek').classList.contains('sxr-show'), text: box('sxr-peek').textContent });
  p.panel = () => box('sxr-panel');
  return p;
}

const timeline = name => ({ People: [{ PersonId: 'p' + name, Name: name, Intervals: [[0, 100]], Spans: [[0, 100]] }], Music: [], Cast: [] });

test('data that arrives during playback appears, though the first answer was "none" (GitHub issue 7)', async () => {
  const p = page();
  p.answers.a = { State: 'none', Progress: 100 }; // asked before the server heard of the playback
  await p.report('', 'a');
  p.answers.a = { State: 'running', Progress: 40 };
  await p.run(5000);
  assert.match(p.peek().text, /preparing 40%/);
  p.answers.a = timeline('Alice');
  await p.run(11000);
  assert.match(p.peek().text, /Alice/);
  const n = p.asked.length;
  await p.run(120000);
  assert.equal(p.asked.length, n, 'stops asking once it has the data');
});

test('a failed request does not end the wait', async () => {
  const p = page();
  p.answers.a = { State: 'running', Progress: 40 };
  await p.report('', 'a');
  p.down = true;
  await p.run(15000);
  p.down = false;
  p.answers.a = timeline('Alice');
  await p.run(31000);
  assert.match(p.peek().text, /Alice/);
});

test('an open panel shows the data when it arrives, on any tab', async () => {
  const p = page();
  p.answers.a = { State: 'running', Progress: 40 };
  await p.report('', 'a');
  await p.run(800);
  p.keys.keydown({ key: 'x', preventDefault() {}, stopPropagation() {} });
  p.panel().all().find(e => e.attrs.role === 'tab' && e.textContent === 'Cast').on.click();
  assert.match(p.panel().textContent, /analysing/);
  p.answers.a = timeline('Alice');
  await p.run(15000);
  assert.match(p.panel().textContent, /Alice/);
});

test('the last title never shows on the next one (GitHub issue 8)', async () => {
  const p = page();
  p.answers.a = timeline('Alice');
  p.answers.b = timeline('Bob');
  await p.report('', 'a');
  await p.run(800);
  assert.match(p.peek().text, /Alice/);
  await p.report('/Stopped', 'a');
  assert.doesNotMatch(p.peek().text, /Alice/);
  await p.report('', 'b'); // before the next tick
  assert.deepEqual([p.peek().shown, /Alice/.test(p.peek().text), /Bob/.test(p.peek().text)], [true, false, true]);
});

test('stopping ends the wait', async () => {
  const p = page();
  p.answers.a = { State: 'running', Progress: 40 };
  await p.report('', 'a');
  await p.report('/Stopped', 'a');
  const n = p.asked.length;
  await p.run(120000);
  assert.equal(p.asked.length, n);
});

/** Requests for a title in the given time, after playback starts. */
async function asks(answer, ms, change) {
  const p = page();
  p.answers.a = answer;
  await p.report('', 'a');
  change?.(p);
  await p.run(ms);
  return p.asked.length;
}

const hour = 3600000;

test('switched off in the settings, a player asks once per playback', async () => {
  assert.equal(await asks({ State: 'none', Live: false }, hour), 1);
  assert.equal(await asks({ State: 'running', Progress: 40, Live: false }, hour), 1);
});

test('switching it off reaches a player that is already waiting', async () => {
  assert.equal(await asks({ State: 'running', Progress: 40, Live: true }, hour, p => { p.answers.a = { State: 'running', Progress: 41, Live: false }; }), 2);
});

test('how often a player asks in an hour', async () => {
  assert.ok(await asks({ State: 'running', Progress: 40, Live: true }, hour) <= 361, 'every 10 s while it is analysed');
  assert.ok(await asks({ State: 'none', Live: true }, hour) <= 18, 'ever less often while nothing happens');
  assert.equal(await asks(timeline('Alice'), hour), 1, 'once when the data is there');
});

test('a hidden tab does not ask, and catches up when it is back', async () => {
  const p = page();
  p.answers.a = { State: 'running', Progress: 40, Live: true };
  await p.report('', 'a');
  p.document.hidden = true;
  await p.run(hour);
  assert.equal(p.asked.length, 1);
  p.answers.a = timeline('Alice');
  p.document.hidden = false;
  await p.run(4000);
  assert.match(p.peek().text, /Alice/);
});
