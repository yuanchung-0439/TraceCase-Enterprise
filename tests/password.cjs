const { chromium } = require("playwright");
const assert = require("node:assert/strict");
const { randomBytes } = require("node:crypto");
const { spawn, execFileSync } = require("node:child_process");
const { mkdtempSync, rmSync } = require("node:fs");
const { tmpdir } = require("node:os");
const path = require("node:path");
const { once } = require("node:events");

(async () => {
  const dir = mkdtempSync(path.join(tmpdir(), "tracecase-login-"));
  const env = {
    ...process.env,
    TRACECASE_DATABASE_URL: "sqlite:///" + path.join(dir, "test.db"),
    TRACECASE_MODE: "local",
  };
  for (const k of [
    "TRACECASE_DIRECTORY",
    "TRACECASE_BUCKET",
    "TRACECASE_REDIS",
  ])
    delete env[k];
  const python = process.env.PYTHON || "python";
  const password = randomBytes(24).toString("hex");
  const origin = "http://127.0.0.1:18096";
  const options = { env, cwd: dir };
  env.PYTHONPATH = process.cwd();
  let server, browser;
  try {
    execFileSync(
      python,
      [
        "-c",
        "from enterprise.passwords import manage,operator_ledger; import sys; manage(operator_ledger(),'alice',password=sys.stdin.read(),role='employee',unit='finance')",
      ],
      { ...options, input: password },
    );
    server = spawn(python, ["-m", "enterprise.server", "--port", "18096"], {
      ...options,
      stdio: "inherit",
    });
    for (let n = 0; n < 50; n++) {
      if (server.exitCode != null) throw Error("Gateway unavailable");
      if (await fetch(origin + "/api/config").catch(() => false)) break;
      await new Promise((r) => setTimeout(r, 300));
    }
    browser = await chromium.launch({
      channel: process.env.BROWSER_CHANNEL || undefined,
    });
    const page = await browser.newPage({
      viewport: { width: 1280, height: 960 },
    });
    const errors = [];
    page.on("pageerror", (e) => errors.push(e.message));
    page.setDefaultTimeout(12000);
    await page.goto(origin);
    async function login(pw) {
      await page.fill("#login [name=username]", "alice");
      await page.fill("#login [name=password]", pw);
      await page.click("#login button");
      await page.waitForSelector("#changePass");
    }
    if (process.env.SHOTS)
      await page.screenshot({ path: "data/acceptance/login.png" });
    await login(password);
    await page.reload();
    await page.waitForSelector("#changePass");
    assert.equal(
      await page.evaluate(() => document.cookie.includes("tc_jwt")),
      false,
    );
    await page.click("#changePass");
    for (const [key, value] of Object.entries({
      current: password,
      password: password + "2",
      confirm: password + "2",
    }))
      await page.fill("#updatePassword [name=" + key + "]", value);
    await page.click("#updatePassword .primary");
    await page.waitForSelector("#login");
    await login(password + "2");
    await page.click("#studio");
    await page.click("[data-add=append]");
    await page.setViewportSize({ width: 390, height: 840 });
    assert(
      await page.evaluate(
        () =>
          document.documentElement.scrollWidth <= innerWidth &&
          document.querySelector(".wf").scrollWidth <= innerWidth,
      ),
    );
    if (process.env.SHOTS)
      await page.screenshot({ path: "data/acceptance/mobile.png" });
    await page.locator("#runFlow .primary").scrollIntoViewIfNeeded();
    assert(await page.locator("#runFlow .primary").isVisible());
    if (process.env.SHOTS)
      await page.screenshot({ path: "data/acceptance/mobile-bottom.png" });
    page.once("dialog", (d) => d.accept());
    await page.getByRole("button", { name: "工作區", exact: true }).click();
    await page.click("#logout");
    await page.reload();
    await page.waitForSelector("#login");
    assert.deepEqual(errors, []);
    console.log(
      "JWT login, reload, password rotation, mobile flow editor and logout passed",
    );
  } finally {
    await browser?.close();
    if (server && server.exitCode == null) {
      server.kill();
      await once(server, "exit");
    }
    rmSync(dir, { recursive: true, force: true });
  }
})();
