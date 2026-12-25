// Ten people upload sixty files of up to 10 MB at once. 95 of 100 must be judged within a minute.
// Run it on a platform of its own: CHECKS=inspection-load tests/failover.sh. LOAD_REPORT names a file for the numbers.
const assert = require("node:assert/strict");
const { createHash } = require("node:crypto");
const { writeFileSync } = require("node:fs");
const {
  client,
  docx,
  enter,
  join,
  pdf,
  seed,
} = require("./platform-stack.cjs");
const { BASE_URL, pause } = require("./containers.cjs");

const { ADMIN_LOGIN, ADMIN_PASSWORD, LOAD_REPORT } = process.env;
const [PEOPLE, EACH, MB] = [10, 6, 1024 * 1024];

/** Different every time, so that nothing is answered from an earlier file. */
const lines = (bytes, start) => {
  const found = [];
  for (let size = 0, i = start; size < bytes; i++) {
    const line = `第 ${i} 項：本月會議討論了年度預算與專案進度 ${createHash("md5").update(String(i)).digest("hex")}`;
    found.push(line);
    size += Buffer.byteLength(line) + 1;
  }
  return found;
};
const kinds = [
  ["短文.txt", (n) => Buffer.from(lines(20_000, n).join("\n"))],
  ["報告.docx", (n) => docx(...lines(300_000, n))],
  [
    "公告.pdf",
    (n) =>
      pdf(...Array.from({ length: 30 }, (_, i) => `Item ${n + i} is ready.`)),
  ],
  ["紀錄.txt", (n) => Buffer.from(lines(2 * MB, n).join("\n"))],
  ["長紀錄.txt", (n) => Buffer.from(lines(7 * MB, n).join("\n"))],
  // Over 8 MB nothing is read automatically. The verdict is that a person has to look.
  ["匯出資料.txt", (n) => Buffer.from(lines(9.5 * MB, n).join("\n"))],
];

(async () => {
  const admin = { login: ADMIN_LOGIN, password: ADMIN_PASSWORD };
  const people = await seed(BASE_URL, admin);
  const root = await client(BASE_URL, admin.login, admin.password);
  const boss = await enter(BASE_URL, people.fin);
  const staff = [boss];
  for (let i = 1; i < PEOPLE; i++)
    staff.push(
      await join(...[BASE_URL, root, people, "w" + i, "同仁" + i, boss.space]),
    );
  const space = (await boss.call("GET", "/api/spaces")).find(
    (s) => s.name === boss.space,
  );
  const files = staff.flatMap(({ call }, p) =>
    kinds.slice(0, EACH).map(([name, make], k) => {
      const body = make((p * EACH + k) * 1_000_000);
      return { call, kind: name, name: `${p}-${name}`, body };
    }),
  );

  const began = Date.now();
  const measured = await Promise.all(
    files.map(async ({ call, kind, name, body }) => {
      const ticket = await call("POST", "/api/uploads", {
        ...{ spaceId: space.id, name, size: body.length },
      });
      for (let n = 0; n * ticket.chunkSize < body.length; n++)
        await call.raw(
          "PUT",
          `/api/uploads/${ticket.id}/chunks/${n + 1}`,
          body.subarray(n * ticket.chunkSize, (n + 1) * ticket.chunkSize),
        );
      const sent = Date.now();
      const { documentId } = await call(
        "POST",
        `/api/uploads/${ticket.id}/complete`,
        { sha256: createHash("sha256").update(body).digest("hex") },
      );
      while (true) {
        const { versions } = await call("GET", "/api/documents/" + documentId);
        const [{ safety, reason }] = versions;
        if (safety !== "Checking") {
          const expected = body.length > 8 * MB ? "NeedsReview" : "Available";
          assert.equal(safety, expected, `${name}: ${reason}`);
          return {
            kind,
            mb: body.length / MB,
            seconds: (Date.now() - sent) / 1000,
          };
        }
        assert.ok(Date.now() - sent < 300_000, name + " was not judged");
        await pause(0.5);
      }
    }),
  );
  const total = (Date.now() - began) / 1000;
  const at = (list, share) =>
    [...list].sort((a, b) => a - b)[
      Math.min(list.length - 1, Math.floor(list.length * share))
    ];
  const round = (n) => Math.round(n * 10) / 10;
  const summary = (rows) => ({
    files: rows.length,
    median: round(
      at(
        rows.map((r) => r.seconds),
        0.5,
      ),
    ),
    p95: round(
      at(
        rows.map((r) => r.seconds),
        0.95,
      ),
    ),
  });
  const report = {
    people: PEOPLE,
    ...{ ...summary(measured), all: round(total) },
    kinds: kinds.map(([kind]) => {
      const rows = measured.filter((m) => m.kind === kind);
      return { kind, mb: round(rows[0].mb), ...summary(rows) };
    }),
  };
  console.log(JSON.stringify(report, null, 2));
  if (LOAD_REPORT)
    writeFileSync(LOAD_REPORT, JSON.stringify(report, null, 2) + "\n");
  assert.ok(report.p95 < 60, "95 of 100 files must be judged in a minute");
})().catch((e) => {
  console.error(e);
  process.exit(1);
});
