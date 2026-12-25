import assert from "node:assert/strict";
import test from "node:test";
import { PendingSessions, signal } from "./betterlyrics-halo/waits.js";

const local = { name: null, layout: "ready" };
const remote = { name: "work", layout: "ready" };
const session = (address, kind, stamp = 1000, state = "blocked") => ({
  address, status: "blocked", state: "live", status_ms: stamp,
  report: { state, kind, get msg() { throw Error("text"); }, get title() { throw Error("title"); } },
});

function setup() {
  const tracker = new PendingSessions();
  let time = 2000;
  return (items, machines = [local, remote], visible = items) => tracker.update(visible, items, machines, ++time);
}

test("only explicit questions and permissions from live visible sessions count", () => {
  const step = setup();
  step([]);
  const first = session("t1", "question");
  const items = [first, first, session("work/t1", "permission"), session("t2", "auth"), session("t3", undefined),
    session("t4", "question", 100, "error"), session("t5", "permission", 101, "done"),
    session("t6", "question", 102, "working"), session("t7", "question", null),
    { ...session("t8", "permission"), state: "finished" }, { ...session("t9", "question"), report: undefined },
    { ...session("t10", "permission"), status: "idle" }, session("missing/t1", "question")];
  const notice = step([...items, session("invisible", "question")], [local, remote], items);
  assert.deepEqual(notice, { count: 2, latest: 2002 });
  assert.deepEqual(step(items), notice);
  assert.deepEqual(step([]), { count: 0, latest: 0 });
});

test("replacement at the same count creates a new event, removal restores the older timestamp", () => {
  const step = setup();
  step([]);
  const a = session("t1", "question"), b = session("t2", "permission");
  const before = step([a]);
  assert.deepEqual(step([a, b]), { count: 2, latest: 2003 });
  assert.deepEqual(step([a]), before);
  assert.deepEqual(step([b]), { count: 1, latest: 2005 });
  assert.deepEqual(step([{ ...b, status_ms: 1001 }]), { count: 1, latest: 2006 });
});

test("startup and machine reconnection establish a baseline without announcing old waits", () => {
  const step = setup();
  const a = session("work/t1", "question");
  assert.deepEqual(step([a]), { count: 1, latest: 0 });
  assert.deepEqual(step([a], [local, { ...remote, layout: "unavailable" }]), { count: 0, latest: 0 });
  assert.deepEqual(step([a]), { count: 1, latest: 0 });
  assert.deepEqual(step([a, session("t2", "permission")]), { count: 2, latest: 2004 });
});

// 只替代 Herdr 宿主，加载实际提醒栏。用内存文件验证后台续期，不接触用户目录。
test("a hidden view rechecks waits before renewal, retries failed writes and revokes on close", async t => {
  const { registerHooks } = await import("node:module");
  const file = "/fixture/data/betterlyrics-halo.json";
  const consent = "/fixture/data/betterlyrics-halo-phase.txt";
  let preference = null;
  let events = [], stored = null, failOnce = false, tick, worker;
  const cx = {
    timer: { every(ms, callback) { assert.equal(ms, 2000); tick = callback; } },
    spawn(run) { worker = run(cx); },
    notify() {},
  };
  const host = {
    View: class {}, div() { throw Error("unexpected render"); }, theme: () => ({}),
    appHome: () => "/fixture", checking: () => false, machines: () => [local],
    agents: () => events, terminals: () => events,
    async readTextFile(path) { if (path === consent) return preference; assert.equal(path, file); return stored; },
    async writeTextFile(path, text, expected) {
      if (path === consent) { assert.equal(expected, preference); preference = text; return; }
      assert.equal(path, file);
      assert.equal(expected, stored);
      if (failOnce) { failOnce = false; throw Error("temporary write failure"); }
      stored = text;
    },
  };
  const stub = "data:text/javascript," + encodeURIComponent(
    `export const {${Object.keys(host).join(",")}} = globalThis.haloTestHost;`);
  globalThis.haloTestHost = host;
  const hooks = registerHooks({
    resolve(name, context, next) {
      return name === "herdr" || name === "gpui-kit" ? { url: stub, shortCircuit: true } : next(name, context);
    },
  });
  t.after(() => { hooks.deregister(); delete globalThis.haloTestHost; });
  const { default: Reminders } = await import("./betterlyrics-halo/main.js");
  const view = new Reminders();
  view.init(null, cx);
  await worker;
  async function sample() {
    tick(cx);
    await worker;
    return JSON.parse(stored);
  }
  assert.equal((await sample()).count, 0);
  events = [session("t1", "question")];
  failOnce = true;
  assert.equal((await sample()).count, 0);
  const snapshot = await sample();
  assert.deepEqual(Object.keys(snapshot).sort(), ["at", "count", "latest", "version"]);
  assert.equal(snapshot.count, 1);
  assert.ok(snapshot.latest > 0 && snapshot.latest <= snapshot.at);
  assert.equal((await sample()).latest, snapshot.latest);
  events = [];
  assert.equal((await sample()).count, 0);
  await view.close();
  assert.deepEqual(await sample(), {});
  const open = async () => {
    const instance = new Reminders();
    instance.init(null, cx);
    await worker;
    await sample();
    return instance;
  };
  const once = await open();
  once.share("once", cx);
  await worker;
  assert.equal((await sample()).signal, 0);
  assert.equal(preference, null);
  await once.close();
  const remember = await open();
  assert.equal((await sample()).version, 1);
  remember.share("always", cx);
  await worker;
  assert.equal((await sample()).version, 2);
  assert.equal(preference, "always");
  await remember.close();
  const revoke = await open();
  assert.equal((await sample()).signal, 0);
  revoke.share("off", cx);
  await worker;
  assert.equal((await sample()).version, 1);
  assert.equal(preference, "off");
  await revoke.close();
  const reopened = await open();
  assert.equal((await sample()).version, 1);
  await reopened.close();
});

test("optional signal prioritizes only explicit live reports and expires done", () => {
  const item = (address, state, kind) => ({ ...session(address, kind, 3000, state), status: state });
  const done = item("t1", "done"), work = item("t2", "working"), thought = item("t3", "working", "thinking"),
    error = item("t4", "error"), other = item("work/t5", "error");
  const probe = (items, now = 3100, wait = 0) => signal(items, items, [local], now, wait);
  assert.equal(probe([other]), 0);
  assert.equal(probe([done]), 1);
  assert.equal(probe([done, thought]), 2);
  assert.equal(probe([done, work, thought]), 3);
  assert.equal(probe([error, work]), 4);
  assert.equal(probe([error], 3200, 1), 5);
  assert.equal(probe([done, error], 11000), 0);
});
