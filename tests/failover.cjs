// Failures the platform must survive. Run through failover.sh, which starts the platform.
const assert = require("node:assert/strict");
const { createHash, randomBytes } = require("node:crypto");
const { writeFileSync } = require("node:fs");
const path = require("node:path");
const {
  client,
  enter,
  join,
  pdf,
  pdfsig,
  seed,
} = require("./platform-stack.cjs");

const {
  BASE_URL,
  container,
  docker,
  healthy,
  pause,
  until,
} = require("./containers.cjs");

const { ADMIN_LOGIN, ADMIN_PASSWORD, SIGNING_KEYS } = process.env;
const sha256 = (data) => createHash("sha256").update(data).digest("hex");

(async () => {
  const admin = { login: ADMIN_LOGIN, password: ADMIN_PASSWORD };
  const people = await seed(BASE_URL, admin);
  const { call } = await enter(BASE_URL, people.fin);
  const space = (await call("GET", "/api/spaces")).find(
    (s) => s.name === people.fin.space,
  );

  // Sends the file piece by piece. Nothing here tries again: the entrance has to hide the failure.
  const upload = async (name, body, between = () => {}) => {
    const ticket = await call("POST", "/api/uploads", {
      spaceId: space.id,
      name,
      size: body.length,
    });
    const count = Math.ceil(body.length / ticket.chunkSize);
    for (let n = 1; n <= count; n++) {
      const part = body.subarray(
        (n - 1) * ticket.chunkSize,
        n * ticket.chunkSize,
      );
      const sent = call.raw(
        "PUT",
        `/api/uploads/${ticket.id}/chunks/${n}`,
        part,
      );
      await between(n);
      await sent;
    }
    return call("POST", `/api/uploads/${ticket.id}/complete`, {
      sha256: sha256(body),
    });
  };
  const current = async (id) =>
    (await call("GET", `/api/documents/${id}`)).versions[0];

  // 1 and 2. A server disappears in the middle of a 40 MiB upload.
  const big = randomBytes(40 * 1024 * 1024);
  const { documentId: bigId } = await upload("監視畫面.bin", big, (n) => {
    if (n === 3) docker("kill", container("api1"));
  });
  await until(
    async () => (await current(bigId)).safety !== "Checking",
    "the engine to read the large file",
  );
  // The engine hashes what storage holds. A difference would read hash_mismatch.
  const stored = await current(bigId);
  assert.equal(stored.reason, "opaque");
  assert.equal(stored.sha256, sha256(big));
  console.log("1 upload survives a lost server");
  assert.equal((await call("GET", "/api/me")).name, people.fin.name);
  console.log("2 still signed in");

  // 3. The first server returns and the second one stops.
  const text = Buffer.from(
    "第 1 條 出差人員應於返回後七日內檢附單據辦理核銷。",
  );
  const { documentId } = await upload("差旅費管理辦法.txt", text);
  await until(
    async () => (await current(documentId)).safety === "Available",
    "inspection",
  );
  docker("start", container("api1"));
  await healthy("api1");
  docker("stop", "-t", "3", container("api2"));
  // The entrance drops the lost server from its list a few seconds later. Nobody may notice that either.
  const end = Date.now() + 7000;
  await Promise.all(
    Array.from({ length: 6 }, async () => {
      while (Date.now() < end) {
        await call("GET", "/api/me");
        await pause(0.05);
      }
    }),
  );
  const list = await call("GET", `/api/documents?spaceId=${space.id}`);
  assert.equal(list.items.length, 2);
  const { url } = await call(
    "POST",
    `/api/versions/${(await current(documentId)).id}/download`,
    {},
  );
  assert.deepEqual(await call.raw("GET", url), text);
  docker("start", container("api2"));
  await healthy("api2");
  console.log("3 list and download with the other server");

  // 4. Without the engine a file waits. It never opens unchecked.
  docker("kill", container("engine"));
  const { documentId: waiting } = await upload(
    "會議紀錄.txt",
    Buffer.from("下次會議 1 月 8 日"),
  );
  await pause(4);
  assert.equal((await current(waiting)).safety, "Checking");
  docker("start", container("engine"));
  await until(
    async () => (await current(waiting)).safety === "Available",
    "inspection after the engine returned",
  );
  console.log("4 inspection waits for the engine");

  // 5. The engine's address is not reachable from outside.
  const claim = await fetch(BASE_URL + "/internal/jobs/claim", {
    method: "POST",
    headers: { "X-TraceCase": "1", "Content-Type": "application/json" },
    body: "{}",
  });
  assert.equal(claim.status, 404);
  console.log("5 internal address closed");

  // 6. The engine reaches the core and nothing else, by name or by number.
  const reach = (host, port) =>
    docker(
      ...["exec", container("engine"), "python", "-c"],
      `import socket
try:
    socket.create_connection((${JSON.stringify(host)}, ${port}), 2).close(); print("open")
except OSError: print("closed")`,
    );
  assert.equal(reach("core", 8081), "open");
  for (const [service, port] of [
    ["postgres", 5432],
    ["objects", 9000],
  ]) {
    const addresses = docker(
      ...[
        "inspect",
        "-f",
        "{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}",
      ],
      container(service),
    ).split(" ");
    assert.ok(addresses[0]);
    for (const host of [service, ...addresses])
      assert.equal(
        reach(host, port),
        "closed",
        `engine reached ${service} at ${host}`,
      );
  }
  assert.equal(reach("1.1.1.1", 443), "closed");
  console.log("6 engine is isolated");

  // 7. Approved, but no trusted time. The case waits, and nobody has to approve again.
  const boss = people.fin;
  const root = await client(BASE_URL, admin.login, admin.password);
  const writer = await join(
    BASE_URL,
    root,
    people,
    "writer",
    "周雅婷",
    boss.space,
  );
  const sql = (query) =>
    docker(
      ...["exec", container("postgres"), "psql", "-U", "postgres"],
      ...["-d", "tracecase", "-Atc", query],
    );
  const types = await call("GET", "/api/document-types");
  const notice = async (name) => {
    const { documentId, versionId } = await upload(
      name,
      pdf("Closed on Friday."),
    );
    await until(
      async () => (await current(documentId)).safety === "Available",
      name,
    );
    const at = "/api/documents/" + documentId;
    const { revision, responsible } = await call("GET", at);
    const typeId = types.find((t) => t.name === "公告").id;
    const change = { name, responsibleId: responsible.id, typeId };
    await call("PATCH", at, change, revision);
    return { documentId, versionId };
  };
  const submit = async ({ versionId }) => {
    const input = { kind: "Publish", versionId, reason: "週五停電" };
    return (await writer.call("POST", "/api/approvals", input)).id;
  };
  const state = async (id) => (await call("GET", "/api/approvals/" + id)).state;
  const approve = async (id) => {
    await until(async () => (await state(id)) === "Open", "the final PDF");
    await call("POST", "/api/auth/confirm", { password: boss.password });
    await call("POST", `/api/approvals/${id}/approve`, {});
  };
  const signedOnce = async ({ documentId, versionId }, id) => {
    await until(async () => (await state(id)) === "Done", "the signature", 90);
    assert.equal((await current(documentId)).stage, "Effective");
    const { url } = await call("POST", `/api/versions/${versionId}/signed`, {});
    writeFileSync(
      path.join(SIGNING_KEYS, "signed.pdf"),
      await call.raw("GET", url),
    );
    const report = pdfsig(SIGNING_KEYS, "signed.pdf");
    assert.match(report, /Signature is Valid/);
    assert.match(report, /Certificate is Trusted/);
    assert.equal(report.match(/^Signature #/gm).length, 1);
    const times = `select count(*) from audit_events where action = 'approval.sign' and detail->>'approval' = '${id}'`;
    assert.equal(sql(times), "1");
  };
  const [first, second, third] = [
    await notice("停電公告.pdf"),
    await notice("停水公告.pdf"),
    await notice("消防演練公告.pdf"),
  ];
  docker("stop", "-t", "1", container("tsa"));
  const one = await submit(first);
  await approve(one);
  await until(
    async () => (await call("GET", "/api/approvals/" + one)).problem,
    "the page to say why it waits",
  );
  assert.equal(await state(one), "Signing");
  assert.equal((await current(first.documentId)).stage, "InReview");
  docker("start", container("tsa"));
  await signedOnce(first, one);
  console.log("7 signing waits for the time-stamping service");

  // 8. The server that is signing disappears. The time-stamping service hangs, so the moment is certain.
  docker("pause", container("tsa"));
  docker("stop", "-t", "3", container("api1"));
  const two = await submit(second);
  await approve(two);
  const signing = `select count(*) from jobs where approval_id = '${two}' and kind = 6 and state = 1`;
  await until(() => sql(signing) === "1", "api2 to start signing");
  docker("kill", container("api2"));
  assert.equal(sql(signing), "1");
  docker("unpause", container("tsa"));
  docker("start", container("api1"));
  await healthy("api1");
  // Another server takes over when the lease has run out. Two minutes are not worth waiting for here.
  sql(
    `update jobs set lease_until = now() where approval_id = '${two}' and state = 1`,
  );
  await signedOnce(second, two);
  docker("start", container("api2"));
  await healthy("api2");
  console.log("8 another server finishes the signature");

  // 9. The engine prepares the file but can never sign it.
  const found = docker(
    ...["exec", container("engine"), "sh", "-c"],
    "ls -A /run/secrets 2>/dev/null; env | grep -i sign | grep -v ^TRACECASE_SIGN_FONT=; find / -xdev -name '*.p12' 2>/dev/null; find / -xdev -name 'tsa.*' 2>/dev/null; true",
  );
  assert.equal(found, "");
  assert.equal(reach("tsa", 8318), "closed");
  const place = "{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}";
  const address = docker("inspect", "-f", place, container("tsa")).trim();
  assert.ok(address);
  assert.equal(reach(address, 8318), "closed");
  assert.match(
    docker("exec", container("api1"), "ls", "/run/secrets"),
    /company\.p12/,
  );
  console.log("9 engine has no key and no trusted time");

  // 10. An open page hears about new cases, whichever server is left.
  let heard = 0;
  let shown = [];
  let listening = true;
  const listen = async () => {
    while (listening) {
      try {
        const events = await call.open("/api/events");
        for await (const part of events.body)
          if (/data: change/.test(Buffer.from(part).toString())) {
            // Like the page: a message only says "look again", and the first one comes with every connection.
            shown = (await call("GET", "/api/notices")).items;
            heard++;
          }
      } catch {
        // The browser connects again as well.
      }
      await pause(0.5);
    }
  };
  void listen();
  await until(() => heard > 0, "the event stream");
  docker("kill", container("api1"));
  await pause(2);
  const three = await submit(third);
  await until(
    () => shown.some((n) => n.approvalId === three && n.kind === "YourTurn"),
    "the page to hear of the case",
  );
  listening = false;
  docker("start", container("api1"));
  await healthy("api1");
  console.log("10 notices arrive through the other server");

  // 11. A server disappears while it destroys a document. Storage hangs, so the moment is certain.
  const keeper = await join(
    ...[BASE_URL, root, people, "keeper", "吳建宏", people.ga.space],
    ["Records", "Audit"],
  );
  const old = await upload("舊表單.txt", Buffer.from("已經停用的表單"));
  await until(
    async () => (await current(old.documentId)).safety === "Available",
    "inspection of the old form",
  );
  // Reads the disk of the storage service from beside it.
  const files = (version) =>
    docker(
      ...["run", "--rm", "--network", "none", "--entrypoint", "find"],
      ...["--volumes-from", container("objects") + ":ro"],
      ...["tracecase-platform-postgres:local", "/data"],
      ...["-path", `*${version.replaceAll("-", "")}*`, "-type", "f"],
    );
  assert.notEqual(files(old.versionId), "");
  await call("DELETE", "/api/documents/" + old.documentId);
  sql(
    `update documents set deleted_at = now() - interval '40 days' where id = '${old.documentId}'`,
  );
  const { id: ending } = await call(
    "POST",
    `/api/documents/${old.documentId}/destroy`,
    { note: "表單已停用" },
  );
  docker("stop", "-t", "3", container("api1"));
  docker("pause", container("objects"));
  const { password } = keeper;
  await keeper.call("POST", "/api/auth/confirm", { password });
  await keeper.call("POST", `/api/approvals/${ending}/approve`, {});
  const erasing = `select count(*) from jobs j join documents d on d.destroyed_at is not null and d.id = '${old.documentId}' where j.approval_id = '${ending}' and j.kind = 9 and j.state = 1`;
  await until(() => sql(erasing) === "1", "api2 to start destroying");
  docker("kill", container("api2"));
  assert.equal(sql(erasing), "1");
  docker("unpause", container("objects"));
  assert.notEqual(files(old.versionId), "");
  docker("start", container("api1"));
  await healthy("api1");
  sql(
    `update jobs set lease_until = now() where approval_id = '${ending}' and state = 1`,
  );
  await until(async () => (await state(ending)) === "Done", "the end", 90);
  assert.equal(files(old.versionId), "");
  const proof = `select count(*) from destruction_certificates where approval_id = '${ending}'`;
  assert.equal(sql(proof), "1");
  const once = `select count(*) from audit_events where action = 'document.destroy' and document_id = '${old.documentId}'`;
  assert.equal(sql(once), "1");
  console.log("11 another server finishes destroying a document");

  // 12. Two servers took turns writing the log. A new daily summary reads all of it again and finds nothing wrong.
  const before = await keeper.call("GET", "/api/audit/chain");
  assert.equal(before.problems, 0);
  sql(
    "set session_replication_role = replica; delete from audit_seals", // Tomorrow, as far as the platform knows.
  );
  docker("start", container("api2")); // A server looks for missing summaries when it starts.
  await healthy("api2");
  let after;
  await until(async () => {
    after = await keeper.call("GET", "/api/audit/chain");
    return after.position > before.position;
  }, "the next daily summary");
  assert.equal(after.problems, 0);
  assert.equal(after.signed, true);
  assert.equal(
    sql("select max(position) = count(*) from audit_links"),
    "t",
    "The chain has gaps",
  );
  console.log("12 the log is whole after every change of server");
  process.exit(); // The event stream is still open.
})().catch((error) => {
  console.error(error);
  process.exit(1);
});
