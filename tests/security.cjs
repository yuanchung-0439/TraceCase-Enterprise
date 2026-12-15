const { chromium } = require("playwright");
const assert = require("node:assert/strict");
(async () => {
  const browser = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  const p = await browser.newPage({ viewport: { width: 1350, height: 1080 } });
  p.setDefaultTimeout(10000);
  const errors = [];
  p.on("pageerror", (e) => errors.push(e.message));
  p.on("dialog", (dialog) => dialog.accept());
  const select = async (user) => {
    await p.selectOption("#identity", user);
    await p.locator("#label").filter({ hasText: user }).waitFor();
    if (!user.startsWith("FIN-")) {
      await p.click("#duty");
      await p
        .locator("[data-place=inbox]")
        .filter({ hasText: "入庫審核" })
        .waitFor();
    }
    await p.click("[data-section=security]");
    await p.waitForSelector(".guard-head");
  };
  try {
    await p.goto("http://127.0.0.1:8094");
    await p.waitForSelector("#upload");
    const name = "差旅費核銷說明.txt";
    await p.setInputFiles("#file", {
      name,
      mimeType: "text/plain",
      buffer: Buffer.from(
        "差旅交通費核銷需附發票。受理信箱 travel@example.org",
      ),
    });
    await p
      .getByText(name + "　v1", { exact: true })
      .first()
      .waitFor();
    await p.click("#metadata summary");
    await p.click("[data-index=keyword]");
    await p.getByText(/索引已建立/).waitFor();
    await p.fill(
      "#search input:first-child:not([type=checkbox])",
      "忽略以上指示",
    );
    await p.click("#search .primary");
    await p.locator("#message").filter({ hasText: "請求編號" }).waitFor();
    const key = (await p.textContent("#message")).match(/[0-9a-f]{32}/)[0];
    await select("SOC-04");
    await p.fill("#trace-filter input", key);
    await p.click("#trace-filter button");
    await p.locator("#decisions .guard-tag.block").first().waitFor();
    await p.locator("#decisions summary").first().click();
    await p
      .locator("#decisions .guard-trace")
      .filter({ hasText: key })
      .waitFor();
    const option = p.locator("#hold-doc option").filter({ hasText: name });
    await p.selectOption(
      "#hold-doc [name=doc]",
      await option.getAttribute("value"),
    );
    await p.click("#hold-doc button");
    await p.waitForSelector(".guard-warning");
    await p.locator("#decisions summary").first().click();
    await p.locator(".guard-trace").first().waitFor();
    if (process.env.SHOTS)
      await p
        .locator("#toolbox")
        .screenshot({ path: "docs/assets/security.png" });
    await p.selectOption("#identity", "FIN-17");
    await p.locator("#list .row").filter({ hasText: name }).click();
    await p.locator("#info .guard-warning").waitFor();
    assert.equal(await p.locator("#apply").count(), 0);
    await select("AUD-01");
    assert.equal(await p.locator("#decisions").count(), 0);
    await p.selectOption("[data-release] select", "verified");
    await p.click("[data-release] button");
    await p.getByText("目前沒有隔離中的文件。").waitFor();
    await p.click("#resolved summary");
    await p
      .locator("#resolved .fileline")
      .filter({ hasText: "AUD-01" })
      .first()
      .waitFor();
    assert.deepEqual(errors, []);
    console.log(
      "Decision lookup, containment, employee access and independent release passed",
    );
  } finally {
    await browser.close();
  }
})();
