const { chromium } = require("playwright");
const assert = require("node:assert/strict");
const fs = require("node:fs");
(async () => {
  const browser = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  try {
    const p = await browser.newPage();
    p.setDefaultTimeout(6000);
    const errors = [];
    p.on("pageerror", (e) => errors.push(e.message));
    await p.setViewportSize({ width: 1400, height: 900 });
    await p.goto("http://127.0.0.1:8094");
    const role = async (id, t) => {
      await p.selectOption("#identity", id);
      await p.getByRole("heading", { name: t }).waitFor();
    };
    const apply = async (purpose) => {
      await p.fill("#purpose", purpose);
      await p.click("#apply button");
      await p.waitForSelector("#message:not([hidden])");
    };
    await p.click("#sample");
    await apply("月結對帳");
    await role("MGR-02", "下載申請簽核");
    await p.click("#approve");
    await p.getByText("申請 #1 · 已核准").waitFor();
    await role("FIN-17", "我的文件");
    const [d] = await Promise.all([
      p.waitForEvent("download"),
      p.click("#get"),
    ]);
    assert.equal(
      fs.readFileSync(await d.path(), "utf8"),
      "department,month,amount\nDemo,2026-11,80000\n",
    );
    await p.getByText("申請 #1 · 主機回應完成").waitFor();
    await apply("再次核對");
    await role("MGR-02", "下載申請簽核");
    await p.click("#approve");
    await p.getByText("申請 #2 · 已核准").waitFor();
    await role("FIN-17", "我的文件");
    const [chooser] = await Promise.all([
      p.waitForEvent("filechooser"),
      p.click("#replace"),
    ]);
    await chooser.setFiles({
      name: "Payroll-demo.csv",
      mimeType: "text/csv",
      buffer: Buffer.from("revised"),
    });
    await p.getByText("Payroll-demo.csv　v2").waitFor();
    await apply("補件核對");
    await role("SOC-04", "交付證據調查");
    await p.getByText("版本失效", { exact: true }).waitFor();
    await p.click('[data-key="1"]');
    await p.getByText(/回應完成.* B/).waitFor();
    await p.click("#review");
    await p.waitForSelector(".note", { timeout: 60000 });
    console.log(await p.innerText(".note"));
    if (process.env.MODEL_CHECK)
      assert.match(await p.innerText(".note"), /模型選擇已核對/);
    if (process.env.SHOTS)
      await p.screenshot({ path: "docs/assets/workspace.png", fullPage: true });
    const [ev] = await Promise.all([
      p.waitForEvent("download"),
      p.click("#export"),
    ]);
    const rows = fs
      .readFileSync(await ev.path(), "utf8")
      .trim()
      .split("\n")
      .map(JSON.parse);
    assert.equal(rows.at(-1).code, "transfer.completed");
    assert.equal(rows.length, 5);
    const { execFileSync } = require("node:child_process");
    execFileSync(
      "python3",
      [
        "-c",
        'import sys; from tracecase.ingest import parse; events,_=parse("gateway.jsonl",sys.stdin.buffer.read()); assert events[-1]["bytes"]=="43" and events[-1]["kind"]=="gateway"',
      ],
      { input: fs.readFileSync(await ev.path()) },
    );
    await p.setViewportSize({ width: 390, height: 850 });
    assert(
      await p.evaluate(
        () => document.documentElement.scrollWidth <= innerWidth,
      ),
    );
    await role("FIN-18", "我的文件");
    assert.equal(await p.locator(".row").count(), 0);
    assert.deepEqual(errors, []);
    console.log("Document workflow passed");
  } finally {
    await browser.close();
  }
})();
