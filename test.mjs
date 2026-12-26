// Black-box tests for reels.exe. Always runs in fake mode with throwaway REELS_HOME folders.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const EXE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'reels.exe');
if (!fs.existsSync(EXE)) { console.log('FAIL setup: reels.exe not found at ' + EXE); process.exit(1); }

const sleep = ms => new Promise(r => setTimeout(r, ms));
const assert = (cond, msg) => { if (!cond) throw new Error(msg); };
const notes = []; // extra lines printed with the summary

// Run the exe once. `held` means it exited but something kept its stdout/stderr pipe open.
function run(args, { env, input = '', timeout = 8000 }) {
  return new Promise((resolve, reject) => {
    const t0 = performance.now();
    const child = spawn(EXE, args, { env, windowsHide: true });
    let out = '', err = '', code = null, grace, done = false;
    const finish = extra => {
      if (done) return;
      done = true;
      clearTimeout(timer); clearTimeout(grace);
      child.stdout.destroy(); child.stderr.destroy();
      resolve({ code, out, err, ms: performance.now() - t0, held: false, timedOut: false, ...extra });
    };
    const timer = setTimeout(() => { child.kill(); finish({ timedOut: true }); }, timeout);
    child.stdout.setEncoding('utf8').on('data', d => out += d);
    child.stderr.setEncoding('utf8').on('data', d => err += d);
    child.on('error', reject);
    child.on('exit', c => { code = c; grace = setTimeout(() => finish({ held: true }), 2000); });
    child.on('close', () => finish());
    child.stdin.on('error', () => {});
    child.stdin.end(input);
  });
}

const homes = [];
function makeHome({ present = '1', ...cfg } = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'reels-test-'));
  fs.writeFileSync(path.join(dir, 'config.json'), JSON.stringify({ sites: ['a', 'b', 'c'], delaySeconds: 0.5, minShowSeconds: 0.3, maxMinutes: 1, ...cfg }));
  const env = { ...process.env, REELS_HOME: dir, REELS_FAKE: '1', REELS_PRESENT: present };
  const file = n => path.join(dir, n);

  const h = {
    dir, env, file,
    async raw(input) {
      const r = await run(['hook'], { env, input });
      assert(!r.timedOut, 'hook hung >8s');
      assert(!r.held, 'hook exited but stdout/stderr pipe stayed open (daemon inherited it)');
      assert(r.code === 0, `hook exit code ${r.code} ${r.err.trim()}`);
      return r;
    },
    async hook(obj) { return h.raw(JSON.stringify(obj)); },
    async prompt(sid, text = 'do a thing', extra = {}) {
      return h.hook({ hook_event_name: 'UserPromptSubmit', session_id: sid, prompt: text, ...extra });
    },
    async chat(sid, text, extra) { // a normal prompt must print nothing
      const r = await h.prompt(sid, text, extra);
      assert(r.out.trim() === '', `prompt printed: ${r.out.slice(0, 120)}`);
      return r;
    },
    async done(sid, event = 'Stop', extra = {}) {
      const r = await h.hook({ hook_event_name: event, session_id: sid, ...extra });
      assert(r.out.trim() === '', `${event} printed: ${r.out.slice(0, 120)}`);
    },
    async command(text) {
      const r = await h.prompt('cmd', text);
      let j;
      try { j = JSON.parse(r.out); } catch { throw new Error(`${JSON.stringify(text)} did not print JSON, got ${JSON.stringify(r.out.slice(0, 120))}`); }
      assert(j.decision === 'block' && typeof j.reason === 'string' && j.reason, `bad block reply: ${r.out.trim()}`);
    },
    async status() {
      const r = await run(['status'], { env });
      assert(!r.timedOut && !r.held, 'status hung');
      try { return JSON.parse(r.out); } catch { throw new Error(`status not JSON: ${JSON.stringify(r.out.slice(0, 120))} ${r.err.trim()}`); }
    },
    async stop() {
      const r = await run(['stop'], { env });
      assert(!r.timedOut && !r.held, 'stop hung');
    },
    log() {
      let text = '';
      try { text = fs.readFileSync(file('reels.log'), 'utf8'); } catch (e) { if (e.code !== 'ENOENT' && e.code !== 'EBUSY') throw e; }
      return text.replace(/^\uFEFF/, '').split(/\r?\n/).filter(Boolean).map(line => {
        const i = line.indexOf(' ');
        return { line, at: Date.parse(line.slice(0, i)), text: line.slice(i + 1).trim() };
      });
    },
    opens() { return h.log().filter(l => l.text.startsWith('OPEN ')); },
    closes() { return h.log().filter(l => /^CLOSE( |$)/.test(l.text)); },
    sites() { return h.opens().map(l => l.text.slice(5).trim()); },
    async until(pred, what, ms = 5000) {
      const end = Date.now() + ms;
      for (;;) {
        const v = await pred();
        if (v) return v;
        assert(Date.now() < end, `timed out waiting for ${what}; log: [${h.log().map(l => l.text).join(' | ')}]`);
        await sleep(50);
      }
    },
    opened(n = 1, ms) { return h.until(() => h.opens().length >= n, `OPEN #${n}`, ms); },
    closed(n = 1, ms) { return h.until(() => h.closes().length >= n, `CLOSE #${n}`, ms); },
    async expect(want, label = 'status') {
      let s;
      const end = Date.now() + 3000;
      for (;;) {
        s = await h.status();
        if (Object.entries(want).every(([k, v]) => s[k] === v)) return;
        assert(Date.now() < end, `${label}: wanted ${JSON.stringify(want)}, got ${JSON.stringify(s)}`);
        await sleep(80);
      }
    },
    counts(o, c, label = '') {
      assert(h.opens().length === o && h.closes().length === c, `${label} wanted ${o} OPEN/${c} CLOSE, log: [${h.log().map(l => l.text).join(' | ')}]`);
    },
  };
  homes.push(h);
  return h;
}

// ---------- tests ----------
const tests = [];
const test = (name, fn) => tests.push({ name, fn });

async function timing() {
  const h = makeHome({ delaySeconds: 5 });
  const cold = await h.chat('s1');
  const warm = [];
  for (let i = 0; i < 7; i++) warm.push((await h.chat('s1')).ms);
  warm.sort((a, b) => a - b);
  await h.expect({ running: true, sessions: 1 }, 'repeat prompts of one chat');
  const detail = `cold ${cold.ms.toFixed(0)}ms, warm median ${warm[3].toFixed(0)}ms`;
  assert(cold.ms < 3000, detail);
  return detail;
}

test('status/stop without daemon start nothing', async () => {
  const h = makeHome();
  await h.expect({ running: false, off: false, window: 'none', sessions: 0 });
  await h.stop();
  await h.expect({ running: false }, 'after status+stop');
  h.counts(0, 0);
});

test('opens after delay, stays, closes on Stop', async () => {
  const h = makeHome({ delaySeconds: 1 });
  const sent = Date.now();
  await h.chat('s1');
  await h.expect({ running: true, off: false, sessions: 1 }, 'just prompted');
  await h.opened();
  const after = h.opens()[0].at - sent;
  assert(after >= 900, `opened ${after}ms after prompt, delay is 1000ms`);
  await h.expect({ window: 'open', sessions: 1 });
  await sleep(1200);
  h.counts(1, 0, 'while active');
  await h.done('s1');
  await h.closed();
  await h.expect({ window: 'none', sessions: 0 });
  h.counts(1, 1);
  return `opened after ${after}ms, ${h.closes()[0].text}`;
});

test('chat finishing before delay never opens', async () => {
  const h = makeHome({ delaySeconds: 1.5 });
  await h.chat('s1');
  await h.done('s1');
  await sleep(2500);
  h.counts(0, 0);
  await h.expect({ window: 'none', sessions: 0 });
});

test('window held for minShowSeconds', async () => {
  const h = makeHome({ delaySeconds: 0.2, minShowSeconds: 2 });
  await h.chat('s1');
  await h.opened();
  await h.done('s1');
  await h.closed(1, 6000);
  const shown = h.closes()[0].at - h.opens()[0].at;
  assert(shown >= 1850, `closed after only ${shown}ms (min 2000)`);
  return `shown ${shown}ms`;
});

test('two overlapping chats: one window until both done', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.chat('s2');
  await h.expect({ sessions: 2 });
  await h.opened();
  await h.done('s1');
  await sleep(1000);
  h.counts(1, 0, 'after first chat done');
  await h.expect({ window: 'open', sessions: 1 });
  await h.done('s2');
  await h.closed();
  h.counts(1, 1);
});

for (const event of ['SessionEnd', 'StopFailure']) test(event + ' finishes a chat', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.opened();
  await h.done('s1', event);
  await h.closed();
  await h.expect({ sessions: 0, window: 'none' });
});

test('Notification: 3 waiting types finish a chat, others ignored', async () => {
  const h = makeHome({ delaySeconds: 0.2 });
  let n = 0;
  for (const type of ['permission_prompt', 'idle_prompt', 'elicitation_dialog']) {
    await h.chat('s1');
    await h.opened(++n);
    if (n === 1) {
      await h.done('s1', 'Notification', { notification_type: 'auth_success' });
      await sleep(900);
      h.counts(1, 0, 'after unrelated notification');
      await h.expect({ sessions: 1 });
    }
    await h.done('s1', 'Notification', { notification_type: type });
    await h.closed(n);
    await h.expect({ sessions: 0 }, type);
  }
});

test('rotation a,b,c,a and persists across daemon restart', async () => {
  const h = makeHome({ delaySeconds: 0.15, minShowSeconds: 0.1 });
  for (let n = 1; n <= 4; n++) {
    await h.chat('s' + n);
    await h.opened(n);
    await h.done('s' + n);
    await h.closed(n);
  }
  await h.stop();
  await h.expect({ running: false }, 'after stop');
  await h.chat('s5');
  await h.opened(5);
  const got = h.sites().join(',');
  assert(got === 'a,b,c,a,b', `rotation was ${got}`);
  return got;
});

test('two simultaneous cold hooks: one daemon, one OPEN, two chats', async () => {
  const h = makeHome({ delaySeconds: 1 });
  await Promise.all([h.chat('s1'), h.chat('s2')]);
  await h.expect({ running: true, sessions: 2 });
  await h.opened();
  await sleep(1200);
  h.counts(1, 0, 'after simultaneous start');
  await h.done('s1');
  await sleep(700);
  h.counts(1, 0, 'one chat left');
  await h.done('s2');
  await h.closed();
  await sleep(700);
  h.counts(1, 1, 'end');
});

test('separate homes have isolated daemons', async () => {
  const x = makeHome(), y = makeHome();
  await Promise.all([x.chat('s1'), y.chat('s1')]);
  await Promise.all([x.opened(), y.opened()]);
  await x.stop();
  await x.expect({ running: false }, 'stopped home');
  await y.expect({ running: true, window: 'open', sessions: 1 }, 'other home');
  y.counts(1, 0, 'other home');
});

test('reels off: block reply, closes window, forgets chats; on restores', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.chat('s2');
  await h.opened();
  await h.command('reels off');
  assert(fs.existsSync(h.file('off.flag')), 'off.flag not created');
  await h.closed();
  await h.expect({ off: true, window: 'none', sessions: 0 });
  await h.chat('s3');
  await sleep(1300);
  h.counts(1, 1, 'prompt while off');
  await h.expect({ sessions: 0 }, 'prompt while off');
  await h.command('reels on');
  assert(!fs.existsSync(h.file('off.flag')), 'off.flag not removed');
  await h.expect({ off: false, sessions: 0 }, 'command must not start a chat');
  await sleep(900);
  h.counts(1, 1, 'command must not open');
  await h.chat('s4');
  await h.opened(2);
});

test('command variants and toggle (case, space, . !)', async () => {
  const h = makeHome();
  const off = () => fs.existsSync(h.file('off.flag'));
  for (const [text, want] of [
    ['  REELS OFF!  ', true], ['Reels Off.', true], ['reels off', true], ['\n\tReEls oN. \r\n', false], ['reels on!', false],
    ['<ide_opened_file>The user opened the file c:\\a.ts in the IDE.</ide_opened_file>\nreels off', true], ['<ide_selection>a\nb</ide_selection>\nreels on', false],
    ['reels', true], ['Reels!', false], ['  reels.  ', true], ['REELS', false],
  ]) {
    await h.command(text);
    assert(off() === want, `after ${JSON.stringify(text)} off.flag exists=${off()}`);
  }
  await sleep(900);
  h.counts(0, 0, 'commands must not open');
  await h.expect({ sessions: 0, off: false });
});

test('commands work when not present', async () => {
  const h = makeHome({ present: '0' });
  await h.command('reels off');
  assert(fs.existsSync(h.file('off.flag')), 'off.flag not created');
  await h.command('reels');
  assert(!fs.existsSync(h.file('off.flag')), 'toggle did not remove off.flag');
});

test('near-miss and unicode/quoted prompts are ordinary chats', async () => {
  const h = makeHome({ delaySeconds: 3 });
  const prompts = ['reels off please', '<ide_selection>reels off</ide_selection>\nfix this', 'reels!!', 'reels?', 'turn reels off', 'say "reels off"', '"reels"',
    'héllo 👋 中文 "quoted" \'single\' back\\slash\n{"session_id":"zzz","hook_event_name":"Stop"}', 'x'.repeat(200000)];
  for (let i = 0; i < prompts.length; i++) await h.chat('s' + i, prompts[i]);
  await h.expect({ sessions: prompts.length, off: false });
  assert(!fs.existsSync(h.file('off.flag')), 'off.flag created by a non-command');
});

test('not present: never opens', async () => {
  const h = makeHome({ present: '0' });
  await h.chat('s1');
  await sleep(1800);
  h.counts(0, 0);
  const s = await h.status();
  assert(s.sessions === 0 && s.window === 'none', JSON.stringify(s));
});

test('closed by user stays closed until a new prompt', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.chat('s2');
  await h.opened();
  fs.writeFileSync(h.file('closed-by-user'), '');
  await h.until(() => !fs.existsSync(h.file('closed-by-user')), 'closed-by-user to be consumed');
  await h.expect({ window: 'none' });
  await h.done('s1');
  await sleep(1500);
  assert(h.opens().length === 1, 'reopened without a new prompt');
  await h.chat('s3');
  await h.opened(2);
  await h.expect({ window: 'open' });
});

test('maxMinutes closes window and forgets chats', async () => {
  const h = makeHome({ delaySeconds: 0.2, maxMinutes: 0.03 });
  await h.chat('s1');
  await h.chat('s2');
  await h.opened();
  await h.closed(1, 6000);
  const shown = h.closes()[0].at - h.opens()[0].at;
  assert(shown >= 1600, `closed after ${shown}ms (max is 1800ms)`);
  await h.expect({ sessions: 0, window: 'none' });
  await sleep(900);
  h.counts(1, 1, 'after max');
  return `shown ${shown}ms, ${h.closes()[0].text}`;
});

const interrupt = JSON.stringify({ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] } }) + '\n';
const escaped = JSON.stringify({ type: 'user', content: 'grep found "text":"[Request interrupted by user" here' }) + '\n';

test('transcript interrupt: only new, unescaped marker counts', async () => {
  const h = makeHome();
  const t = h.file('transcript.jsonl');
  fs.writeFileSync(t, interrupt + escaped);
  await h.chat('s1', 'go', { transcript_path: t });
  await h.opened();
  await sleep(1600);
  h.counts(1, 0, 'old marker');
  fs.appendFileSync(t, escaped);
  await sleep(1600);
  h.counts(1, 0, 'escaped marker');
  const at = Date.now();
  fs.appendFileSync(t, interrupt);
  await h.closed(1, 4000);
  await h.expect({ sessions: 0, window: 'none' });
  return `closed ${h.closes()[0].at - at}ms after marker`;
});

test('transcript interrupt only ends its own chat; before delay never opens', async () => {
  const h = makeHome({ delaySeconds: 3 });
  const t = h.file('t.jsonl');
  fs.writeFileSync(t, '{"type":"user"}\n');
  await h.chat('s1', 'go', { transcript_path: t });
  await h.chat('s2', 'go', { transcript_path: h.file('missing.jsonl') });
  fs.appendFileSync(t, interrupt.replace('by user]', 'by user for tool use]'));
  await h.expect({ sessions: 1 }, 'after interrupt');
  await h.done('s2');
  await sleep(3500);
  h.counts(0, 0);
});

test('garbage/empty stdin and unknown chats: exit 0, silent', async () => {
  const h = makeHome();
  for (const input of ['', '   \n', 'not json', '{', '[1,2]', 'null', '"x"', '{}', '{"hook_event_name":"Nope","session_id":"s1"}',
    '{"hook_event_name":"Stop","session_id":"ghost"}']) {
    const r = await h.raw(input);
    assert(r.out === '', `${JSON.stringify(input)} printed ${JSON.stringify(r.out.slice(0, 80))}`);
  }
  await sleep(900);
  h.counts(0, 0);
  const s = await h.status();
  assert(s.sessions === 0 && s.off === false, JSON.stringify(s));
});

test('stop before delay: nothing ever opens', async () => {
  const h = makeHome({ delaySeconds: 1.5 });
  await h.chat('s1');
  await h.stop();
  await h.expect({ running: false, sessions: 0, window: 'none' });
  await sleep(2200);
  h.counts(0, 0);
});

test('stop closes an open window and daemon', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.opened();
  await h.stop();
  await h.closed();
  await h.expect({ running: false, window: 'none', sessions: 0 });
  return h.closes()[0].text;
});

// ---------- runner ----------
let failed = 0;
async function runOne({ name, fn }) {
  const mine = homes.length;
  let guard;
  try {
    const detail = await Promise.race([fn(), new Promise((_, rej) => guard = setTimeout(() => rej(new Error('test exceeded 30s')), 30000))]);
    console.log(`PASS ${name}${detail ? ' (' + detail + ')' : ''}`);
  } catch (e) {
    failed++;
    console.log(`FAIL ${name}: ${e.message}`);
  } finally {
    clearTimeout(guard);
  }
  return mine;
}

const started = Date.now();
try {
  await runOne({ name: 'hook returns fast (cold < 3s)', fn: timing }); // alone, so timings are honest
  let next = 0;
  await Promise.all(Array.from({ length: 6 }, async () => {
    while (next < tests.length) await runOne(tests[next++]);
  }));
  await runOne({
    name: 'every reels.log line starts with an ISO timestamp',
    fn: async () => {
      const lines = homes.flatMap(h => h.log());
      assert(lines.length, 'no log lines at all');
      const bad = lines.find(l => !/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:?\d\d)? \S/.test(l.line));
      assert(!bad, `bad line: ${bad?.line}`);
      return `${lines.length} lines`;
    },
  });
} finally {
  await Promise.all(homes.map(async h => {
    try { await h.stop(); } catch (e) { notes.push(`cleanup: stop failed for ${h.dir}: ${e.message}`); }
    try { fs.rmSync(h.dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); } catch (e) { notes.push(`cleanup: could not remove ${h.dir}: ${e.code}`); }
  }));
  notes.forEach(n => console.log(n));
  console.log(`${tests.length + 2 - failed}/${tests.length + 2} passed in ${((Date.now() - started) / 1000).toFixed(1)}s`);
  process.exit(failed ? 1 : 0);
}
