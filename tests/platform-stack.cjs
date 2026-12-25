// Starts the whole platform for browser tests: throwaway PostgreSQL and storage in Docker,
// the C# service and the Python engine as local processes. Everything is removed afterwards.
const { spawn, spawnSync, execFileSync } = require("node:child_process");
const { randomBytes } = require("node:crypto");
const {
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync,
} = require("node:fs");
const http = require("node:http");
const { createServer } = require("node:net");
const { tmpdir } = require("node:os");
const path = require("node:path");

const ROOT = path.join(__dirname, "..");
// macOS comes with LibreSSL, which signs timestamps with SHA-1. The engine rightly refuses those.
const BREW = "/opt/homebrew/bin/openssl";
const OPENSSL = process.env.OPENSSL || (existsSync(BREW) ? BREW : "openssl");
const MINIO =
  "cgr.dev/chainguard/minio@sha256:e3f3dae77e33e315e56da348d614832c226cd3a8a9600e0b6eb65c083ec5f666";
const docker = (...args) =>
  execFileSync("docker", args, { encoding: "utf8", stdio: "pipe" }).trim();
const secret = (exports.secret = () => randomBytes(18).toString("base64url"));

async function until(check, what, seconds = 60) {
  for (let i = 0; i < seconds * 4; i++) {
    // The check may throw at once or later. Either way it is not ready yet.
    if (await (async () => check())().catch(() => false)) return;
    await new Promise((r) => setTimeout(r, 250));
  }
  throw Error(what + " did not start");
}
const freePort = () =>
  new Promise((resolve) => {
    const s = createServer().listen(0, "127.0.0.1", () => {
      const { port } = s.address();
      s.close(() => resolve(port));
    });
  });

exports.until = until;

/** Chrome may start its own updater, and closing would wait minutes for that. Playwright ends the browser when we exit. */
exports.close = (browser) =>
  Promise.race([browser?.close(), new Promise((r) => setTimeout(r, 5000))]);
exports.OPENSSL = OPENSSL;

/** extra(origin) gives more settings for the service. */
exports.start = async (extra = () => ({})) => {
  const name = "tc-ui-" + randomBytes(4).toString("hex");
  const [db, store] = [name + "-db", name + "-store"];
  const [databasePassword, storePassword, token] = [
    secret(),
    secret(),
    secret(),
  ];
  const children = [];
  const python = process.env.PYTHON || "python";
  const keys = mkdtempSync(path.join(tmpdir(), "tc-keys-"));
  let lists;
  const stop = () => {
    lists?.close();
    for (const child of children) child.kill("SIGKILL"); // Nothing here is worth a slow, orderly stop.
    spawnSync("docker", ["rm", "-f", "-v", db, store], { stdio: "ignore" });
    rmSync(keys, { recursive: true, force: true });
  };
  try {
    docker(
      ...["run", "-d", "--name", db, "-p", "127.0.0.1::5432"],
      ...["-e", "POSTGRES_PASSWORD=" + databasePassword, "postgres:16-alpine"],
    );
    docker(
      ...["run", "-d", "--name", store, "-p", "127.0.0.1::9000"],
      ...["-e", "MINIO_ROOT_USER=tracecase"],
      ...["-e", "MINIO_ROOT_PASSWORD=" + storePassword],
      ...[MINIO, "server", "/tmp/data"],
    );
    const port = (c, p) => docker("port", c, p).split("\n")[0].split(":").pop();
    const storeUrl = "http://127.0.0.1:" + port(store, "9000");
    const [web, engine, time] = [
      await freePort(),
      await freePort(),
      await freePort(),
    ];
    // Certificates without legal value, and a time-stamping service that uses them.
    execFileSync(path.join(ROOT, "deploy/dev-signing.sh"), [keys]);
    const font = path.join(keys, "sign.otf");
    execFileSync(python, [path.join(__dirname, "sign_font.py"), font], {
      stdio: "pipe",
    });
    children.push(
      spawn(python, [path.join(ROOT, "deploy/dev-tsa/tsa.py")], {
        env: {
          ...process.env,
          TSA_KEYS: keys,
          OPENSSL,
          TSA_HOST: "127.0.0.1",
          TSA_PORT: String(time),
        },
        stdio: "inherit",
      }),
    );
    // Another authority issues cards to people, and publishes which ones were revoked.
    lists = http
      .createServer((_, answer) =>
        answer.end(readFileSync(path.join(keys, "people.crl"))),
      )
      .listen(0, "127.0.0.1");
    await new Promise((ready) => lists.on("listening", ready));
    const card = (...args) =>
      execFileSync(
        python,
        ["-W", "ignore", path.join(__dirname, "card.py"), ...args],
        {
          encoding: "utf8",
          env: { ...process.env, PYTHONPATH: ROOT },
        },
      );
    card("authority", keys, `http://127.0.0.1:${lists.address().port}/`);
    const env = {
      ...process.env,
      Signing__PersonalRootsPath: path.join(keys, "people.pem"),
      ConnectionStrings__Main: `Host=127.0.0.1;Port=${port(db, "5432")};Database=postgres;Username=postgres;Password=${databasePassword}`,
      Storage__Endpoint: storeUrl,
      Storage__AccessKey: "tracecase",
      Storage__SecretKey: storePassword,
      Storage__CreateBuckets: "true",
      Engine__Port: String(engine),
      Engine__Token: token,
      Signing__Pkcs12Path: path.join(keys, "company.p12"),
      Signing__Pkcs12Password: "",
      Signing__RootsPath: path.join(keys, "root.pem"),
      Signing__TimestampUrl: "http://127.0.0.1:" + time,
      Signing__Notice: "測試憑證，不具效力",
      External__Enabled: "true",
      External__BaseUrl: "https://files.example.test",
      ASPNETCORE_URLS: `http://127.0.0.1:${web};http://127.0.0.1:${engine}`,
      Logging__LogLevel__Default: "Warning",
      PublicUrl: `http://127.0.0.1:${web}`,
      ...extra(`http://127.0.0.1:${web}`),
    };
    const project = path.join(ROOT, "src/TraceCase.Api");
    const dll = path.join(project, "bin/Debug/net10.0/TraceCase.Api.dll");
    const cli = (args, input) =>
      execFileSync("dotnet", [dll, ...args], {
        env,
        cwd: project,
        input,
        stdio: ["pipe", "inherit", "pipe"],
      });
    await until(
      () =>
        docker("exec", db, "pg_isready", "-h", "127.0.0.1", "-U", "postgres"),
      "PostgreSQL",
    );
    await until(
      async () => (await fetch(storeUrl + "/minio/health/live")).ok,
      "Storage",
    );
    cli(["migrate"]);
    const admin = { login: "admin", password: secret() };
    cli(["admin", "create", admin.login], admin.password + "\n");
    children.push(
      spawn("dotnet", [dll], { env, cwd: project, stdio: "inherit" }),
    );
    const origin = "http://127.0.0.1:" + web;
    await until(
      async () => (await fetch(origin + "/health/ready")).ok,
      "The service",
    );
    children.push(
      spawn(python, ["-m", "engine.worker"], {
        cwd: ROOT,
        env: {
          ...process.env,
          TRACECASE_API: "http://127.0.0.1:" + engine,
          TRACECASE_ENGINE_TOKEN: token,
          TRACECASE_SIGN_FONT: font,
        },
        stdio: "inherit",
      }),
    );
    /** For states a test cannot reach in a reasonable time. */
    const sql = (query) =>
      docker("exec", db, "psql", "-U", "postgres", "-Atc", query);
    return {
      origin,
      admin,
      stop,
      keys,
      sql,
      card,
      time: "http://127.0.0.1:" + time,
    };
  } catch (error) {
    stop();
    throw error;
  }
};

/** A small PDF with one line of text per argument. */
exports.pdf = (...lines) => {
  const stream = `BT /F1 14 Tf 40 700 Td 20 TL ${lines.map((l) => `(${l}) Tj T*`).join(" ")} ET`;
  const objects = [
    "<</Type/Catalog/Pages 2 0 R>>",
    "<</Type/Pages/Count 1/Kids[3 0 R]>>",
    "<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents 4 0 R/Resources<</Font<</F1<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>>>>>>>",
    `<</Length ${stream.length}>>stream\n${stream}\nendstream`,
  ];
  let text = "%PDF-1.7\n";
  const at = objects.map((body, i) => {
    const offset = text.length;
    text += `${i + 1} 0 obj\n${body}\nendobj\n`;
    return String(offset).padStart(10, "0") + " 00000 n \n";
  });
  const xref = text.length;
  return Buffer.from(
    `${text}xref\n0 5\n0000000000 65535 f \n${at.join("")}trailer\n<</Size 5/Root 1 0 R>>\nstartxref\n${xref}\n%%EOF\n`,
  );
};

/** A Word file with one paragraph of text per argument. */
exports.docx = (...lines) => {
  const folder = mkdtempSync(path.join(tmpdir(), "tc-docx-"));
  const types = "http://schemas.openxmlformats.org/package/2006/content-types";
  const main = "application/vnd.openxmlformats-officedocument.wordprocessingml";
  const office = "http://schemas.openxmlformats.org";
  const xml = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>';
  const files = {
    "[Content_Types].xml": `${xml}<Types xmlns="${types}"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/word/document.xml" ContentType="${main}.document.main+xml"/></Types>`,
    "_rels/.rels": `${xml}<Relationships xmlns="${office}/package/2006/relationships"><Relationship Id="r1" Type="${office}/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>`,
    "word/document.xml": `${xml}<w:document xmlns:w="${office}/wordprocessingml/2006/main"><w:body>${lines.map((l) => `<w:p><w:r><w:t>${l}</w:t></w:r></w:p>`).join("")}</w:body></w:document>`,
  };
  try {
    for (const [name, text] of Object.entries(files)) {
      mkdirSync(path.dirname(path.join(folder, name)), { recursive: true });
      writeFileSync(path.join(folder, name), text);
    }
    // In this order, because some readers look at the first entry only.
    execFileSync("zip", ["-qX", "file.docx", ...Object.keys(files)], {
      cwd: folder,
    });
    return readFileSync(path.join(folder, "file.docx"));
  } finally {
    rmSync(folder, { recursive: true, force: true });
  }
};

/** The text of a Word file, one line per paragraph. */
exports.docxText = (body) => {
  const folder = mkdtempSync(path.join(tmpdir(), "tc-docx-"));
  try {
    writeFileSync(path.join(folder, "file.docx"), body);
    return execFileSync("unzip", ["-p", "file.docx", "word/document.xml"], {
      cwd: folder,
      encoding: "utf8",
    })
      .replaceAll("</w:p>", "\n")
      .replace(/<[^>]+>/g, "");
  } finally {
    rmSync(folder, { recursive: true, force: true });
  }
};

/** What pdfsig says about a file in the folder with the test certificates. */
exports.pdfsig = (keys, name) => {
  const nss = ["-d", "sql:nss"];
  const run = (tool, ...args) =>
    execFileSync(tool, args, { cwd: keys, encoding: "utf8", stdio: "pipe" });
  if (!existsSync(path.join(keys, "nss"))) {
    mkdirSync(path.join(keys, "nss"));
    run("certutil", "-N", ...nss, "--empty-password");
    const trust = ["-n", "ca", "-t", "CT,C,C", "-i", "root.pem"];
    run("certutil", "-A", ...nss, ...trust);
  }
  // It also ends with an error when a signature is not valid. The caller reads what it says.
  const done = spawnSync("pdfsig", ["-nssdir", "sql:nss", name], {
    cwd: keys,
    encoding: "utf8",
  });
  if (done.error) throw done.error; // A missing tool must not look like a pass.
  return done.stdout + done.stderr;
};

/** A signed-in HTTP client, for preparing data without the browser. */
exports.client = async (origin, login, password) => {
  let cookie = "";
  const send = async (method, url, body, headers) => {
    const r = await fetch(origin + url, {
      method,
      headers: { "X-TraceCase": "1", Cookie: cookie, ...headers },
      body,
    });
    if (!r.ok) throw Error(`${method} ${url}: ${r.status} ${await r.text()}`);
    const set = r.headers.getSetCookie();
    if (set.length) cookie = set.map((c) => c.split(";")[0]).join("; ");
    return Buffer.from(await r.arrayBuffer());
  };
  const call = async (method, url, body, revision) => {
    const answer = await send(
      method,
      url,
      body === undefined ? undefined : JSON.stringify(body),
      {
        ...(revision == null ? {} : { "If-Match": `"${revision}"` }),
        ...(body === undefined ? {} : { "Content-Type": "application/json" }),
      },
    );
    return answer.length ? JSON.parse(answer) : null;
  };
  call.raw = send;
  /** For answers that never end. */
  call.open = (url) => fetch(origin + url, { headers: { Cookie: cookie } });
  await call("POST", "/api/auth/login", { login, password });
  return call;
};

/** Three departments with spaces, and one person in each. */
exports.seed = async (origin, admin) => {
  const run = randomBytes(3).toString("hex");
  const call = await exports.client(origin, admin.login, admin.password);
  if ((await call("GET", "/api/me")).passwordTemporary) {
    const next = secret();
    await call("POST", "/api/auth/password", {
      current: admin.password,
      next,
    });
    admin.password = next;
  }
  const people = {};
  const names = { fin: "財務部", hr: "人資部", ga: "總務部" };
  const staff = { fin: "陳惠如", hr: "林志明", ga: "王美玲" };
  const suffix = " " + run;
  for (const key of Object.keys(names)) {
    const department = await call("POST", "/api/admin/departments", {
      code: `${key}-${run}`,
      name: names[key] + suffix,
    });
    await call("POST", "/api/spaces", {
      kind: "Department",
      name: names[key] + suffix,
      departmentId: department.id,
    });
    const person = {
      login: `${key}-${run}`,
      name: staff[key] + suffix,
      password: secret(),
      next: secret(),
      space: names[key] + suffix,
    };
    const { id, revision } = await call("POST", "/api/admin/people", {
      login: person.login,
      name: person.name,
      password: person.password,
    });
    await call(
      "PUT",
      `/api/admin/people/${id}/positions`,
      [
        {
          departmentId: department.id,
          kind: "Primary",
          from: "2020-01-01",
          isManager: true,
        },
      ],
      revision,
    );
    people[key] = person;
  }
  return people;
};

/** Signs in with the temporary password, replaces it, and keeps the client as person.call. */
exports.enter = async (origin, person) => {
  person.call = await exports.client(origin, person.login, person.password);
  const { password: current, next } = person;
  await person.call("POST", "/api/auth/password", { current, next });
  person.password = next;
  return person;
};

/** On a platform with other administrators, a new duty waits for one of them. */
exports.agree = async (origin, login) => {
  const { APPROVER_LOGIN, APPROVER_PASSWORD } = process.env;
  const call = await exports.client(origin, APPROVER_LOGIN, APPROVER_PASSWORD);
  const changes = await call("GET", "/api/admin/account-changes");
  const { id } = changes.find((c) => c.login === login && c.canApprove);
  const answer = { approve: true, note: "已向本人確認" };
  await call("POST", `/api/admin/account-changes/${id}/decide`, answer);
};

/** One more person in a department made by seed. Without an APPROVER_LOGIN, whoever is first with duties needs nobody. */
exports.join = async (origin, root, people, login, name, space, duties) => {
  const run = people.fin.space.split(" ")[1];
  const person = { login: `${login}-${run}`, name: `${name} ${run}` };
  Object.assign(person, { password: secret(), next: secret() });
  const made = await root("POST", "/api/admin/people", {
    login: person.login,
    name: person.name,
    password: person.password,
    duties: duties ?? [],
  });
  const departments = await root("GET", "/api/admin/departments");
  const departmentId = departments.find((d) => d.name === space).id;
  const seat = { departmentId, kind: "Primary", from: "2020-01-01" };
  const positions = `/api/admin/people/${made.id}/positions`;
  await root("PUT", positions, [seat], made.revision);
  if (made.waiting && process.env.APPROVER_LOGIN)
    await exports.agree(origin, person.login);
  return exports.enter(origin, person);
};
