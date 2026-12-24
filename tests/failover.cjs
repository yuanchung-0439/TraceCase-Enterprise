// Six failures the platform must survive. Run through failover.sh, which starts the platform.
const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const { createHash, randomBytes } = require("node:crypto");
const { client, seed } = require("./platform-stack.cjs");

const { BASE_URL, ADMIN_LOGIN, ADMIN_PASSWORD, PLATFORM_PROJECT } = process.env;
const docker = (...args) =>
  execFileSync("docker", args, { encoding: "utf8" }).trim();
const container = (service) =>
  docker(
    ...[
      "ps",
      "-aq",
      "--filter",
      "label=com.docker.compose.project=" + PLATFORM_PROJECT,
    ],
    ...["--filter", "label=com.docker.compose.service=" + service],
  ).split("\n")[0];
const pause = (seconds) => new Promise((r) => setTimeout(r, seconds * 1000));
async function until(check, what, seconds = 60) {
  for (let i = 0; i < seconds * 2; i++) {
    if (await check()) return;
    await pause(0.5);
  }
  throw Error("Waited too long: " + what);
}
const healthy = (service) =>
  until(
    () =>
      docker(
        "inspect",
        "-f",
        "{{.State.Health.Status}}",
        container(service),
      ) === "healthy",
    service,
  );
const sha256 = (data) => createHash("sha256").update(data).digest("hex");

(async () => {
  const people = await seed(BASE_URL, {
    login: ADMIN_LOGIN,
    password: ADMIN_PASSWORD,
  });
  const call = await client(BASE_URL, people.fin.login, people.fin.password);
  await call("POST", "/api/auth/password", {
    current: people.fin.password,
    next: people.fin.next,
  });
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
})().catch((error) => {
  console.error(error);
  process.exit(1);
});
