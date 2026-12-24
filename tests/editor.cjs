// Several people in the real online editor, while parts of the platform disappear. Run through failover.sh.
const assert = require("node:assert/strict");
const { spawnSync } = require("node:child_process");
const http = require("node:http");
const { readFileSync } = require("node:fs");
const {
  BASE_URL,
  container,
  docker,
  healthy,
  pause,
  until,
} = require("./containers.cjs");
const { launch, office, openEditor } = require("./editor-page.cjs");
const { client, enter, join, seed } = require("./platform-stack.cjs");

const { ADMIN_LOGIN, ADMIN_PASSWORD, EDITOR_URL, PLATFORM_ENV } = process.env;
const PROJECT = process.env.PLATFORM_PROJECT;

(async () => {
  const admin = { login: ADMIN_LOGIN, password: ADMIN_PASSWORD };
  const people = await seed(BASE_URL, admin);
  const root = await client(BASE_URL, admin.login, admin.password);
  const boss = await enter(BASE_URL, people.fin);
  const writer = await join(
    ...[BASE_URL, root, people, "editor", "周雅婷", boss.space],
  );
  const { call } = boss;
  const { available, file, newest, text } = await office(boss);

  const browser = await launch();
  const tokens = [];
  const open = async (person, id) => {
    const place = await openEditor(browser, person, id);
    tokens.push(place.token);
    return place;
  };
  const savedAt = async (id) =>
    (await call("GET", `/api/documents/${id}/editors`))?.savedAt;

  // 11. A server disappears while two people write. Nobody has to open the file again.
  const plan = await file("年度計畫.docx", "一、目標");
  const [one, two] = [await open(boss, plan), await open(writer, plan)];
  await one.focus();
  await one.type("惠如在停機前寫的");
  docker("kill", container("api1"));
  await two.focus();
  await two.type("雅婷在停機後寫的");
  const before = await savedAt(plan);
  await two.save();
  await until(
    async () => (await savedAt(plan)) !== before,
    "a save through the other server",
  );
  docker("start", container("api1"));
  await healthy("api1");
  docker("kill", container("api2"));
  await one.focus();
  await one.type("惠如最後寫的");
  await one.leave();
  await two.leave();
  await available(plan, 2);
  const written = await text(plan);
  for (const line of [
    "一、目標",
    "惠如在停機前寫的",
    "雅婷在停機後寫的",
    "惠如最後寫的",
  ])
    assert.ok(written.includes(line), written);
  assert.equal((await newest(plan)).editors.length, 2);
  docker("start", container("api2"));
  await healthy("api2");
  console.log("11 two people's text survives a lost server");

  // 12. The editor itself disappears.
  const report = await file("月報.docx", "十二月");
  const three = await open(writer, report);
  const opened = await savedAt(report);
  await three.focus();
  await three.type("已經儲存的一段");
  await three.save();
  await until(async () => (await savedAt(report)) !== opened, "a save");
  docker("kill", container("office"));
  await assert.rejects(
    call("POST", `/api/documents/${report}/edit`),
    /503.*editor_down/s,
  );
  await three.leave();
  await available(report, 2);
  assert.match(await text(report), /已經儲存的一段/);
  await call("POST", `/api/documents/${report}/checkout`);
  await call("DELETE", `/api/documents/${report}/checkout`);
  console.log(
    "12 saved text survives the editor, and checking out still works",
  );

  // 13. What the gate passes on. A stand-in answers in the editor's place and shows what it received.
  const standIn = PROJECT + "-stand-in";
  docker(
    ...["run", "-d", "--rm", "--name", standIn, "--network-alias", "office"],
    ...["--network", PROJECT + "_editing", "--entrypoint", "python"],
    ...["tracecase-engine:local", "-c"],
    `import http.server
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200); self.send_header("Set-Cookie", "tracecase=stolen"); self.end_headers()
        self.wfile.write((self.path + "\\n" + str(self.headers)).encode())
http.server.HTTPServer(("", 9980), H).serve_forever()`,
  );
  try {
    // Sends the address exactly as written, which fetch would tidy up first.
    const ask = (path) =>
      new Promise((resolve, reject) =>
        http
          .get(
            EDITOR_URL,
            { path, headers: { Cookie: "tracecase=secret" } },
            async (r) => {
              let body = "";
              for await (const part of r) body += part;
              resolve({ status: r.statusCode, headers: r.headers, body });
            },
          )
          .on("error", reject),
      );
    const page = "/browser/abc/cool.html";
    await until(async () => (await ask(page)).status === 200, "the stand-in");
    const answer = await ask(page);
    assert.doesNotMatch(answer.body, /secret/i);
    assert.equal(answer.headers["set-cookie"], undefined);
    const socket = "/cool/http%3A%2F%2Fgate%3A8082%2Fwopi%2Ffiles%2F1/ws";
    for (const path of ["/hosting/capabilities", socket])
      assert.equal((await ask(path)).status, 200, path);
    for (const path of [
      "/cool/adminws",
      "/cool/%61dminws",
      "/cool//adminws",
      "/cool/x/../adminws",
      "/browser/abc/admin/admin.html",
      "/browser/abc/x/../admin/admin.html",
      "/cool/convert-to/pdf",
      "/cool/convert-to/ws",
      "/hosting/discovery",
      "/wopi/files/1",
      "/",
    ])
      assert.equal((await ask(path)).status, 404, path);
  } finally {
    docker("rm", "-f", standIn);
  }
  docker("start", container("office"));
  let action;
  await until(async () => {
    const again = call("POST", `/api/documents/${report}/edit`);
    return (action = (await again.catch(() => null))?.action);
  }, "the editor to return");
  const rules = (await fetch(action)).headers.get("content-security-policy");
  assert.match(rules, new RegExp(`frame-ancestors[^;]* ${BASE_URL}(;|$| )`));
  console.log("13 the gate keeps the sign-in and the administration to itself");

  // 14. The editor has no tools inside, so another container looks out of its network.
  const look = (code) =>
    docker(
      ...["run", "--rm", "--network", "container:" + container("office")],
      ...["--entrypoint", "python", "tracecase-engine:local", "-c", code],
    );
  // Two seconds each when nothing answers, so all at once.
  const reached = (places) =>
    look(`import socket, concurrent.futures as f
def reach(place):
    try:
        socket.create_connection(tuple(place), 3).close(); return str(place)
    except OSError: return ""
print("".join(f.ThreadPoolExecutor(40).map(reach, ${JSON.stringify(places)})))`);
  assert.equal(reached([["gate", 8082]]), "['gate', 8082]");
  const places = [["1.1.1.1", 443]];
  for (const [service, ...ports] of [
    ["postgres", 5432],
    ["objects", 9000],
    ["api1", 8080, 8081, 8082],
    ["api2", 8080, 8081, 8082],
    ["proxy", 8080],
    ["tsa", 8318],
  ]) {
    const addresses = docker(
      ...["inspect", "-f"],
      "{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}",
      container(service),
    ).split(" ");
    assert.ok(addresses[0], service);
    for (const host of [service, ...addresses])
      for (const port of ports) places.push([host, port]);
  }
  assert.equal(reached(places), "");
  const behind = look(`import http.client
for path in ("/api/me", "/internal/jobs/claim", "/health/ready", "/wopi/../api/me"):
    c = http.client.HTTPConnection("gate", 8082); c.request("GET", path); print(c.getresponse().status)`);
  assert.equal(behind, "404\n404\n404\n404");
  const about = docker("inspect", container("office"));
  assert.deepEqual(JSON.parse(about)[0].Mounts, []);
  for (const line of readFileSync(PLATFORM_ENV, "utf8").trim().split("\n"))
    assert.ok(!about.includes(line.split("=")[1]), line.split("=")[0]);
  const logs = ["office", "gate"]
    .map((s) =>
      spawnSync("docker", ["logs", container(s)], { encoding: "utf8" }),
    )
    .map((r) => r.stdout + r.stderr)
    .join("");
  for (const token of tokens)
    assert.ok(!logs.includes(token), "A token is in the logs");
  console.log("14 the editor is isolated and knows no secrets");
  process.exit(); // Closing Chrome may wait for its own updater.
})().catch((error) => {
  console.error(error);
  process.exit(1);
});
