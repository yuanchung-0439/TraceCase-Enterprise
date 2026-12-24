import assert from "node:assert/strict";
import { afterEach, test } from "node:test";
import { build } from "esbuild";

const { outputFiles } = await build({
  entryPoints: ["client/api.ts"],
  bundle: true,
  format: "esm",
  write: false,
});
const api = await import(
  "data:text/javascript;base64," +
    Buffer.from(outputFiles[0].contents).toString("base64")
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
