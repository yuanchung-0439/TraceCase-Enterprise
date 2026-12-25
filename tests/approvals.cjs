// Approving, signing and sharing through the real interface, with the real engine, key and time-stamping service.
const assert = require("node:assert/strict");
const { mkdirSync, readFileSync, writeFileSync } = require("node:fs");
const path = require("node:path");
const { chromium } = require("playwright");
const {
  client,
  close,
  enter,
  join,
  pdf,
  pdfsig,
  secret,
  seed,
  start,
  until,
} = require("./platform-stack.cjs");

const shots = process.env.SHOTS;
if (shots) mkdirSync(shots, { recursive: true });

(async () => {
  const stack = await start();
  let browser;
  try {
    const { origin, admin, keys } = stack;
    const people = await seed(origin, admin);
    const root = await client(origin, admin.login, admin.password);
    const settle = (person) => enter(origin, person);
    const hire = (...about) => join(origin, root, people, ...about);
    const { fin, hr, ga } = people;
    await Promise.all([fin, hr, ga].map(settle));
    const writer = await hire("writer", "周雅婷", fin.space);
    const duties = ["Audit", "Security", "Records"];
    const guard = await hire("guard", "吳建宏", ga.space, duties);

    // Files are prepared without the browser. Uploading has its own journeys in spaces.cjs.
    const { call } = writer;
    const space = (await call("GET", "/api/spaces")).find(
      (s) => s.name === fin.space,
    );
    const types = await call("GET", "/api/document-types");
    const upload = async (name, body, { type, level, onto } = {}) => {
      const { id } = await call("POST", "/api/uploads", {
        spaceId: space.id,
        name,
        size: body.length,
        level,
        documentId: onto,
        baseVersion: onto && 1,
      });
      await call.raw("PUT", `/api/uploads/${id}/chunks/1`, body, {});
      const made = await call("POST", `/api/uploads/${id}/complete`, {});
      const at = "/api/documents/" + made.documentId;
      await until(async () => {
        const { versions } = await call("GET", at);
        return versions[0].safety === "Available";
      }, name);
      if (type) {
        const { revision, responsible } = await call("GET", at);
        const typeId = types.find((t) => t.name === type).id;
        const change = { name, responsibleId: responsible.id, typeId };
        await call("PATCH", at, change, revision);
      }
      return made;
    };
    const send = async (versionId, kind = "Publish", terms) => {
      const reason = "年度修訂";
      const input = { kind, versionId, reason, terms };
      const { id } = await call("POST", "/api/approvals", input);
      await reached(id, "Open");
      return id;
    };
    const reached = (id, ...states) =>
      until(async () => {
        const { state } = await call("GET", "/api/approvals/" + id);
        return states.includes(state);
      }, `${id} ${states}`);
    const agree = async (person, id) => {
      await person.call("POST", "/api/auth/confirm", {
        password: person.password,
      });
      await person.call("POST", `/api/approvals/${id}/approve`, {});
    };
    const text = (s) => Buffer.from(s);
    const rule = async () => {
      const name = "採購管理辦法.pdf";
      const one = await upload(
        name,
        pdf("Rule one stays the same.", "The limit is 10000 dollars."),
        { type: "制度" },
      );
      const id = await send(one.versionId);
      await agree(fin, id);
      await agree(guard, id);
      await reached(id, "Done");
      return upload(
        name,
        pdf("Rule one stays the same.", "The limit is 50000 dollars."),
        { onto: one.documentId },
      );
    };
    const form = { type: "內部表單" };
    const [policy, back, passed, joined, absent, secretFile, lowered, open] =
      await Promise.all([
        rule(),
        upload("請假單.txt", text("請假單第一版"), form),
        upload("轉派單.txt", text("轉派用表單"), form),
        upload("加簽單.txt", text("加簽用表單"), form),
        upload("代理單.txt", text("代理用表單"), form),
        upload("往來銀行名單.txt", text("甲銀行"), { level: "L4" }),
        upload("廠商名單.txt", text("甲公司"), { level: "L4" }),
        upload("評選結果.txt", text("第一順位為甲公司"), { level: "L2" }),
      ]);
    console.log("prepared");

    browser = await chromium.launch({
      channel: process.env.BROWSER_CHANNEL || undefined,
    });
    const errors = [];
    const visit = async (person, options = {}) => {
      const context = await browser.newContext({
        baseURL: origin,
        locale: "zh-TW",
        timezoneId: "America/Los_Angeles", // Everything still goes by the day in Taipei.
        viewport: { width: 1360, height: 900 },
        ...options,
      });
      const page = await context.newPage();
      // Waits may include work by the engine, which takes its time on a busy machine.
      page.setDefaultTimeout(25000);
      page.on("pageerror", (e) => errors.push(String(e)));
      page.on("console", (m) => {
        if (m.type() === "error" && !/Failed to load resource/.test(m.text()))
          errors.push(m.text());
      });
      if (person) {
        // One after another: more than five at once look like somebody guessing the password.
        const before = person.entering;
        person.entering = (async () => {
          await before?.catch(() => {});
          await page.goto("/");
          await page.getByLabel("帳號").fill(person.login);
          await page.getByLabel("密碼", { exact: true }).fill(person.password);
          await page.getByRole("button", { name: "登入" }).click();
          await page.getByRole("heading", { level: 1, name: /安$/ }).waitFor();
        })();
        await person.entering;
      }
      return page;
    };
    const shot = async (page, name) =>
      shots && page.screenshot({ path: `${shots}/a${name}.png` });
    const button = (at, name) => at.getByRole("button", { name, exact: true });
    const row = (page, name) => page.getByRole("row").filter({ hasText: name });
    const heading = (page, name) =>
      page.getByRole("heading", { level: 1, name });
    const trail = (at) => at.getByRole("list", { name: "會經過的關卡" });
    const progress = (page) => page.getByRole("list", { name: "簽核進度" });
    const approve = async (page, person, comment) => {
      await button(page, "核准").click();
      const ask = page.getByRole("dialog");
      if (comment) await ask.getByLabel(/^意見/).fill(comment);
      const again = ask.getByLabel(/^輸入密碼/);
      if (await again.count()) await again.fill(person.password);
      await button(ask, "確認核准").click();
      await heading(page, "簽核").waitFor();
      await row(page, "已核准").or(row(page, "進行中")).first().waitFor();
    };
    const saved = async (page, click) => {
      const waiting = page.waitForEvent("download");
      await click();
      return readFileSync(await (await waiting).path());
    };

    // 1 to 3. A policy from the editor to a signed file in force.
    const publishing = async () => {
      const editor = await visit(writer);
      await editor.goto("/documents/" + policy.documentId);
      await editor.getByText("其他成員目前看到的是生效中的 v1").waitFor();
      await button(editor, "送審").click();
      const ask = editor.getByRole("dialog");
      await ask.getByLabel("送件說明").fill("報價門檻調整");
      await trail(ask).getByText(fin.name).waitFor();
      await trail(ask).getByText(guard.name).waitFor();
      await trail(ask).getByText("公司簽章", { exact: true }).waitFor();
      await shot(editor, "01-submit");
      await button(ask, "送審").click();
      await editor.getByText(/審核中，等待.*決定/).waitFor();
      assert.equal(await editor.getByLabel("上傳新版").count(), 0);
      await shot(editor, "02-in-review");
      console.log("1 submitting shows who decides");

      const boss = await visit(fin);
      await boss.getByRole("button", { name: /^通知/ }).click();
      const notices = boss.getByRole("dialog", { name: "通知" });
      await notices
        .getByRole("link", { name: /採購管理辦法/ })
        .first()
        .waitFor();
      await shot(boss, "03-notices");
      await notices
        .getByRole("link", { name: /採購管理辦法/ })
        .first()
        .click();
      await heading(boss, "採購管理辦法.pdf").waitFor();
      const page = boss.getByRole("img", { name: "第 1 頁" });
      await page.waitFor();
      await until(() => page.evaluate((i) => i.naturalWidth > 0), "The page");
      await shot(boss, "04-sign");
      await button(boss, "只看差異").click();
      await boss.getByText("有 1 處不同").waitFor();
      assert.equal(await boss.locator("del").last().innerText(), "10000");
      assert.equal(await boss.locator("ins").last().innerText(), "50000");
      await shot(boss, "05-changes");
      await button(boss, "核准").click();
      const wrong = boss.getByRole("dialog");
      await wrong.getByLabel(/^輸入密碼/).fill("not the password");
      await button(wrong, "確認核准").click();
      await wrong.getByRole("alert").waitFor();
      await shot(boss, "06-confirm");
      await button(wrong, "取消").click();
      await approve(boss, fin, "同意，門檻以未稅計算。");
      await shot(boss, "07-finished");
      console.log("2 manager reads, confirms and approves");

      const auditor = await visit(guard);
      await auditor
        .getByRole("navigation", { name: "主選單" })
        .getByRole("link", { name: /^簽核/ })
        .click();
      await row(auditor, "採購管理辦法.pdf").getByRole("link").click();
      await progress(auditor).getByText("同意，門檻以未稅計算。").waitFor();
      await approve(auditor, guard);
      // Nobody reloads the editor's page.
      await editor
        .getByRole("complementary")
        .locator("dl")
        .getByText("生效中")
        .waitFor();
      await editor.getByRole("tab", { name: "簽核" }).click();
      await progress(editor)
        .getByText(/蓋章，已驗證/)
        .waitFor();
      await shot(editor, "08-in-force");
      const file = await saved(editor, () =>
        button(editor, "下載已簽章 PDF").click(),
      );
      writeFileSync(path.join(keys, "ui.pdf"), file);
      assert.match(pdfsig(keys, "ui.pdf"), /Signature is Valid/);
      await boss.goto("/documents/" + policy.documentId);
      await button(boss, "更多").click();
      await button(boss, "廢止").click();
      const end = boss.getByRole("dialog");
      await end.getByLabel("廢止原因").fill("改用新制度");
      await button(end, "廢止").click();
      await boss.getByText("這份文件已廢止，其他成員看不到。").waitFor();
      await shot(boss, "09-retired");
      console.log("3 signed, in force, then retired");
    };

    // The pages list of cases needs no more than one person each, so these run beside each other.
    const returning = async () => {
      const id = await send(back.versionId);
      const boss = await visit(fin);
      await boss.goto("/approvals/" + id);
      await button(boss, "退回").click();
      const ask = boss.getByRole("dialog");
      await ask.getByLabel("退回原因").fill("請補上假別");
      await shot(boss, "10-return");
      await button(ask, "退回案件").click();
      await row(boss, "請假單.txt").getByText("已退回").waitFor();
      const editor = await visit(writer);
      await editor.getByRole("button", { name: /^通知/ }).click();
      await editor.getByRole("link", { name: /請假單.txt 已退回/ }).click();
      await progress(editor).getByText("請補上假別").waitFor();
      await shot(editor, "11-returned");
      await editor.getByRole("link", { name: "開啟文件" }).click();
      await editor.getByLabel("上傳新版").setInputFiles({
        name: "請假單.txt",
        mimeType: "text/plain",
        buffer: text("請假單第二版，含假別"),
      });
      await editor.getByText("v2", { exact: true }).first().waitFor();
      await button(editor, "送審").click();
      const again = editor.getByRole("dialog", { name: /v2$/ });
      await again.getByLabel("送件說明").fill("已補上假別");
      await button(again, "送審").click();
      await editor.getByText(/審核中，等待.*決定/).waitFor();
      console.log("4 returned, corrected and sent again");
    };

    const others = async () => {
      const [one, two] = await Promise.all([
        send(passed.versionId),
        send(joined.versionId),
      ]);
      const boss = await visit(fin);
      const pick = async (ask, label, person) => {
        await ask.getByLabel(label).fill(person.login);
        await ask.getByRole("listbox").getByRole("option").first().click();
      };
      await boss.goto("/approvals/" + one);
      await button(boss, "轉派").click();
      let ask = boss.getByRole("dialog");
      await pick(ask, "轉派給", ga);
      await ask.getByLabel("原因").fill("由總務決定");
      await shot(boss, "12-transfer");
      await button(ask, "轉派").click();
      await heading(boss, "簽核").waitFor();
      await row(boss, "轉派單.txt").waitFor({ state: "detached" });

      await boss.goto("/approvals/" + two);
      await button(boss, "加簽").click();
      ask = boss.getByRole("dialog");
      await pick(ask, "加簽給", ga);
      await button(ask, "加簽").click();
      await progress(boss).getByText(ga.name).waitFor();
      await approve(boss, fin);

      const other = await visit(ga);
      await other.goto("/approvals");
      await row(other, "轉派單.txt").getByRole("link").click();
      await progress(other).getByText("由總務決定").waitFor();
      await approve(other, ga);
      await other.goto("/approvals/" + two);
      await approve(other, ga);
      await Promise.all([reached(one, "Done"), reached(two, "Done")]);

      const three = await send(absent.versionId);
      const away = await visit(fin);
      await away.getByRole("link", { name: "個人設定" }).click();
      await pick(away, "代理人", hr);
      const today = new Date().toLocaleDateString("sv", {
        timeZone: "Asia/Taipei",
      });
      assert.equal(await away.getByLabel("從").inputValue(), today);
      await away.getByLabel("到", { exact: true }).fill(today);
      await button(away, "儲存代理人").click();
      await away.getByRole("listitem").filter({ hasText: hr.name }).waitFor();
      await shot(away, "13-personal");
      const stand = await visit(hr);
      await stand.goto("/approvals");
      await row(stand, "代理單.txt").getByText(`代理${fin.name}`).waitFor();
      await shot(stand, "14-inbox");
      await row(stand, "代理單.txt").getByRole("link").click();
      await approve(stand, hr);
      await reached(three, "Done");
      const { steps } = await call("GET", "/api/approvals/" + three);
      assert.equal(steps[0].seats[0].decisions[0].onBehalfOf.name, fin.name);
      console.log("5 passed on, joined and stood in for");
    };

    const passes = async () => {
      const editor = await visit(writer);
      await editor.goto("/documents/" + secretFile.documentId);
      await button(editor, "申請下載").click();
      const ask = editor.getByRole("dialog");
      await ask.getByLabel("用途").fill("核對帳號");
      await trail(ask).getByText(fin.name).waitFor();
      await shot(editor, "15-ask-download");
      await button(ask, "送出申請").click();
      await editor.getByText(/下載申請已送出/).waitFor();
      const boss = await visit(fin);
      await boss.goto("/approvals");
      await row(boss, "往來銀行名單.txt").getByRole("link").click();
      await boss.getByText("核對帳號").waitFor();
      await approve(boss, fin);
      const file = await saved(editor, () => button(editor, "下載").click());
      assert.equal(file.toString(), "甲銀行");
      await button(editor, "申請下載").waitFor();
      await assert.rejects(
        call("POST", `/api/versions/${secretFile.versionId}/download`, {}),
        /approval_required/,
      );
      console.log("6 one approved download");
    };

    const lowering = async () => {
      const editor = await visit(writer);
      await editor.goto("/documents/" + lowered.documentId);
      await button(editor, "申請調降分級").click();
      const ask = editor.getByRole("dialog");
      await ask.getByLabel("調降為").selectOption("L2");
      await ask.getByLabel("原因").fill("名單已公開");
      await trail(ask).getByText(guard.name).waitFor();
      await shot(editor, "16-ask-lower");
      await button(ask, "送出申請").click();
      await ask.waitFor({ state: "detached" });
      for (const person of [fin, guard]) {
        const page = await visit(person);
        await page.goto("/approvals");
        await row(page, "廠商名單.txt").getByRole("link").click();
        await page.getByText("L4 機密 調降為 L2 內部").waitFor();
        await approve(page, person);
      }
      const plain = button(editor, "下載");
      await plain.waitFor();
      assert.equal(
        (await saved(editor, () => plain.click())).toString(),
        "甲公司",
      );
      await button(editor, "更多").click();
      await button(editor, "刪除").click();
      await button(editor.getByRole("dialog"), "移到回收桶").click();
      await editor.waitForURL(/\/files\//);
      console.log("7 lower level, direct download, then deleted");
    };

    const outside = async () => {
      const editor = await visit(writer);
      await editor.goto("/documents/" + open.documentId);
      await button(editor, "對外分享").click();
      const ask = editor.getByRole("dialog");
      await ask.getByLabel("收件人").fill("乙公司，林小姐");
      await ask.getByLabel("最多下載次數").fill("2");
      await ask.getByLabel("用途").fill("評選通知");
      await trail(ask).getByText(fin.name).waitFor();
      await shot(editor, "17-ask-external");
      await button(ask, "送出申請").click();
      await ask.waitFor({ state: "detached" });
      const boss = await visit(fin);
      await boss.goto("/approvals");
      await row(boss, "評選結果.txt").getByRole("link").click();
      await boss.getByText("乙公司，林小姐").waitFor();
      await approve(boss, fin);
      await editor.goto("/approvals/finished");
      await row(editor, "評選結果.txt").getByRole("link").click();
      await button(editor, "取得連結").click();
      const address = await editor
        .getByRole("textbox", { name: "下載連結" })
        .inputValue();
      assert.match(address, /^https:\/\/files\.example\.test\/s\//);
      await shot(editor, "18-address");
      const stranger = await visit();
      const at = new URL(address).pathname;
      await stranger.goto(at);
      await shot(stranger, "19-outside");
      const file = await saved(stranger, () =>
        stranger.getByRole("button", { name: "下載檔案" }).click(),
      );
      assert.equal(file.toString(), "第一順位為甲公司");
      await editor.goto("/documents/" + open.documentId);
      await editor.getByRole("tab", { name: "分享" }).click();
      const item = editor.getByRole("listitem").filter({ hasText: "乙公司" });
      await item.getByText("已下載 1 次").waitFor();
      await shot(editor, "20-links");
      await button(item, "撤銷").click();
      await item.getByText("已撤銷").waitFor();
      await stranger.goto(at);
      await heading(stranger, "這個連結無法使用").waitFor();
      console.log("8 outside link, then revoked");
    };

    const hidden = async () => {
      const file = await upload("內部公文.txt", text("內部公文"), form);
      const id = await send(file.versionId);
      const other = await visit(ga);
      await other.goto("/approvals/" + id);
      await heading(other, "找不到這個案件").waitFor();
      await shot(other, "21-not-found");
      console.log("9 other departments find nothing");
    };

    const keyboard = async () => {
      const file = await upload("鍵盤.txt", text("只用鍵盤"), form);
      await send(file.versionId);
      const keys = await visit(fin);
      const reach = async (target) => {
        for (let i = 0; i < 90; i++) {
          if (
            await target
              .evaluate((e) => e === document.activeElement)
              .catch(() => false)
          )
            return;
          await keys.keyboard.press("Tab");
        }
        throw Error("The keyboard cannot reach " + target);
      };
      const press = async (target) => {
        await target.waitFor();
        await reach(target);
        await keys.keyboard.press("Enter");
      };
      await press(
        keys
          .getByRole("navigation", { name: "主選單" })
          .getByRole("link", { name: /^簽核/ }),
      );
      await press(row(keys, "鍵盤.txt").getByRole("link"));
      await press(button(keys, "核准"));
      const ask = keys.getByRole("dialog");
      await reach(ask.getByLabel(/^輸入密碼/));
      await keys.keyboard.type(fin.password);
      await press(button(ask, "確認核准"));
      await row(keys, "鍵盤.txt").getByText("已核准").waitFor();
      console.log("10 keyboard only");
    };

    const phone = async () => {
      const file = await upload("手機.txt", text("在手機上核准"), form);
      const id = await send(file.versionId);
      const small = await visit(fin, {
        viewport: { width: 390, height: 844 },
        hasTouch: true,
        isMobile: true,
      });
      const fits = async (what) =>
        assert.equal(
          await small.evaluate(
            () =>
              document.documentElement.scrollWidth -
              document.documentElement.clientWidth,
          ),
          0,
          what,
        );
      await small.getByRole("link", { name: /^簽核/ }).first().click();
      await row(small, "手機.txt").waitFor();
      await fits("inbox");
      await shot(small, "22-phone-inbox");
      await row(small, "手機.txt").getByRole("link").click();
      await heading(small, "手機.txt").waitFor();
      await button(small, "核准").waitFor();
      await fits("case");
      await shot(small, "23-phone-sign");
      await button(small, "更多").click();
      await button(small, "轉派").waitFor();
      await small.keyboard.press("Escape");
      await approve(small, fin);
      await reached(id, "Done");
      console.log("10 phone");
    };

    const silent = async () => {
      const file = await upload("斷線.txt", text("事件串流中斷"), form);
      const editor = await visit(writer);
      await editor.goto("/documents/" + file.documentId);
      const id = await send(file.versionId);
      await editor.route("**/api/events", (r) => r.abort());
      await editor.reload();
      await editor.getByText(/審核中，等待.*決定/).waitFor();
      // Nobody touches the page from here on, so nothing it asks for may count as activity.
      const asked = [];
      editor.on("request", (r) => {
        if (r.url().includes("/api/") && !r.url().endsWith("/events"))
          asked.push([r.url(), r.headers()["x-background"]]);
      });
      await agree(fin, id);
      await editor
        .getByRole("complementary")
        .locator("dl")
        .getByText("生效中")
        .waitFor();
      assert.ok(asked.length > 0);
      assert.deepEqual(
        asked.filter(([, background]) => background !== "1"),
        [],
      );
      console.log("11 updates without the event stream");
    };

    // Records staff: types, routes and cases that cannot continue.
    const records = async () => {
      const page = await visit(guard);
      await page.getByRole("link", { name: "管理", exact: true }).click();
      await page.getByRole("link", { name: "文件類型" }).click();
      await button(page, "建立類型").click();
      let ask = page.getByRole("dialog");
      await ask.getByLabel("名稱").fill("會議紀錄");
      await button(ask, "建立類型").click();
      await row(page, "會議紀錄").getByText("尚未設定").waitFor();
      await shot(page, "24-types");
      await page.getByRole("link", { name: "簽核流程" }).first().click();
      await button(page, "新增流程").click();
      ask = page.getByRole("dialog");
      await ask.getByLabel("文件類型").selectOption({ label: "會議紀錄" });
      await ask.getByLabel("關卡名稱").first().fill("部門主管");
      await ask
        .getByLabel("由誰核准")
        .first()
        .selectOption("DepartmentManager");
      await button(ask, "新增關卡").click();
      await ask.getByLabel("關卡名稱").nth(1).fill("稽核");
      await ask.getByLabel("由誰核准").nth(1).selectOption("Duty:Audit");
      await ask.getByLabel("什麼時候需要這一關").nth(1).selectOption("amount");
      await ask.getByLabel("金額（新臺幣）").fill("500000");
      await shot(page, "25-route");
      await button(ask, "儲存流程").click();
      await ask.waitFor({ state: "detached" });
      await row(page, "會議紀錄").getByText("稽核").waitFor();
      await shot(page, "26-routes");

      const leaver = await hire("leaver", "許文彥", fin.space);
      const file = await upload("改派單.txt", text("改派用表單"), form);
      const id = await send(file.versionId);
      const found = await fin.call(
        "GET",
        "/api/directory?q=" + encodeURIComponent(leaver.login),
      );
      await fin.call("POST", `/api/approvals/${id}/transfer`, {
        personId: found.people[0].id,
        comment: "請處理",
      });
      const { items } = await root(
        "GET",
        "/api/admin/people?q=" + encodeURIComponent(leaver.login),
      );
      const gone = `/api/admin/people/${items[0].id}`;
      await root("PATCH", gone, { active: false }, items[0].revision);
      await page.getByRole("link", { name: /^無法繼續的案件/ }).click();
      await row(page, "改派單.txt").getByRole("button").click();
      ask = page.getByRole("dialog");
      await ask.getByLabel("改派給").fill(ga.login);
      await ask.getByRole("listbox").getByRole("option").first().click();
      await ask.getByLabel("原因").fill("原簽核人已離職");
      await shot(page, "27-stuck");
      await button(ask, "改派").click();
      await row(page, "改派單.txt").waitFor({ state: "detached" });
      const waiting = await ga.call("GET", "/api/inbox");
      assert.ok(waiting.items.some((i) => i.id === id));
      const broken = await upload("失敗單.txt", text("無法完成"), form);
      const stuck = await send(broken.versionId);
      stack.sql(
        `update approvals set state = 6, problem = 'check_failed' where id = '${stuck}'`,
      );
      const chief = await visit(admin);
      await chief.goto("/admin/stuck");
      await row(chief, "失敗單.txt").getByText("簽章沒有通過驗證。").waitFor();
      await button(chief, "結束 失敗單.txt").click();
      ask = chief.getByRole("dialog");
      await ask.getByLabel("結束原因").fill("原檔已損壞");
      await shot(chief, "28-end-case");
      await button(ask, "結束案件").click();
      await row(chief, "失敗單.txt").waitFor({ state: "detached" });
      const freed = await call("GET", "/api/documents/" + broken.documentId);
      assert.equal(freed.versions[0].stage, "Draft");
      console.log("12 types, routes and stuck cases");
    };

    const only = process.env.ONLY?.split(",");
    const all = { publishing, returning, others, passes, lowering, outside };
    Object.assign(all, { hidden, keyboard, phone, silent, records });
    const results = await Promise.allSettled(
      Object.entries(all)
        .filter(([name]) => !only || only.includes(name))
        .map(([name, journey]) =>
          journey().catch((error) => {
            throw Error(`${name}: ${error.stack}`);
          }),
        ),
    );
    const failed = results.filter((r) => r.status === "rejected");
    for (const { reason } of failed.slice(1)) console.error(reason);
    if (failed.length) throw failed[0].reason;
    assert.deepEqual(errors, []);
    console.log(only ? "Chosen journeys passed." : "All journeys passed.");
  } catch (error) {
    if (shots && browser)
      for (const [i, c] of browser.contexts().entries())
        for (const p of c.pages())
          await p
            .screenshot({ path: `${shots}/a-failed-${i}.png` })
            .catch(() => {});
    throw error;
  } finally {
    stack.stop();
    await close(browser);
  }
})().then(
  () => process.exit(),
  (error) => {
    console.error(error);
    process.exit(1);
  },
);
