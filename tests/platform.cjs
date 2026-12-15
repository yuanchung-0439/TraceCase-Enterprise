const { chromium } = require("playwright");
const assert = require("node:assert/strict");
(async () => {
  const browser = await chromium.launch({
    channel: process.env.BROWSER_CHANNEL || undefined,
  });
  const p = await browser.newPage({ viewport: { width: 1380, height: 990 } });
  p.setDefaultTimeout(12000);
  const errors = [];
  p.on("pageerror", (e) => errors.push(e.message));
  const section = (id) => p.click("[data-section=" + id + "]");
  const role = async (id, title) => {
    await p.selectOption("#identity", id);
    if (!id.startsWith("FIN-")) {
      await p.click("#duty");
      await p
        .locator("[data-place=inbox]")
        .filter({ hasText: "入庫審核" })
        .waitFor();
    }
    await p.getByRole("heading", { name: title }).waitFor();
  };
  try {
    await p.goto("http://127.0.0.1:8094");
    await p.waitForSelector("#upload");
    const name = "差旅費核銷規範.txt";
    await p.setInputFiles("#file", {
      name,
      mimeType: "text/plain",
      buffer: Buffer.from("差旅交通費核銷需附發票。主管審核後交財務部。"),
    });
    await p
      .getByText(name + "　v1", { exact: true })
      .first()
      .waitFor();
    await section("library");
    const row = p.locator(".fileline").filter({ hasText: name });
    await row.locator("input").check();
    await p.fill("#destination", "財務/差旅");
    await p.click("[data-op=move]");
    await row.filter({ hasText: "財務/差旅" }).waitFor();
    await row.locator("input").check();
    await p.click("[data-op=lock]");
    await row.filter({ hasText: "已鎖定" }).waitFor();
    await row.locator("input").check();
    await p.click("[data-op=unlock]");
    await row.filter({ hasText: "已鎖定" }).waitFor({ state: "hidden" });
    await row.waitFor();
    await p.click("[data-place=home]");
    await p.click("#metadata summary");
    await p.click('[data-index="keyword"]');
    await p.getByText(/索引已建立/).waitFor();
    await section("answers");
    await p
      .locator("#ask label")
      .filter({ hasText: name })
      .locator("input")
      .check();
    await p.fill("#ask [name=question]", "差旅費核銷要附什麼？");
    await p.click("#ask .primary");
    await p
      .locator("#citations blockquote")
      .filter({ hasText: "發票" })
      .first()
      .waitFor({ timeout: 90000 });
    await p.click("#studio");
    await p.click("#pipeline summary");
    await p.selectOption("#templates", "");
    await p.fill("#design [name=name]", "差旅規範更新");
    await p.selectOption("#design [name=level]", "L2");
    await p.selectOption("#design [name=otherwise]", "deny");
    await p.fill("#design [name=find]", "財務部");
    await p.fill("#design [name=replacement]", "會計部");
    await p.dragAndDrop("[data-add=trim]", "[data-drop='0']");
    await p.waitForSelector("#pipeline .step:nth-of-type(4)");
    await p.click("[data-add=append]");
    await p.fill("#pipeline [name=value]", "內部文件");
    await p.dragAndDrop("[data-move='2']", "[data-drop='1']");
    assert.equal(await p.locator("#pipeline .step").count(), 3);
    await p.locator("#pipeline .step").nth(1).locator("[name=value]").waitFor();
    await p
      .locator("#pipeline .step")
      .nth(1)
      .locator("[data-shift='1']")
      .click();
    await p.locator("#pipeline .step").nth(2).locator("[name=value]").waitFor();
    await p.click("[data-add=uppercase]");
    await p.locator("[data-remove]").last().click();
    assert.equal(await p.locator("#pipeline .step").count(), 3);
    await p.click("#design button.primary");
    await p.getByText(/已儲存流程 #/).waitFor();
    const option = p
      .locator("#runFlow [name=doc] option")
      .filter({ hasText: name });
    await p.selectOption(
      "#runFlow [name=doc]",
      await option.getAttribute("value"),
    );
    await p.click("#simulate");
    await p.locator("#flowState").filter({ hasText: "追加一行" }).waitFor();
    await p.click("#runFlow .primary");
    await p.getByText(/任務 #.*待主管覆核/).waitFor();
    if (process.env.SHOTS)
      await p.screenshot({ path: "docs/assets/flows.png" });
    await p.click("#convert");
    await p.getByText(/已帶入步驟/).waitFor();
    await p.waitForSelector(".react-flow__node .block");
    assert.equal(await p.locator(".react-flow__node").count(), 8);
    await p.getByRole("button", { name: "快速編輯", exact: true }).click();
    assert.equal(await p.inputValue("#design [name=find]"), "財務部");
    p.once("dialog", (d) => d.accept());
    await p.getByRole("button", { name: "工作區", exact: true }).click();
    await role("MGR-02", "下載申請簽核");
    await section("inbox");
    await p.locator(".fileline").filter({ hasText: "追加一行" }).waitFor();
    await p.click("[data-job][value=yes]");
    await p.getByText("待處理 · 0").waitFor();
    await role("FIN-17", "我的文件");
    for (
      let i = 0;
      i < 60 && !(await p.getByText(name + "　v2", { exact: true }).count());
      i++
    ) {
      await p.waitForTimeout(1000);
      await p.click("#refresh");
      await p.locator("#refresh:enabled").waitFor();
    }
    await p
      .getByText(name + "　v2", { exact: true })
      .first()
      .waitFor();
    await section("library");
    await row.locator("[data-compare]").click();
    await p.locator("#diff").filter({ hasText: "差異行號" }).waitFor();
    await row.locator("input").check();
    await p.click("[data-op=trash]");
    await row.locator("[data-restore]").click();
    await row.locator("input").waitFor();
    await role("SOC-04", "交付證據調查");
    await section("risk");
    await p.getByText(/服務正常/).waitFor();
    assert.deepEqual(errors, []);
    console.log(
      "Filing, grounded answer, approval, Langflow publication, diff, restore and SOC health passed",
    );
  } catch (e) {
    console.error(await p.locator("#message").textContent(), errors);
    throw e;
  } finally {
    await browser.close();
  }
})();
