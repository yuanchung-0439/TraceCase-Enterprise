// The two halves of the recovery drill. Run through recovery.sh, which loses the platform in between.
const assert = require("node:assert/strict");
const { createHash } = require("node:crypto");
const { readFileSync, writeFileSync } = require("node:fs");
const path = require("node:path");
const {
  client,
  docx,
  enter,
  join,
  pdf,
  pdfsig,
  seed,
} = require("./platform-stack.cjs");
const { BASE_URL, container, docker, until } = require("./containers.cjs");

const { ADMIN_LOGIN, ADMIN_PASSWORD, RESTORED_IN, SIGNING_KEYS, STATE } =
  process.env;
const sha256 = (data) => createHash("sha256").update(data).digest("hex");
const backUp = () =>
  docker(
    ...["exec", container("backup"), "dotnet", "TraceCase.Api.dll"],
    ...["backup", "/backup"],
  );

const sql = (query) =>
  docker(
    ...["exec", container("postgres"), "psql", "-U", "postgres"],
    ...["-d", "tracecase", "-Atc", query],
  );

/** What a person gets when they download the document. */
async function read(call, { documentId, versionId, signed }) {
  const { url } = await call(
    "POST",
    `/api/versions/${versionId}/${signed ? "signed" : "download"}`,
    { purpose: "復原演練" },
  );
  const body = await call.raw("GET", url);
  if (signed) {
    writeFileSync(path.join(SIGNING_KEYS, "signed.pdf"), body);
    assert.match(pdfsig(SIGNING_KEYS, "signed.pdf"), /Signature is Valid/);
  }
  const { name, versions } = await call("GET", "/api/documents/" + documentId);
  return { name, level: versions[0].level, sha256: sha256(body) };
}

async function before() {
  const admin = { login: ADMIN_LOGIN, password: ADMIN_PASSWORD };
  const people = await seed(BASE_URL, admin);
  const boss = await enter(BASE_URL, people.fin);
  const { call } = boss;
  const root = await client(BASE_URL, admin.login, admin.password);
  const writer = await join(
    ...[BASE_URL, root, people, "writer", "周雅婷", boss.space],
  );
  const space = (await call("GET", "/api/spaces")).find(
    (s) => s.name === boss.space,
  );
  const upload = async (name, body, level) => {
    const ticket = await call("POST", "/api/uploads", {
      ...{ spaceId: space.id, name, size: body.length, level },
    });
    for (let n = 0; n * ticket.chunkSize < body.length; n++)
      await call.raw(
        "PUT",
        `/api/uploads/${ticket.id}/chunks/${n + 1}`,
        body.subarray(n * ticket.chunkSize, (n + 1) * ticket.chunkSize),
      );
    const made = await call("POST", `/api/uploads/${ticket.id}/complete`, {
      sha256: sha256(body),
    });
    const at = "/api/documents/" + made.documentId;
    await until(async () => {
      const { safety, reason } = (await call("GET", at)).versions[0];
      if (safety !== "Checking") assert.equal(safety, "Available", reason);
      return safety === "Available";
    }, name);
    return { documentId: made.documentId, versionId: made.versionId };
  };

  const kept = [
    await upload(
      "差旅費管理辦法.txt",
      Buffer.from("出差人員應於返回後七日內核銷。"),
    ),
    await upload("年度預算.docx", docx("年度預算草案"), "L3"),
    await upload("大型附件.txt", Buffer.from("預算明細\n".repeat(500_000))),
  ];
  const notice = await upload("停電公告.pdf", pdf("Closed on Friday."));
  const at = "/api/documents/" + notice.documentId;
  const { revision, responsible } = await call("GET", at);
  const type = (await call("GET", "/api/document-types")).find(
    (t) => t.name === "公告",
  );
  await call(
    "PATCH",
    at,
    { name: "停電公告.pdf", responsibleId: responsible.id, typeId: type.id },
    revision,
  );
  const { id } = await writer.call("POST", "/api/approvals", {
    ...{ kind: "Publish", versionId: notice.versionId, reason: "週五停電" },
  });
  const state = async () => (await call("GET", "/api/approvals/" + id)).state;
  await until(async () => (await state()) === "Open", "the final PDF");
  await call("POST", "/api/auth/confirm", { password: boss.password });
  await call("POST", `/api/approvals/${id}/approve`, {});
  await until(async () => (await state()) === "Done", "the signature", 90);
  kept.push({ ...notice, signed: true });

  // Both happen within a minute: the signature gets what proves it for years, and the events join the audit chain.
  const settled = `select (select count(*) from renditions where long_term_at is not null) = 1
    and exists (select from audit_links l join audit_events e on e.id = l.event_id where e.action = 'approval.sign')`;
  await until(() => sql(settled) === "t", "the evidence", 100);

  // The full copy was made when the platform started, so everything above is only in the database log.
  const copied = () => {
    try {
      docker("exec", container("base"), "test", "-f", "/backup/base/last");
      return true;
    } catch {
      return false;
    }
  };
  await until(copied, "the first copy of the database");
  backUp();
  const documents = [];
  for (const one of kept)
    documents.push({ ...one, expect: await read(call, one) });
  const late = await upload("最後一刻.txt", Buffer.from("備份之後才上傳"));
  const { login, password } = boss;
  writeFileSync(
    STATE,
    JSON.stringify({ login, password, documents, late, lostAt: Date.now() }),
    { mode: 0o600 },
  );
  console.log("1 four documents, one of them signed, are in the backup");
}

async function after() {
  const { login, password, documents, late, lostAt } = JSON.parse(
    readFileSync(STATE),
  );
  const call = await client(BASE_URL, login, password);
  console.log("3 people sign in with their own passwords");
  for (const one of documents)
    assert.deepEqual(await read(call, one), one.expect);
  console.log("4 every document reads as before, and the signature is valid");
  await assert.rejects(call("GET", "/api/documents/" + late.documentId), /404/);
  assert.equal(sql("select current_setting('archive_mode')"), "off");
  const restored = Number(
    sql("select extract(epoch from max(started_at)) * 1000 from backup_runs"),
  );
  // The restored platform works, not only its past.
  const space = (await call("GET", "/api/spaces"))[0];
  assert.ok(space);
  console.log(
    `5 lost the last ${Math.round((lostAt - restored) / 1000)} s, back after ${RESTORED_IN} s`,
  );
}

(process.argv[2] === "before" ? before() : after()).catch((e) => {
  console.error(e);
  process.exit(1);
});
