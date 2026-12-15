const { chromium } = require("playwright");
const assert = require("node:assert/strict");
const { randomBytes } = require("node:crypto");
const { spawn } = require("node:child_process");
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
  const origin = "http://127.0.0.1:18126";
  const options = { env, cwd: dir };
  env.PYTHONPATH = process.cwd();
  let server, browser;
  try {
    server = spawn(python, ["-m", "enterprise.server", "--port", "18126"], {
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
    const shoot = async (name) => {
      if (process.env.SHOTS)
        await page.screenshot({
          path: "data/org/" + name + ".png",
          fullPage: true,
        });
    };
    async function login(name) {
      await page.fill("#login [name=username]", name);
      await page.fill("#login [name=password]", password);
      await page.click("#login button");
      await page.waitForSelector("#changePass");
    }
    const org = "#organization";
    const form = org + " dialog";
    async function enter(fields) {
      for (const [key, value] of Object.entries(fields)) {
        const el = page.locator(form + " [name=" + key + "]");
        if (["unit", "role"].includes(key)) await el.selectOption(value);
        else await el.fill(value);
      }
      await page.click(form + " .primary");
      await page.waitForSelector(form, { state: "hidden" });
    }
    assert.equal(await page.textContent("#login h2"), "建立首位管理員");
    await login("owner");
    await page.click("[data-section=organization]");
    await page.click("#newDept");
    await enter({ label: "研發部", code: "dev" });
    await page.waitForSelector("#orgUnit option[value=dev]", {
      state: "attached",
    });
    await page.click("#renameDept");
    await enter({ label: "研發中心" });
    for (const [name, label, role] of [
      ["member", "林小然", "employee"],
      ["leader", "陳惠如", "manager"],
      ["security", "周正豪", "analyst"],
    ]) {
      await page.click("#newMember");
      await enter({ name, label, role, unit: "dev", password });
      await page.waitForSelector("[data-member=" + name + "]");
    }
    await page.click("[data-member=security]");
    await enter({ role: "reviewer" });
    await page
      .getByText("獨立稽核", { exact: true })
      .filter({ visible: true })
      .first()
      .waitFor();
    await shoot("organization");
    await page.setViewportSize({ width: 390, height: 844 });
    assert(
      await page.evaluate(
        () => document.documentElement.scrollWidth <= innerWidth,
      ),
    );
    await shoot("org-mobile");
    await page.setViewportSize({ width: 1344, height: 870 });
    await page.click("#logout");
    await login("member");
    assert.equal(await page.locator("[data-section=organization]").count(), 0);
    await page.selectOption("#grade", "L3");
    await page.waitForSelector("#gradeHint");
    await page.setInputFiles("#file", {
      name: "roadmap.txt",
      mimeType: "text/plain",
      buffer: Buffer.from("產品評審會議，週二下午兩點。"),
    });
    await page.waitForSelector(".sheet pre");
    assert.match(await page.textContent(".sheet"), /週二/);
    assert.equal(await page.inputValue("#grade"), "auto");
    assert.match(await page.textContent(".protection summary"), /L3/);
    await page.selectOption("#share select", "leader");
    await page.click("#share [value=review]");
    await page.waitForSelector("[data-revoke=leader]");
    await shoot("assign");
    await page.click("#logout");
    await login("leader");
    await page.click("[data-place=shared]");
    await page.click("[data-feedback=yes]");
    await page.waitForSelector(".sharing :text('已同意')");
    await page.click("#logout");
    await login("member");
    await page.waitForSelector(".sharedPerson");
    assert.match(await page.textContent(".sharedPerson"), /已同意/);
    await page.click(".protection summary");
    await page.selectOption("#regrade [name=target]", "L2");
    await page.selectOption("#regrade [name=assignee]", "leader");
    await shoot("grade");
    await page.click("#regrade button");
    await page.waitForSelector(".protection button");
    await page.click("#logout");
    await login("leader");
    await page.click("#duty");
    await page
      .locator("[data-place=inbox]")
      .filter({ hasText: "入庫審核" })
      .click();
    page.once("dialog", (d) => d.accept());
    await page.getByRole("button", { name: "核准調級" }).click();
    await page
      .locator("[data-receipt]")
      .filter({ hasText: "已調級" })
      .waitFor();
    await page.click("#logout");
    await login("member");
    await page.waitForSelector(".sheet pre");
    assert.match(await page.textContent(".protection summary"), /L2/);
    assert.equal(await page.locator("[data-revoke=leader]").count(), 0);
    await page.setInputFiles("#file", {
      name: "cloud.gif",
      mimeType: "image/gif",
      buffer: Buffer.from(
        "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==",
        "base64",
      ),
    });
    await page.waitForSelector(".sheet img");
    await page.waitForFunction(
      () => document.querySelector(".sheet img")?.naturalWidth > 0,
    );
    await page.setViewportSize({ width: 390, height: 844 });
    await page.click(".sheet img");
    await page.waitForSelector("dialog[open] .sheet img");
    assert.equal(
      await page.evaluate(() => {
        const d = document.querySelector(".previewDialog");
        return (
          d.scrollWidth <= d.clientWidth && d.scrollHeight <= d.clientHeight
        );
      }),
      true,
    );
    await page.click('[data-action="close"]');
    assert.deepEqual(errors, []);
    console.log(
      "Browser setup, organization, role updates, direct preview and peer assignment passed",
    );
  } catch (error) {
    if (browser && process.env.SHOTS)
      await browser
        .contexts()[0]
        .pages()[0]
        .screenshot({ path: "data/org/error.png", fullPage: true });
    throw error;
  } finally {
    await browser?.close();
    if (server && server.exitCode == null) {
      server.kill();
      await once(server, "exit");
    }
    rmSync(dir, { recursive: true, force: true });
  }
})();
