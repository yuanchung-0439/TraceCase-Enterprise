import test from "node:test";
import assert from "node:assert/strict";
import { graph, esc } from "../web/canvas.mjs";

test("process names are scoped by host and every edge retains supporting events", () => {
  const events = ["A", "A", "B"].map((host, id) => ({
    id,
    host,
    user: "analyst",
    process: "Editor",
    path: "sheet",
  }));
  const result = graph(events);
  assert.equal(result.nodes.filter((n) => n.type === "process").length, 2);
  assert.equal(result.edges.length, 6);
  for (const edge of result.edges) {
    for (const id of [edge.from, edge.to]) {
      const node = result.nodes.find((n) => n.id === id);
      assert(edge.ids.every((e) => node.ids.includes(e)));
    }
  }
});

test("untrusted labels remain plain text", () => {
  assert.equal(esc('<x>&"'), "&lt;x&gt;&amp;&quot;");
});

test("display cap removes dangling edges", () => {
  const result = graph(
    Array.from({ length: 15 }, (_, id) => ({
      id,
      host: "H",
      path: String(id),
    })),
  );
  assert.equal(result.nodes.length, 11);
  assert.equal(result.edges.length, 10);
  assert.equal(result.total, 16);
});
