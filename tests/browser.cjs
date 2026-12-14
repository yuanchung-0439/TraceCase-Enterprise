const { chromium } = require("playwright");
const assert = require("node:assert/strict");
const fs = require("node:fs");
(async () => {
  const browser = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  try {
    const page = await browser.newPage();
    page.setDefaultTimeout(4000);
    const errors = [];
    page.on("pageerror", (e) => errors.push(e.message));
    const nav = (key) => page.click('nav [value="' + key + '"]');
    await page.setViewportSize({ width: 1512, height: 940 });
    await page.goto("http://127.0.0.1:8091");
    await page.waitForSelector("#info h2");
    assert.match(await page.innerText("#info"), /Payroll/);
    if (process.env.SHOTS) await page.screenshot({ path: "docs/timeline.png" });
    await nav("flow");
    await page.waitForSelector("#result h3");
    assert.match(await page.innerText("#result"), /9 筆/);
    if (process.env.SHOTS)
      await page.screenshot({ path: "docs/dashboard.png" });
    await page.click("#draw");
    await page.waitForSelector("#trace");
    if (process.env.SHOTS) await page.screenshot({ path: "docs/graph.png" });
    await page.click("#trace");
    await page.waitForSelector("#list button");
    await page.fill("textarea", "交叉比對 <script> 調查筆記");
    await page.click("#memo button");
    await page.waitForSelector(".note");
    await nav("notes");
    await page.click(".link");
    assert.match(await page.innerText("#info"), /交叉比對/);
    await nav("flow");
    await page.click('.node[data-id="2"]');
    await page.fill("#value", "Budget");
    await page.click("#execute");
    await page.waitForSelector("#result h3");
    await page.click('.node[data-id="4"]');
    assert.match(await page.innerText("#result"), /1 筆/);
    await page.click("#open");
    assert.match(await page.innerText("#list"), /Budget/);
    const [d] = await Promise.all([
      page.waitForEvent("download"),
      page.click("#report"),
    ]);
    assert.match(fs.readFileSync(await d.path(), "utf8"), /&lt;script&gt;/);
    await nav("flow");
    await page.click("#append");
    await page.fill("#value", "wu");
    await page.click('.node[data-id="4"]');
    await page.click("#wire");
    await page.click('.node[data-id="6"]');
    assert(await page.isChecked('input[name=parent][value="4"]'));
    await page.click("#execute");
    await page.waitForSelector("#result h3");
    assert.match(await page.innerText("#result"), /1 筆/);
    const [flow] = await Promise.all([
      page.waitForEvent("download"),
      page.click("#exportFlow"),
    ]);
    await page.click("#template");
    await page.setInputFiles("#flowFile", await flow.path());
    await page.waitForSelector('.node[data-id="6"]');
    await page.click("#create");
    await page.fill("[name=title]", "Test case");
    await page.click("#new .primary");
    await page.waitForSelector("#sample");
    await page.setInputFiles("#file", "examples/files.csv");
    await page.waitForSelector(".source");
    await page.click("#verify");
    await page.getByText(/雜湊相符/).waitFor();
    await page.setInputFiles("#file", "examples/files.csv");
    await page.getByText(/未重複匯入/).waitFor();
    await page.setViewportSize({ width: 390, height: 840 });
    for (const key of ["timeline", "map", "flow", "sources", "notes"]) {
      await nav(key);
      assert(
        await page.evaluate(
          () => document.documentElement.scrollWidth <= innerWidth,
        ),
        key,
      );
    }
    assert.deepEqual(errors, []);
    console.log("TraceCase browser checks passed");
  } finally {
    await browser.close();
  }
})();
