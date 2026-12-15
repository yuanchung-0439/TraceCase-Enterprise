const { chromium } = require("playwright");
const assert = require("node:assert/strict");
(async () => {
  const browser = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  const p = await browser.newPage({ viewport: { width: 1350, height: 1050 } });
  p.setDefaultTimeout(12000);
  const errors = [];
  p.on("pageerror", (e) => errors.push(e.message));
  p.on("dialog", (d) => d.accept());
  async function enter(user, section) {
    await p.selectOption("#identity", user);
    await p.locator("#label").filter({ hasText: user }).waitFor();
    if (!user.startsWith("FIN-")) {
      await p.click("#duty");
      await p
        .locator("[data-place=inbox]")
        .filter({ hasText: "入庫審核" })
        .waitFor();
    }
    await p.click("[data-section=" + section + "]");
  }
  try {
    await p.goto("http://127.0.0.1:8094");
    await p.waitForSelector("#upload");
    await p.setInputFiles("#file", {
      name: "會議紀錄.txt",
      mimeType: "text/plain",
      buffer: Buffer.from("晨星計畫 年度活動"),
    });
    await p.getByText("會議紀錄.txt　v1", { exact: true }).first().waitFor();
    await enter("SOC-04", "governance");
    await p.fill("#rules [name=terms]", "晨星計畫");
    await p.fill("#trial textarea", "晨星計畫");
    await p.click("#trial button");
    await p.locator("#trial output").filter({ hasText: "拒絕" }).waitFor();
    await p.click("#rules button");
    await p
      .getByText(/待覆核 #/)
      .first()
      .waitFor();
    if (process.env.SHOTS)
      await p
        .locator("#toolbox")
        .screenshot({ path: "docs/assets/policy.png" });
    await enter("AUD-01", "governance");
    await p.click("[data-vote=yes]");
    await p.getByText(/生效版本 v[1-9]/).waitFor();
    await enter("SOC-04", "governance");
    const opt = await p
      .locator("#rescan option")
      .filter({ hasText: "會議紀錄.txt" })
      .first()
      .getAttribute("value");
    await p.selectOption("#rescan select", opt);
    await p.click("#rescan button");
    await p.locator("#message").filter({ hasText: "已隔離" }).waitFor();
    await p.click("[data-section=graph]");
    await p.selectOption("#map-form select", opt.split("/")[0]);
    await p.click("#map-form button");
    await p.waitForSelector(".link-map .hold");
    await p.locator(".link-map .hold").first().click();
    assert.equal(await p.locator(".link-row").count(), 1);
    await p.selectOption("#map-view select", "");
    if (process.env.SHOTS)
      await p
        .locator("#toolbox")
        .screenshot({ path: "docs/assets/relations.png" });
    assert.deepEqual(errors, []);
    console.log(
      "Policy review, classification, containment and evidence graph passed",
    );
  } finally {
    await browser.close();
  }
})();
