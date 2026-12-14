const { chromium } = require("playwright");
const { pathToFileURL } = require("node:url");
const { resolve } = require("node:path");
const assert = require("node:assert/strict");
const fs = require("node:fs");

(async () => {
  const browser = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  try {
    const page = await browser.newPage({
      viewport: { width: 1340, height: 840 },
    });
    page.setDefaultTimeout(3000);
    const errors = [];
    page.on("pageerror", (e) => errors.push(e.message));
    await page.goto(pathToFileURL(resolve("docs/enterprise/index.html")).href);
    await page.click("#request");
    await page.click("#approve");
    await page.click("#send");
    await page.click('[data-stage="2"]');
    assert.match(await page.innerText("#work"), /2,048/);
    if (process.env.SHOTS)
      await page.screenshot({ path: "docs/enterprise/preview.png" });
    for (const state of ["sent", "lost", "denied", "stale"]) {
      await page.selectOption("#scenario", state);
      await page.click("#ask");
      await page.selectOption("#question", "outside");
      await page.click("#generate");
      assert.match(await page.innerText(".finding"), /無法判定/);
      assert.equal(await page.locator("#export").count(), 0);
      await page.click("#review");
      const [download] = await Promise.all([
        page.waitForEvent("download"),
        page.click("#export"),
      ]);
      const data = JSON.parse(fs.readFileSync(await download.path(), "utf8"));
      assert.equal(data.state, state);
      assert.equal(
        data.events.at(-1).type,
        {
          sent: "transfer.completed",
          lost: "transfer.interrupted",
          denied: "approval.denied",
          stale: "access.denied",
        }[state],
      );
      assert.equal(
        data.events.some((e) => e.type === "transfer.completed"),
        state === "sent",
      );
    }
    await page.setViewportSize({ width: 375, height: 850 });
    for (let t = 0; t < 4; t++) {
      await page.click('[data-tab="' + t + '"]');
      assert(
        await page.evaluate(
          () => document.documentElement.scrollWidth <= innerWidth,
        ),
      );
    }
    assert.deepEqual(errors, []);
    console.log("Enterprise design walkthrough passed");
  } finally {
    await browser.close();
  }
})();
