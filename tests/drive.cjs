const { chromium } = require("playwright");
const assert = require("node:assert/strict");
(async () => {
  const b = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  const p = await b.newPage({ viewport: { width: 1460, height: 950 } });
  const errors = [];
  p.on("pageerror", (e) => errors.push(e.message));
  p.on("dialog", (d) => d.accept());
  p.setDefaultTimeout(12000);
  const role = async (name) => {
    await p.selectOption("#identity", name);
    await p.locator("#label").filter({ hasText: name }).waitFor();
    if (!name.startsWith("FIN-")) {
      await p.click("#duty");
      await p
        .locator("[data-place=inbox]")
        .filter({ hasText: "入庫審核" })
        .waitFor();
    }
    await p.click("[data-place=inbox]");
  };
  const doc = (name, text) => ({
    name,
    mimeType: "text/plain",
    buffer: Buffer.from(text),
  });
  try {
    await p.goto("http://127.0.0.1:8094");
    await p.waitForSelector("#upload");
    await p.setInputFiles("#file", [
      doc("資產清冊.csv", "品名,數量\n螢幕,六台"),
      doc("新進同仁指南.md", "第一天請至人資部報到。"),
      doc("供應商履約檢查.txt", "確認交付項目及發票。"),
      doc(
        "研發中心搬遷計畫.txt",
        "研發中心搬遷計畫\n\n第一階段　設備盤點\n請各組在週三前完成清單，標記需搬遷的設備。\n\n第二階段　場地驗收\n總務部將於週五安排驗收，請各組指派一名代表。\n\n聯絡窗口　總務部 王小姐",
      ),
    ]);
    await p.locator(".sheet pre").filter({ hasText: "第一階段" }).waitFor();
    assert.equal((await p.locator("#list .row").count()) >= 4, true);
    if (process.env.SHOTS) {
      await p.locator("#message").evaluate((x) => (x.hidden = true));
      await p.screenshot({ path: "docs/assets/drive.png" });
    }
    await p.click(".expandDoc");
    await p
      .locator("dialog[open] .sheet pre")
      .filter({ hasText: "第一階段" })
      .waitFor();
    await p.click('[data-action="plus"]');
    assert.equal(await p.textContent(".resetZoom"), "125%");
    await p.keyboard.press("Escape");
    await p.waitForSelector("dialog.previewDialog[open]", {
      state: "detached",
    });
    await p.click("#discuss");
    await p.fill(".sheet form input", "請確認清單");
    await p.click(".sheet form button");
    await p.locator(".sheet .post").filter({ hasText: "請確認清單" }).waitFor();
    await p.click("[data-place=shared]");
    await p.click("#refresh");
    await p.locator("#refresh:enabled").waitFor();
    await p.locator("h1").filter({ hasText: "與我共用" }).waitFor();
    assert.equal(
      await p.locator("#list .row[data-mine=true]:visible").count(),
      0,
    );
    await p.fill("#search input:not([type=checkbox])", "研發中心");
    await p.click("#search .primary");
    await p.locator("#matches").filter({ hasText: "0 份符合條件" }).waitFor();
    await p.click("#search [type=reset]");
    assert.equal(
      await p.locator("#list .row[data-mine=true]:visible").count(),
      0,
    );
    await p.click("[data-place=home]");
    await p.locator(".sheet pre").filter({ hasText: "第一階段" }).waitFor();
    await p
      .locator("#list .row")
      .filter({ hasText: "資產清冊.csv" })
      .dblclick();
    await p
      .locator(".previewDialog table")
      .filter({ hasText: "六台" })
      .waitFor();
    await p.click(".switchMode");
    await p
      .locator(".previewDialog pre")
      .filter({ hasText: "螢幕,六台" })
      .waitFor();
    await p.click(".switchMode");
    await p.locator(".previewDialog table").waitFor();
    await p.click('[data-action="close"]');
    await p.selectOption("#grade", "L5");
    await p.setInputFiles(
      "#file",
      doc("董事會議程.txt", "private board meeting"),
    );
    const card = p
      .locator("[data-receipt]")
      .filter({ hasText: "董事會議程.txt" })
      .first();
    await card.waitFor();
    const id = await card.getAttribute("data-receipt");
    const item = p.locator('[data-receipt="' + id + '"]');
    await role("FIN-18");
    assert.equal(await item.count(), 0);
    await role("SOC-04");
    await item.waitFor();
    assert.equal(await item.locator("[data-vote]").count(), 0);
    assert.doesNotMatch(await item.textContent(), /董事會議程|private board/);
    await p.click("[data-place=policy]");
    await p.locator("#policies button").filter({ hasText: "L5" }).click();
    assert.ok(await p.isDisabled("#quotaForm [name=preview]"));
    await role("MGR-02");
    await item.locator("[data-vote=approve]").click();
    await item.filter({ hasText: "等待獨立稽核" }).waitFor();
    await role("AUD-01");
    await item.locator("[data-vote=approve]").click();
    await item.filter({ hasText: "已入庫" }).waitFor();
    await role("FIN-17");
    await p.click("[data-place=home]");
    await p
      .locator("#list .row")
      .filter({ hasText: "董事會議程.txt" })
      .first()
      .click();
    assert.equal(await p.locator("#readDoc").count(), 0);
    await p.fill("#purpose", "業務查閱");
    await p.click("#apply button");
    await p.locator("#message").filter({ hasText: "已送出" }).waitFor();
    await p.setViewportSize({ width: 390, height: 844 });
    await p.click("[data-place=inbox]");
    await item.waitFor();
    assert.ok(
      await p.evaluate(
        () => document.documentElement.scrollWidth <= window.innerWidth,
      ),
    );
    await p.setViewportSize({ width: 1440, height: 900 });
    for (const who of ["MGR-02", "SOC-04", "AUD-01"]) {
      await p.selectOption("#identity", who);
      await p.locator("#label").filter({ hasText: who }).waitFor();
      await p.waitForSelector("#upload");
      const name = who + "-手冊.txt";
      await p.setInputFiles("#file", doc(name, "部門聯絡窗口與工作時間"));
      await p.locator("#list .row").filter({ hasText: name }).waitFor();
      await p.click("#duty");
      await p
        .locator("[data-place=inbox]")
        .filter({ hasText: "入庫審核" })
        .waitFor();
      await p.click("#duty");
      await p.locator("#list .row").filter({ hasText: name }).waitFor();
    }
    assert.deepEqual(errors, []);
    console.log(
      "Drive batch, reader, comments, blind review, role visibility and mobile layout passed",
    );
  } finally {
    await b.close();
  }
})().catch((e) => {
  console.error(e);
  process.exitCode = 1;
});
