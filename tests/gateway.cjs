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
      if (!id.startsWith("FIN-")) {
        await p.click("#duty");
        await p
          .locator("[data-place=inbox]")
          .filter({ hasText: "入庫審核" })
          .waitFor();
      }
      await p.getByRole("heading", { name: t }).waitFor();
    };
    const apply = async (purpose) => {
      await p.fill("#purpose", purpose);
      await p.click("#apply button");
      await p.getByText("已送出，請由主管簽核。").waitFor();
    };
    await p.click("#sample");
    await p.waitForSelector("#metadata");
    await p.fill(
      "#search input:first-child:not([type=checkbox])",
      "找出薪資 CSV 文件",
    );
    await p.click("#search .primary");
    await p.getByText(/1 份符合條件/).waitFor({ timeout: 45000 });
    if (process.env.MODEL_CHECK)
      assert.match(await p.innerText("#matches"), /Ollama/);
    await p.click("#metadata summary");
    await p.fill("#tags input", "企業月結");
    await p.click("#tags button");
    await p.getByText("已更新文件標籤。").waitFor();
    await p.click("#metadata summary");
    const scope = process.env.EMBED_CHECK ? "semantic" : "keyword";
    await p.click('[data-index="' + scope + '"]');
    await p.getByText(/索引已建立/).waitFor({ timeout: 80000 });
    await p.selectOption("#scope", scope);
    await p.fill("#search input:first-child:not([type=checkbox])", "salary");
    await p.click("#search .primary");
    await p.waitForSelector(".hit", { timeout: 65000 });
    assert.match(await p.innerText(".hit"), /內文第 1 段/);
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
      "department,month,salary\nDemo,2026-11,80000\n",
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
    await p.click("#alerts");
    await p.click("#openCase");
    await p.waitForSelector("#board .node");
    assert.equal(
      await p.locator("#board .node.source").evaluate((el) => el.offsetWidth),
      176,
    );
    await p.fill("#question", "哪些申請獲得核准？");
    await p.click("#plan button");
    await p.waitForFunction(
      () =>
        document.querySelector("#draft").textContent.includes("請確認下方條件"),
      null,
      { timeout: 60000 },
    );
    if (process.env.MODEL_CHECK)
      assert.match(await p.innerText("#draft"), /本機模型/);
    await p.selectOption("#group", "approval");
    await p.click("#filters button");
    await p.waitForSelector("#board .node");
    assert.equal(await p.locator("#evidence .event").count(), 3);
    await p.click("#board .node.source");
    assert.equal(await p.locator("#evidence .event").count(), 4);
    await p.fill("textarea", "新版發布使原核准失效，無當次完成回應紀錄。");
    if (process.env.SHOTS)
      await p.screenshot({
        path: "docs/assets/investigation.png",
        fullPage: true,
      });
    await p.click('[value="submit"]');
    await p.getByRole("heading", { name: /版本失效.*待覆核/ }).waitFor();
    await role("AUD-01", "案件覆核");
    await p.fill("textarea", "請補上原核准的版本。");
    await p.click('[value="return"]');
    await p.getByRole("heading", { name: "尚無案件" }).waitFor();
    await role("SOC-04", "交付證據調查");
    await p.click("#alerts");
    await p.waitForSelector("#board .node");
    await p.fill("textarea", "原核准僅適用 v1，已失效。");
    await p.click('[value="submit"]');
    await p.getByRole("heading", { name: /版本失效.*待覆核/ }).waitFor();
    await role("AUD-01", "案件覆核");
    await p.fill("textarea", "已核對原版本。");
    await p.click('[value="close"]');
    const [report] = await Promise.all([
      p.waitForEvent("download"),
      p.click("#report"),
    ]);
    const bundle = JSON.parse(fs.readFileSync(await report.path(), "utf8"));
    assert.equal(bundle.payload.history.length, 5);
    assert.equal(bundle.payload.state, "closed");
    assert.ok(bundle.signature);
    await p.setViewportSize({ width: 390, height: 850 });
    assert(
      await p.evaluate(
        () => document.documentElement.scrollWidth <= innerWidth,
      ),
    );
    await role("FIN-18", "我的文件");
    assert.equal(await p.locator(".row").count(), 0);
    await role("FIN-17", "我的文件");
    await p.selectOption("#share select", "FIN-18");
    await p.click("#share [value=share]");
    await p.waitForSelector("[data-revoke]");
    await role("FIN-18", "我的文件");
    await p.click("#preview");
    await p.getByText(/FIN-18 · DOC-1 v2/).waitFor();
    assert.equal(await p.locator("#replace").count(), 0);
    await apply("月結補件");
    await role("FIN-17", "我的文件");
    await p.click("[data-revoke]");
    await p.waitForSelector("[data-revoke]", { state: "detached" });
    await role("FIN-18", "我的文件");
    assert.equal(await p.locator(".row").count(), 0);
    await role("SOC-04", "交付證據調查");
    await p.click("#catalog summary");
    await p.waitForSelector("#log .event");
    await role("FIN-17", "我的文件");
    await p.click("#metadata summary");
    await p.click("#applyFlow");
    await p.click("#pipeline summary");
    await p.selectOption("#design [name=level]", "L5");
    await p.fill("#design [name=find]", "revised");
    await p.fill("#design [name=replacement]", "updated");
    await p.click("#design button.primary");
    await p.fill(
      "#runFlow [name=when]",
      new Date(Date.now() + 86400000).toISOString().slice(0, 16),
    );
    await p.click("#runFlow .primary");
    await p.click("[data-cancel]");
    await p
      .locator("#jobs")
      .getByText(/已取消/)
      .first()
      .waitFor();
    if (process.env.FLOW_CHECK) {
      await p.fill("#design [name=replacement]", "更新日期 {{date}}");
      await p.click("#design button.primary");
      await p.fill("#runFlow [name=when]", "");
      await p.selectOption("#runFlow [name=repeat]", "weekly");
      await p.fill("#runFlow [name=runs]", "3");
      await p.click("#runFlow .primary");
      await p
        .locator("#jobs")
        .getByText(/已發布/)
        .first()
        .waitFor({ timeout: 80000 });
      await p.getByText(/每週 · 剩 2 次/).waitFor();
      await p.setViewportSize({ width: 1400, height: 1000 });
      if (process.env.SHOTS)
        await p.screenshot({ path: "docs/assets/catalog.png" });
      await p.click("[data-cancel]");
      await p.waitForSelector("[data-cancel]", { state: "detached" });
      await p.getByRole("button", { name: "工作區", exact: true }).click();
      await p.getByText("Payroll-demo.csv　v3").waitFor();
    }
    assert.deepEqual(errors, []);
    console.log("Document workflow passed");
  } finally {
    await browser.close();
  }
})();
