import assert from "node:assert/strict";
import { afterEach, test } from "node:test";
import { build } from "esbuild";

const load = async (entry) => {
  const { outputFiles } = await build({
    entryPoints: [entry],
    bundle: true,
    format: "esm",
    platform: "node",
    write: false,
    define: { "process.env.NODE_ENV": '"production"' },
  });
  return import(
    "data:text/javascript;base64," +
      Buffer.from(outputFiles[0].contents).toString("base64")
  );
};
const [api, ui] = await Promise.all(
  ["client/api.ts", "client/ui.tsx"].map(load),
);
const MB8 = 8 * 1024 * 1024;
const realFetch = globalThis.fetch;
afterEach(() => {
  globalThis.fetch = realFetch;
});

const json = (value, status = 200) =>
  new Response(JSON.stringify(value), {
    status,
    headers: { "Content-Type": "application/json" },
  });

/** Stands in for the upload endpoints. Chunks listed in fail are refused that many times first. */
function server({ size, received = [], fail = {} }) {
  const calls = [];
  let open = 0,
    most = 0;
  globalThis.fetch = async (url, options = {}) => {
    const method = options.method ?? "GET";
    calls.push(`${method} ${url}`);
    if (method === "PUT") {
      const n = Number(url.split("/").pop());
      most = Math.max(most, ++open);
      await new Promise((r) => setTimeout(r, 2));
      open--;
      if (fail[n]-- > 0) return json({ code: "unexpected", detail: "x" }, 500);
      return new Response(null, { status: 204 });
    }
    if (url.endsWith("/complete"))
      return json({ documentId: "d", versionId: "v", number: 1 });
    return json({
      id: "u1",
      chunkSize: MB8,
      chunks: Math.ceil(size / MB8),
      received,
    });
  };
  return { calls, most: () => most };
}
const file = (size) => ({
  name: "a.txt",
  size,
  lastModified: 1,
  slice: (from, to) => new Blob([new Uint8Array(to - from)]),
});
const puts = (calls) =>
  calls.filter((c) => c.startsWith("PUT")).map((c) => c.split("/").pop());

test("chunks cover the file exactly", () => {
  assert.deepEqual(api.chunks(0, MB8), []);
  assert.deepEqual(api.chunks(MB8, MB8), [{ number: 1, from: 0, to: MB8 }]);
  assert.deepEqual(api.chunks(MB8 + 1, MB8), [
    { number: 1, from: 0, to: MB8 },
    { number: 2, from: MB8, to: MB8 + 1 },
  ]);
});

test("only missing chunks are sent, three at a time, and progress reaches 1", async () => {
  const size = 7 * MB8 + 5;
  const { calls, most } = server({ size, received: [1, 3] });
  const progress = [];
  const done = await api.upload(file(size), { spaceId: "s" }, (p) =>
    progress.push(p),
  );
  assert.equal(done.documentId, "d");
  assert.deepEqual(puts(calls).sort(), ["2", "4", "5", "6", "7", "8"]);
  assert.equal(most(), 3);
  assert.equal(progress.at(-1), 1);
  assert.ok(progress.every((p, i) => i === 0 || p >= progress[i - 1]));
});

test("a failed chunk is retried, a refused one is not", async () => {
  const { calls } = server({ size: MB8 * 2, fail: { 2: 2 } });
  await api.upload(file(MB8 * 2), { spaceId: "s" }, () => {}, 1);
  assert.equal(puts(calls).filter((n) => n === "2").length, 3);

  let tries = 0;
  const inner = globalThis.fetch;
  globalThis.fetch = (url, options) =>
    options?.method === "PUT"
      ? (tries++, json({ code: "not_found", detail: "沒有權限" }, 404))
      : inner(url, options);
  await assert.rejects(
    api.upload(file(5), { spaceId: "s" }, () => {}, 1),
    {
      code: "not_found",
    },
  );
  assert.equal(tries, 1);
});

test("an upload that must wait for the previous version keeps what was sent", async () => {
  const saved = new Map();
  globalThis.localStorage = {
    getItem: (k) => saved.get(k) ?? null,
    setItem: (k, v) => saved.set(k, v),
    removeItem: (k) => saved.delete(k),
  };
  try {
    for (const [code, kept] of [
      ["version_pending", 1],
      ["name_exists", 0],
    ]) {
      server({ size: 5 });
      const inner = globalThis.fetch;
      globalThis.fetch = (url, options) =>
        url.endsWith("/complete")
          ? json({ code, detail: "x" }, 409)
          : inner(url, options);
      await assert.rejects(
        api.upload(file(5), { spaceId: code }, () => {}, 1),
        { code },
      );
      assert.equal(saved.size, kept, code);
      saved.clear();
    }
  } finally {
    delete globalThis.localStorage;
  }
});

test("refusals keep their code, message and extra facts", async () => {
  globalThis.fetch = async (_, options) => {
    assert.equal(options.headers["X-TraceCase"], "1");
    assert.equal(options.headers["If-Match"], '"7"');
    return json(
      { code: "name_exists", detail: "已有同名文件", documentId: "d9" },
      409,
    );
  };
  await assert.rejects(api.request("PATCH", "/api/x", {}, 7), (e) => {
    assert.deepEqual(
      [e.status, e.code, e.message, e.extra.documentId],
      [409, "name_exists", "已有同名文件", "d9"],
    );
    return true;
  });
});

test("a dead connection and an unreadable reply still explain themselves", async () => {
  globalThis.fetch = async () => {
    throw new TypeError("Failed to fetch");
  };
  await assert.rejects(api.request("GET", "/api/x"), {
    code: "offline",
    message: /連線/,
  });
  globalThis.fetch = async () =>
    new Response("<html>502</html>", { status: 502 });
  await assert.rejects(api.request("GET", "/api/x"), { code: "http_502" });
});

test("times read the way people say them, without losing which day it was", () => {
  const at = (...parts) => new Date(...parts).toISOString();
  const now = new Date(2026, 0, 1, 0, 10);
  const say = (when, brief) => ui.when(when, brief, now);
  assert.equal(say(at(2026, 0, 1, 0, 5)), "今天 00:05");
  assert.equal(say(at(2025, 11, 31, 23, 50), true), "昨天 23:50");
  assert.equal(say(at(2025, 11, 30, 9, 3)), "2025年12月30日 09:03");
  assert.equal(say(at(2026, 5, 2, 23, 59), true), "6月2日");
  assert.equal(say(at(2027, 0, 31, 23, 59), true), "2027年1月31日");
});

test("dates and clocks are the organization's, wherever the browser is", () => {
  const before = process.env.TZ;
  const now = new Date("2026-12-25T18:40:00Z"); // 02:40 on the 26th in Taipei.
  try {
    for (const zone of ["America/Los_Angeles", "UTC", "Pacific/Auckland"]) {
      process.env.TZ = zone;
      ui.keepTime("Asia/Taipei");
      assert.equal(ui.today(0, now), "2026-12-26");
      assert.equal(ui.today(7, now), "2027-01-02");
      assert.equal(ui.longToday(now), "12月26日");
      assert.equal(ui.dueOn("2026-12-26", now), "今天到期");
      assert.equal(ui.dueOn("2026-12-27", now), "明天到期");
      assert.equal(ui.dueOn("2026-12-31", now), "12月31日前");
      assert.equal(ui.day("2027-01-04", now), "2027年1月4日");
      assert.equal(ui.when("2026-12-25T15:59:00Z", false, now), "昨天 23:59");
      assert.equal(ui.when("2026-12-25T16:00:00Z", false, now), "今天 00:00");
      assert.equal(ui.startOf("2026-12-26"), "2026-12-25T16:00:00.000Z");
      assert.equal(ui.endOfDay("2026-12-26"), "2026-12-26T15:59:59.000Z");
      assert.equal(ui.elsewhere(now), "台北標準時間");
    }
    process.env.TZ = "Asia/Taipei";
    assert.equal(ui.elsewhere(now), undefined);
    // Clocks change on this day, so it lasts 23 hours.
    ui.keepTime("America/New_York");
    assert.equal(ui.startOf("2027-03-14"), "2027-03-14T05:00:00.000Z");
    assert.equal(ui.endOfDay("2027-03-14"), "2027-03-15T03:59:59.000Z");
  } finally {
    if (before === undefined) delete process.env.TZ;
    else process.env.TZ = before;
    ui.keepTime(undefined);
  }
});

test("file marks name the format, whatever the case of the ending", () => {
  assert.deepEqual(ui.fileKind("差旅費.DOCX"), ["DOC", "text"]);
  assert.deepEqual(ui.fileKind("平面圖.png"), ["IMG", "drawing"]);
  assert.deepEqual(ui.fileKind("a.tar.gz"), ["GZ", ""]);
  assert.deepEqual(ui.fileKind("README"), ["FILE", ""]);
});
