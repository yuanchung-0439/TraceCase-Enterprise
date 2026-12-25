// Editing together, discussing and searching through the real interface. Needs the real online editor, so it runs
// through failover.sh.
const assert = require("node:assert/strict");
const { mkdirSync } = require("node:fs");
const { BASE_URL, container, docker, until } = require("./containers.cjs");
const { launch, office } = require("./editor-page.cjs");
const { client, enter, join, seed } = require("./platform-stack.cjs");

const { ADMIN_LOGIN, ADMIN_PASSWORD, SHOTS } = process.env;
if (SHOTS) mkdirSync(SHOTS, { recursive: true });

(async () => {
  const admin = { login: ADMIN_LOGIN, password: ADMIN_PASSWORD };
  const people = await seed(BASE_URL, admin);
  const root = await client(BASE_URL, admin.login, admin.password);
  const boss = await enter(BASE_URL, people.fin);
  const other = await enter(BASE_URL, people.ga);
  const writer = await join(
    ...[BASE_URL, root, people, "writer", "周雅婷", boss.space],
  );
  const { call } = boss;
  const { available, file, newest, text } = await office(boss);

  const browser = await launch();
  const errors = [];
  const pages = [];
  /** A page of one person, already signed in. */
  const signedIn = new Map(); // Once for each person. The platform slows down repeated sign-ins.
  const signIn = async (person) => {
    const context = await browser.newContext({ baseURL: BASE_URL });
    const page = await context.newPage();
    await page.goto("/");
    await page.getByLabel("帳號").fill(person.login);
    await page.getByLabel("密碼", { exact: true }).fill(person.password);
    await page.getByRole("button", { name: "登入" }).click();
    await page.getByRole("heading", { level: 1, name: /安$/ }).waitFor();
    const state = await context.storageState();
    void context.close();
    return state;
  };
  const open = async (person, options = {}) => {
    if (!signedIn.has(person)) signedIn.set(person, signIn(person));
    const context = await browser.newContext({
      ...{ baseURL: BASE_URL, locale: "zh-TW" },
      storageState: await signedIn.get(person),
      ...{ viewport: { width: 1360, height: 900 }, ...options },
    });
    const page = await context.newPage();
    pages.push(page);
    // The first files after the editing service starts take 10 s longer to open, and more on a busy machine.
    page.setDefaultTimeout(90_000);
    page.on("pageerror", (e) => errors.push(`${person.name}: ${e}`));
    page.on("console", (m) => {
      // Refused requests are expected below. What the editor itself says is not ours.
      const ours = m.location().url.startsWith(BASE_URL);
      if (ours && m.type() === "error" && !/Failed to load/.test(m.text()))
        errors.push(m.text());
    });
    await page.goto("/");
    await page.getByRole("heading", { level: 1, name: /安$/ }).waitFor();
    return page;
  };
  const shot = async (page, name) =>
    SHOTS && page.screenshot({ path: `${SHOTS}/c-${name}.png` });
  const button = (page, name) =>
    page.getByRole("button", { name, exact: true });
  const see = (page, words) => page.getByText(words).first().waitFor();
  const visit = (page, id) => page.goto("/documents/" + id);
  const more = async (page, name) => {
    await button(page, "更多").click();
    await page.getByRole("button", { name }).click();
  };
  const notice = async (page, words) => {
    await page.getByRole("button", { name: /^通知，/ }).click();
    await page.getByRole("dialog").getByRole("link", { name: words }).click();
  };
  const upload = async (space, name, lines) => {
    const body = Buffer.from(lines.join("\n"));
    const target = { spaceId: space, name, size: body.length };
    const { id } = await call("POST", "/api/uploads", target);
    await call.raw("PUT", `/api/uploads/${id}/chunks/1`, body);
    const made = await call("POST", `/api/uploads/${id}/complete`, {});
    await available(made.documentId, 1);
    return made.documentId;
  };

  /** The editor of the page: ready, then the cursor at the end of the text. */
  const saved = (page) =>
    page.getByRole("status").filter({ hasText: "已儲存" }).waitFor();
  const cursor = async (page) => {
    await saved(page);
    const box = await page.getByTitle("文件編輯區").boundingBox();
    // The document fills the window below the bar.
    assert.ok(box.height > 700, `the editor is ${box.height} high`);
    await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
    await page.keyboard.press("Control+End");
  };
  const write = async (page, line) => {
    await cursor(page);
    await page.keyboard.press("Enter");
    await page.keyboard.type(line, { delay: 15 });
    await page.getByRole("status").filter({ hasText: "正在儲存" }).waitFor();
    await saved(page);
  };
  const finish = async (page) => {
    await button(page, "完成編輯").click();
    await page.getByRole("tab", { name: "版本" }).waitFor();
  };

  const editing = async () => {
    // 1. Two people in one document. When both have left, there is one new version with the text of both.
    const id = await file("差旅費管理辦法.docx", "第一條 出差應於三日前申請。");
    const [one, two] = await Promise.all([open(boss), open(writer)]);
    await visit(one, id);
    await button(one, "線上編輯").click();
    await saved(one);
    await visit(two, id);
    await see(two, `${boss.name}正在線上編輯。`);
    assert.equal(await two.getByLabel("上傳新版").count(), 0);
    await shot(two, "1-others-edit");
    await button(two, "加入編輯").click();
    await write(one, "惠如寫的一段");
    await write(two, "雅婷寫的一段");
    const list = one.getByRole("button", { name: /^2 人正在編輯/ });
    await list.click();
    await see(one, "所有人都離開後，平台會檢測這次的修改");
    await shot(one, "1-people");
    await one.keyboard.press("Escape");

    // The platform cannot be reached for a while. The page says so and goes on by itself.
    const blocked = "**/api/documents/*/editors";
    await two.route(blocked, (r) => r.abort());
    await see(two, "暫時連不上平台。");
    assert.ok(await button(two, "完成編輯").isDisabled());
    await shot(two, "1-lost");
    await two.unroute(blocked);
    await saved(two);

    await finish(one);
    await see(one, `${writer.name}正在線上編輯。`);
    await finish(two);
    await see(two, /修改正在(存成新版本|檢測)/);
    await shot(two, "1-done");
    await available(id, 2);
    const written = await text(id);
    assert.match(written, /惠如寫的一段/);
    assert.match(written, /雅婷寫的一段/);
    await two.getByRole("tabpanel").getByText("線上編輯").waitFor();
    assert.equal((await newest(id)).editors.length, 2);
    console.log("1 two people edit one document");
  };

  // 2. A private key stops the new version. The work is kept, corrected and then passes.
  const refusing = async () => {
    const id = await file("系統交接說明.docx", "一、帳號由資訊部保管。");
    const [one, two] = await Promise.all([open(boss), open(writer)]);
    await visit(one, id);
    await button(one, "線上編輯").click();
    await write(one, "-----BEGIN RSA PRIVATE KEY-----");
    await finish(one);
    const held = one.getByText(
      "這次的修改沒有成為新版本，因為裡面含有密碼或金鑰。",
    );
    // The platform waits half a minute for a last save before it inspects.
    await held.waitFor({ timeout: 90_000 });
    await shot(one, "2-held");
    // Others may know that it is blocked, not why.
    await visit(two, id);
    await see(two, "有一次線上編輯還沒完成。");
    assert.equal(await two.getByText("密碼或金鑰").count(), 0);
    await one.getByRole("link", { name: "開啟並修正" }).click();
    await cursor(one);
    for (let i = 0; i < 31; i++) await one.keyboard.press("Backspace");
    await one.keyboard.type("改用密碼管理工具", { delay: 15 });
    await one.getByRole("status").filter({ hasText: "正在儲存" }).waitFor();
    await saved(one);
    await finish(one);
    await until(
      async () => {
        const v = await newest(id);
        return v.safety === "Available" && v.number > 1;
      },
      "the corrected version",
      90,
    );
    assert.match(await text(id), /改用密碼管理工具/);
    assert.equal(await held.count(), 0);
    console.log("2 refused content is kept and corrected");
  };

  // Someone loses access while editing with others.
  const removing = async () => {
    const id = await file("供應商名單.docx", "甲公司");
    const { people: found } = await call(
      "GET",
      "/api/directory?q=" + encodeURIComponent(other.name),
    );
    const share = await call("POST", `/api/documents/${id}/shares`, {
      ...{ kind: "Person", principalId: found[0].id, role: "Editor" },
    });
    const [one, two] = await Promise.all([open(boss), open(other)]);
    await visit(one, id);
    await button(one, "線上編輯").click();
    await visit(two, id);
    await button(two, "加入編輯").click();
    await one.getByRole("button", { name: /^2 人正在編輯/ }).waitFor();
    await cursor(two);
    await call("DELETE", `/api/grants/${share.id}`);
    await two.getByRole("heading", { name: "找不到文件" }).waitFor();
    await one.getByRole("button", { name: /^1 人正在編輯/ }).waitFor();
    await write(one, "乙公司");
    await finish(one);
    await available(id, 2);
    assert.match(await text(id), /乙公司/);
    console.log("12 someone who lost access leaves, the others stay");
  };

  // Whoever leaves the desk is asked before the page goes on keeping them signed in.
  const resting = async () => {
    const id = await file("值班表.docx", "早班");
    const page = await open(boss);
    await page.context().clock.install();
    const said = [];
    page.on("request", (r) => {
      if (r.method() === "POST" && r.url().endsWith("/editors"))
        said.push(r.headers()["x-background"] ? "away" : "here");
    });
    const next = async (minutes) => {
      await page.context().clock.runFor(minutes * 60_000);
      said.length = 0;
      await page.context().clock.runFor(16_000);
      await until(() => said.length, "a report");
      return said.at(-1);
    };
    await page.goto(`/documents/${id}/edit`);
    await saved(page);
    assert.equal(await next(0), "here");
    assert.equal(await next(17), "away");
    await shot(page, "13-idle");
    await page.getByRole("button", { name: "繼續編輯" }).press("Enter");
    assert.equal(await next(0), "here");
    console.log("13 leaving the desk");
  };

  const borrowing = async () => {
    // 3. Check out, and give back with the next version.
    const id = await file("合約管理流程.docx", "第一條 合約應先審閱。");
    const [mine, theirs] = await Promise.all([open(writer), open(boss)]);
    await visit(mine, id);
    await more(mine, /^簽出編輯/);
    await shot(mine, "3-check-out");
    const [copy] = await Promise.all([
      mine.waitForEvent("download"),
      button(mine, "簽出並下載").click(),
    ]);
    assert.equal(copy.suggestedFilename(), "合約管理流程.docx");
    await see(mine, "你已簽出這份文件，");
    await shot(mine, "3-mine");
    await visit(theirs, id);
    const lock = `^${writer.name}已簽出這份文件，最晚(今天|明天)`; // In 8 hours.
    await see(theirs, new RegExp(lock));
    assert.ok(await button(theirs, "線上編輯").isDisabled());
    assert.equal(await theirs.getByLabel("上傳新版").count(), 0);
    await shot(theirs, "3-theirs");
    await mine.getByLabel("上傳新版並歸還").setInputFiles({
      name: "合約管理流程.docx",
      mimeType: "application/octet-stream",
      buffer: Buffer.from(
        require("./platform-stack.cjs").docx("第一條 合約應先由法務審閱。"),
      ),
    });
    await available(id, 2);
    await mine.getByText("你已簽出這份文件，").waitFor({ state: "detached" });
    await theirs.reload();
    await button(theirs, "線上編輯").waitFor();
    assert.ok(await button(theirs, "線上編輯").isEnabled());
    console.log("3 check out and give back");

    // 4. A manager ends it when someone forgot.
    await more(mine, /^簽出編輯/);
    await button(mine, "簽出並下載").click();
    await see(mine, "你已簽出這份文件，");
    await mine.goto("/");
    const work = mine.getByRole("region", { name: "你正在處理的文件" });
    await work.getByText("合約管理流程.docx").waitFor();
    await theirs.reload();
    await button(theirs, "解除簽出").click();
    await shot(theirs, "4-release");
    await theirs.getByRole("dialog").getByText("解除簽出").last().click();
    await theirs.getByText("已簽出").waitFor({ state: "detached" });
    await notice(mine, /已由管理者解除簽出/);
    await mine
      .getByRole("heading", { level: 1, name: "合約管理流程.docx" })
      .waitFor();
    assert.equal(await mine.getByText("你已簽出").count(), 0);
    console.log("4 a manager ends a check-out");
  };

  const talking = async () => {
    // 5. Mention a colleague, who comes in through the notice and answers.
    const id = await file("零用金作業說明.docx", "小額支出由保管人彙整。");
    const [one, two] = await Promise.all([open(boss), open(writer)]);
    await visit(one, id);
    await one.getByRole("tab", { name: "討論" }).click();
    const box = one.getByLabel("新增留言");
    await box.fill(`單筆上限要寫多少？@${writer.login}`);
    await one.getByRole("option", { name: writer.name }).click();
    await shot(one, "5-mention");
    await button(one, "送出").click();
    await see(one, "單筆上限要寫多少？");
    await notice(two, /討論中提到你/);
    await see(two, "單筆上限要寫多少？");
    await button(two, "回覆").click();
    await two.getByLabel("回覆").last().fill("三千元");
    await button(two, "送出回覆").click();
    await see(one, "三千元");
    await shot(one, "5-talk");
    console.log("5 comment, mention and answer");

    // What someone is writing stays when they look something up, and when the thread is finished meanwhile.
    await button(two, "回覆").click();
    await two.getByLabel("回覆").last().fill("還沒寫完");
    await two.getByRole("tab", { name: "版本" }).click();
    await two.getByRole("tab", { name: "討論" }).click();
    assert.equal(await two.getByLabel("回覆").last().inputValue(), "還沒寫完");

    // 6. A task with a date. Whoever gave it hears when it is done.
    await box.fill("請補上三千元的上限。");
    await button(one, "交辦").click();
    await one.getByLabel("交辦給").fill(writer.login);
    await one.getByRole("option", { name: writer.name }).click();
    const today = new Date().toLocaleDateString("sv", {
      timeZone: "Asia/Taipei",
    });
    await one.getByLabel("期限（可不填）").fill(today);
    await shot(one, "6-task");
    await button(one, "交辦並送出").click();
    await see(one, "今天到期");
    const task = one
      .getByRole("tabpanel")
      .getByRole("listitem")
      .filter({ hasText: "請補上三千元的上限。" });
    await task.getByRole("button", { name: "回覆" }).click();
    await task.getByLabel("回覆").fill("改成五千元好了");
    await two.goto("/");
    const tasks = two.getByRole("region", { name: "交辦給你" });
    await tasks.getByText("請補上三千元的上限。").waitFor();
    await shot(two, "6-home");
    await tasks.getByRole("button", { name: /^完成「請補上/ }).click();
    await two.getByText("請補上三千元的上限。").waitFor({ state: "detached" });
    await task.getByText(`${writer.name}已完成`).waitFor();
    const reply = await task.getByLabel("回覆").inputValue();
    assert.equal(reply, "改成五千元好了");
    await button(task, "取消").click();
    await task.waitFor({ state: "hidden" });
    await one.goto("/");
    await notice(one, /交辦的事項已完成/);
    await one.getByRole("button", { name: /^已完成 1/ }).click();
    await see(one, `${writer.name}已完成`);
    await shot(one, "6-finished");
    console.log("6 a task from start to end");
  };

  const finding = async () => {
    const spaces = await call("GET", "/api/spaces");
    const space = spaces.find((s) => s.name === boss.space).id;
    const lines = Array.from(
      { length: 400 },
      (_, i) => `第 ${i + 1} 條 會議室應於使用前一日登記。`,
    );
    lines[390] = "出差人員應於返回後十四日內檢附單據辦理核銷。";
    await upload(space, "庶務管理要點.txt", lines);
    await until(async () => {
      const q = encodeURIComponent("檢附單據辦理核銷");
      return (await call("GET", "/api/search?q=" + q)).items.length === 1;
    }, "the index");

    // 7. Found by what it says. The snippet opens that very page.
    const [page, away] = await Promise.all([open(boss), open(other)]);
    const search = async (at, words) => {
      await at.getByLabel("搜尋文件").fill(words);
      await at.keyboard.press("Enter");
    };
    await search(page, "檢附單據");
    const hit = page.getByRole("listitem").filter({ hasText: "庶務管理要點" });
    assert.equal(await hit.locator("mark").innerText(), "檢附單據");
    await shot(page, "7-search");
    await hit.getByRole("link", { name: /^打開第 \d+ 頁/ }).click();
    await see(page, "出差人員應於返回後十四日內");
    assert.equal(await page.getByText(/^第 1 頁，共/).count(), 0);
    console.log("7 found by its text, opened at the page");

    // 8. The same words say nothing to another department.
    await search(away, "檢附單據");
    await away.getByRole("heading", { name: /沒有符合「檢附單據」/ }).waitFor();
    assert.equal(await away.getByText("庶務管理要點").count(), 0);
    await shot(away, "8-none");
    console.log("8 another department finds nothing");

    // 9. A question is answered with the original sentence, or with nothing.
    await search(page, "出差返回後幾日內要辦理核銷？");
    const quote = page.getByRole("blockquote").first();
    await quote.getByText("十四日內檢附單據").waitFor();
    await shot(page, "9-answer");
    await page.getByRole("link", { name: /庶務管理要點/ }).click();
    await see(page, "出差人員應於返回後十四日內");
    await search(page, "公司有補助健身房會費嗎？");
    await page
      .getByRole("heading", { name: "你看得到的文件裡沒有寫到" })
      .waitFor();
    await shot(page, "9-no-answer");
    console.log("9 a question and its source");
  };

  const handy = async () => {
    // 11. Without a mouse: search, open, comment, give a task.
    const id = await file("採購作業程序.docx", "採購前應取得三家報價。");
    const query = encodeURIComponent("三家報價");
    await until(async () => {
      const found = await call("GET", "/api/search?q=" + query);
      return found.items.length === 1;
    }, "the index");
    const keys = await open(boss);
    const focus = async (name, tag) => {
      for (let i = 0; i < 90; i++) {
        const at = await keys.evaluate(() => {
          const e = document.activeElement;
          const label = e.labels?.[0]?.innerText || e.innerText || "";
          return {
            text: (e.getAttribute("aria-label") || label).trim(),
            tag: e.getAttribute("role") || e.tagName.toLowerCase(),
            ring: getComputedStyle(e).outlineStyle !== "none",
          };
        });
        if (at.text.startsWith(name) && at.tag === tag) {
          assert.ok(at.ring, `${name} has no visible focus`);
          return;
        }
        await keys.keyboard.press("Tab");
      }
      throw Error(`Tab never reached ${name}`);
    };
    await keys.keyboard.press("/");
    await keys.keyboard.type("三家報價");
    await keys.keyboard.press("Enter");
    await see(keys, "打開第 1 頁");
    await focus("打開第 1 頁", "a");
    await keys.keyboard.press("Enter");
    await keys.getByRole("tab", { name: "版本" }).waitFor();
    await focus("版本", "tab");
    await keys.keyboard.press("ArrowRight");
    await keys.getByLabel("新增留言").waitFor();
    await focus("新增留言", "textarea");
    await keys.keyboard.type(`請更新報價單。@${writer.login}`);
    await keys.getByRole("option", { name: writer.name }).waitFor();
    await keys.keyboard.press("Enter");
    await focus("交辦", "button");
    await keys.keyboard.press("Enter");
    await focus("交辦給", "combobox");
    await keys.keyboard.type(writer.login);
    await keys.getByRole("option", { name: writer.name }).waitFor();
    await keys.keyboard.press("Enter");
    await focus("交辦並送出", "button");
    await keys.keyboard.press("Enter");
    await see(keys, `交辦給${writer.name}`);

    // The same on a phone, which never scrolls sideways.
    const phone = await open(boss, { viewport: { width: 390, height: 844 } });
    const fits = async (what) =>
      assert.equal(
        await phone.evaluate(() => {
          const e = document.documentElement;
          return e.scrollWidth - e.clientWidth;
        }),
        0,
        what,
      );
    await fits("home");
    await shot(phone, "11-phone-home");
    await phone.getByRole("button", { name: "搜尋" }).click();
    await phone.keyboard.type("三家報價");
    await phone.keyboard.press("Enter");
    await see(phone, "採購前應取得");
    await fits("search");
    await shot(phone, "11-phone-search");
    await phone.getByRole("link", { name: /^採購作業程序/ }).click();
    await phone.getByRole("tab", { name: "討論" }).click();
    assert.equal(await button(phone, "線上編輯").count(), 0);
    await phone.getByLabel("新增留言").fill("手機也能留言");
    await fits("discussion");
    await button(phone, "送出").click();
    await see(phone, "手機也能留言");
    await shot(phone, "11-phone-talk");
    await phone.goto("/documents/" + id);
    await see(phone, "線上編輯需要使用電腦");
    await fits("document");
    await shot(phone, "11-phone-document");
    console.log("11 keyboard only, and on a phone");
  };

  const settle = async (...work) => {
    const failed = (await Promise.allSettled(work)).filter((r) => r.reason);
    for (const { reason } of failed.slice(1)) console.error(reason);
    if (failed.length) throw failed[0].reason;
  };
  try {
    // Only some of them: ONLY="finding handy" while working on one.
    const all = {
      ...{ editing, refusing, removing, resting },
      ...{ borrowing, talking, finding, handy },
    };
    const only = process.env.ONLY?.split(" ") ?? Object.keys(all);
    await settle(...only.filter((k) => all[k]).map((k) => all[k]()));

    // 14. The editor keeps a save to itself while the storage does not answer. Nobody may be told that it is safe.
    if (!process.env.ONLY || only.includes("storage")) {
      const id = await file("盤點紀錄.docx", "倉庫一");
      const page = await open(boss);
      await page.goto(`/documents/${id}/edit`);
      await cursor(page);
      const status = page.getByRole("status");
      docker("pause", container("objects"));
      try {
        await page.keyboard.type("倉庫二", { delay: 15 });
        await status.filter({ hasText: "正在儲存" }).waitFor();
        await button(page, "完成編輯").click();
        for (let i = 0; i < 50; i++) {
          assert.match(await status.innerText(), /正在儲存/);
          await page.waitForTimeout(500);
        }
      } finally {
        docker("unpause", container("objects"));
      }
      await page.getByRole("tab", { name: "版本" }).waitFor();
      await available(id, 2);
      assert.match(await text(id), /倉庫二/);
      console.log("14 not saved before the platform has it");
    }

    // 10. Without the editor the way on is to check out. Last, because it takes the editor from everyone.
    if (!process.env.ONLY || only.includes("down")) {
      const id = await file("月報.docx", "十二月");
      const page = await open(boss);
      await visit(page, id);
      await button(page, "線上編輯").waitFor();
      docker("kill", container("office"));
      await button(page, "線上編輯").click();
      await see(page, "線上編輯暫時無法使用。");
      await shot(page, "10-down");
      await button(page, "簽出編輯").click();
      await button(page, "簽出並下載").click();
      await see(page, "你已簽出這份文件，");
      docker("start", container("office"));
      console.log("10 checking out while the editor is away");
    }
    assert.deepEqual(errors, []);
    console.log("All journeys passed.");
  } catch (error) {
    if (SHOTS)
      for (const [i, page] of pages.entries())
        await page
          .screenshot({ path: `${SHOTS}/c-failed-${i}.png` })
          .catch(() => {});
    throw error;
  }
  process.exit(); // Closing Chrome may wait for its own updater.
})().catch((error) => {
  console.error(error);
  process.exit(1);
});
