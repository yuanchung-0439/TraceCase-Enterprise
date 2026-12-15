const { chromium } = require("playwright");
const assert = require("node:assert/strict");
(async () => {
  const b = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  const p = await b.newPage({ viewport: { width: 1480, height: 990 } });
  p.setDefaultTimeout(10000);
  const errors = [];
  p.on("pageerror", (e) => {
    errors.push(e.message);
    console.error(e.message);
  });
  p.on("dialog", (d) => d.accept());
  const click = (name) =>
    p.getByRole("button", { name, exact: true }).first().click();
  const visible = (s) => p.getByText(s, { exact: false }).first().waitFor();
  try {
    await p.goto("http://127.0.0.1:8094");
    await p.setInputFiles("#file", {
      name: "studio-test.txt",
      mimeType: "text/plain",
      buffer: Buffer.from("Travel reimbursement policy.  "),
    });
    await visible("studio-test.txt　v1");
    await p.click("#studio");
    await click("進階畫布");
    await p.waitForSelector(".react-flow__node .block");
    await p.waitForTimeout(450);
    if (process.env.SHOTS)
      await p.screenshot({ path: "docs/assets/studio.png" });
    await click("驗證");
    await visible("驗證通過");
    await p.locator(".notice").click();
    await p.selectOption('[aria-label="範本與版本"]', "t5");
    await p.locator("[data-kind=manager]").click();
    await p.fill('[aria-label="搜尋模組"]', "hash");
    await p.locator("[data-kind=hash]").dragTo(p.locator(".react-flow__pane"), {
      targetPosition: { x: 85, y: 110 },
    });
    assert.equal(await p.locator(".block").count(), 4);
    await click("移除節點");
    await click("儲存版本");
    await visible("已儲存版本");
    await click("試跑與執行");
    await p
      .locator(".doc")
      .filter({ hasText: "studio-test.txt" })
      .dragTo(p.locator(".react-flow__pane"), {
        targetPosition: { x: 95, y: 75 },
      });
    await visible("試跑完成");
    await visible("Travel reimbursement");
    await click("建立工作");
    await visible("等待 manager");
    await click("工作區");
    await p.selectOption("#identity", "MGR-02");
    await p.locator("#label").filter({ hasText: "MGR-02" }).waitFor();
    await p.click("#studio");
    await click("執行與簽核");
    await click("核准關卡");
    await visible("目前沒有工作");
    await click("工作區");
    await p.selectOption("#identity", "FIN-17");
    await visible("我的文件");
    await p.click("#studio");
    await click("執行與簽核");
    await visible("下載簽章報告");
    const [download] = await Promise.all([
      p.waitForEvent("download"),
      click("下載簽章報告"),
    ]);
    assert.match(download.suggestedFilename(), /^workflow-/);
    assert.deepEqual(errors, []);
    console.log(
      "Studio canvas, preview, manager approval and signed export passed",
    );
  } catch (e) {
    console.error((await p.locator("body").innerText()).slice(-650));
    throw e;
  } finally {
    await b.close();
  }
})().catch((e) => {
  console.error(e);
  process.exitCode = 1;
});
