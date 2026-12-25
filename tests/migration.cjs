// The steps of the move that people would take, against both platforms. Run through migration.sh.
const assert = require("node:assert/strict");
const { createHash, randomBytes } = require("node:crypto");
const { readFileSync, writeFileSync } = require("node:fs");
const { client, docx, pdf } = require("./platform-stack.cjs");
const { BASE_URL, container, docker, until } = require("./containers.cjs");

const { ADMIN_LOGIN, ADMIN_PASSWORD, OLD_URL, STATE } = process.env;
const sha256 = (data) => createHash("sha256").update(data).digest("hex");
const state = () => JSON.parse(readFileSync(STATE));
const sql = (query) =>
  docker(
    ...["exec", container("postgres"), "psql", "-U", "postgres"],
    ...["-d", "tracecase", "-qAtc", query],
  );

/** Signs in to the old platform, which answers with cookies of its own. */
async function old(username, password, first = "auth/login") {
  let cookie = "";
  const call = async (path, body) => {
    const raw = Buffer.isBuffer(body);
    const r = await fetch(`${OLD_URL}/api/${path}`, {
      method: body === undefined ? "GET" : "POST",
      headers: {
        ...{ "X-TraceCase": "1", Cookie: cookie },
        ...(raw || body === undefined
          ? {}
          : { "Content-Type": "application/json" }),
      },
      body: raw || body === undefined ? body : JSON.stringify(body),
    });
    if (!r.ok) throw Error(`${path}: ${r.status} ${await r.text()}`);
    const set = r.headers.getSetCookie();
    if (set.length) cookie = set.map((c) => c.split(";")[0]).join("; ");
    return r.json();
  };
  await call(first, { username, password });
  return call;
}
const put = async (call, name, body, more = "") =>
  (
    await call(
      `documents?name=${encodeURIComponent(name)}&grade=L1${more}`,
      Buffer.from(body),
    )
  ).doc;

const steps = {
  async fill() {
    const password = randomBytes(18).toString("base64url");
    await old("owner", password, "auth/setup");
    const admin = await old("owner", password);
    await admin("admin/departments", { code: "eng", label: "研發部" });
    for (const [name, label, role] of [
      ["alice", "周雅婷", "employee"],
      ["bob", "李承翰", "employee"],
      ["boss", "陳惠如", "manager"],
    ])
      await admin("admin/members", {
        ...{ name, label, role, unit: "eng", password },
      });
    const [alice, bob] = [
      await old("alice", password),
      await old("bob", password),
    ];
    const files = {
      "研發規範.txt": ["第一版：每週例會。", "第二版：每兩週例會。"],
      "產品規格.docx": [docx("新產品的規格草案")],
      "型錄.pdf": [pdf("Catalogue 2026")],
      // Begins with a character that the engine once took for a program, and is long enough for it.
      "預算明細.txt": ["預算明細\n".repeat(8000)],
    };
    const digests = {};
    for (const [name, versions] of Object.entries(files)) {
      const doc = await put(alice, name, versions[0]);
      for (let n = 1; n < versions.length; n++)
        await put(alice, name, versions[n], `&doc=${doc}&base=${n}`);
      if (name === "研發規範.txt")
        await alice(`documents/${doc}/2/grant`, {
          ...{ recipient: "boss", enable: true },
        });
      digests[name] = versions.map((v) => sha256(Buffer.from(v)));
    }
    await put(bob, "私人筆記.txt", "只有我自己看得到。");
    writeFileSync(STATE, JSON.stringify({ password, digests }), {
      mode: 0o600,
    });
    console.log("1 the old platform holds five documents of two people");
  },

  async frozen() {
    const call = await old("alice", state().password);
    await call("workspace");
    await assert.rejects(put(call, "太晚了.txt", "x"), /503.*唯讀/);
    console.log("2 while it is read-only, people can look but not change");
  },

  /** One file with other content, and one person who should not see it. */
  async damage() {
    const version = (name) =>
      sql(
        `select v.id from versions v join documents d on d.id = v.document_id where d.name = '${name}' order by v.number limit 1`,
      );
    const [spec, notes] = [version("產品規格.docx"), version("型錄.pdf")];
    const key = sql(`select object_key from versions where id = '${spec}'`);
    sql(
      `update versions set object_key = (select object_key from versions where id = '${notes}') where id = '${spec}'`,
    );
    sql(`insert into grants (id, space_id, document_id, kind, principal_id, role)
      select gen_random_uuid(), d.space_id, d.id, 0, p.id, 1 from documents d, people p where d.name = '私人筆記.txt' and p.login = 'boss'`);
    writeFileSync(STATE, JSON.stringify({ ...state(), spec, key }), {
      mode: 0o600,
    });
  },

  async damaged(said) {
    const text = readFileSync(said, "utf8");
    assert.match(text, /「產品規格\.docx」.*內容和原本不同/);
    assert.match(text, /boss：「私人筆記\.txt」/);
    assert.match(text, /核對沒有通過/);
    const { spec, key } = state();
    sql(`update versions set object_key = '${key}' where id = '${spec}'`);
    sql(
      "delete from grants g using documents d, people p where g.document_id = d.id and p.id = g.principal_id and d.name = '私人筆記.txt' and p.login = 'boss'",
    );
    console.log("4 a changed file and a reader too many are both found");
  },

  async moved() {
    const { digests } = state();
    const admin = await client(BASE_URL, ADMIN_LOGIN, ADMIN_PASSWORD);
    const { items } = await admin("GET", "/api/admin/people");
    const enter = async (login) => {
      const { id, revision } = items.find((p) => p.login === login);
      const [first, next] = [
        randomBytes(18).toString("base64url"),
        randomBytes(18).toString("base64url"),
      ];
      const at = "/api/admin/people/" + id;
      await admin("PATCH", at, { password: first }, revision);
      const call = await client(BASE_URL, login, first);
      await call("POST", "/api/auth/password", { current: first, next });
      return call;
    };
    const list = async (call) => (await call("GET", "/api/documents")).items;
    const alice = await enter("alice");
    const mine = await list(alice);
    assert.deepEqual(
      mine.map((d) => d.name).sort(),
      Object.keys(digests).sort(),
    );
    for (const { id, name } of mine) {
      const { versions } = await alice("GET", "/api/documents/" + id);
      const got = [];
      for (const v of [...versions].reverse()) {
        const { url } = await alice("POST", `/api/versions/${v.id}/download`, {
          purpose: "遷移演練",
        });
        got.push(sha256(await alice.raw("GET", url)));
      }
      assert.deepEqual(got, digests[name], name);
    }
    // The old share was for one version. A share here covers later ones too, so the owner decides again.
    const boss = await enter("boss");
    assert.deepEqual(await list(boss), []);
    const { id } = mine.find((d) => d.name === "研發規範.txt");
    await alice("POST", `/api/documents/${id}/shares`, {
      kind: "Person",
      principalId: items.find((p) => p.login === "boss").id,
      role: "Viewer",
    });
    assert.deepEqual(
      (await list(boss)).map((d) => d.name),
      ["研發規範.txt"],
    );
    // Previews are not in the package. The engine makes them when it has nothing else to do.
    const waiting = "select count(*) from jobs where state <> 2";
    await until(() => sql(waiting) === "0", "previews and search data", 120);
    const found = await alice(
      "GET",
      "/api/search?q=" + encodeURIComponent("每兩週例會"),
    );
    assert.match(JSON.stringify(found), /研發規範\.txt/);
    console.log("5 people sign in, find, read and download what they had");
  },

  async back() {
    const call = await old("alice", state().password);
    await put(call, "切回之後.txt", "還可以繼續使用。");
    console.log("6 the old platform can take over again, nothing was lost");
  },
};

steps[process.argv[2]](...process.argv.slice(3)).catch((e) => {
  console.error(e);
  process.exit(1);
});
