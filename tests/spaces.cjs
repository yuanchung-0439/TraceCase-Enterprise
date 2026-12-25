// Journeys through the real interface, with administration beside them. Uses BASE_URL with ADMIN_LOGIN and ADMIN_PASSWORD
// when given, otherwise starts its own platform.
const assert = require("node:assert/strict");
const { mkdirSync } = require("node:fs");
const { chromium } = require("playwright");
const stackTools = require("./platform-stack.cjs");
const { agree, client, close, secret, seed, start } = stackTools;

const shots = process.env.SHOTS;
if (shots) mkdirSync(shots, { recursive: true });

(async () => {
  const stack = process.env.BASE_URL
    ? {
        origin: process.env.BASE_URL,
        admin: {
          login: process.env.ADMIN_LOGIN,
          password: process.env.ADMIN_PASSWORD,
        },
        stop() {},
      }
    : await start();
  let browser;
  try {
    const { origin, admin } = stack;
    const people = await seed(origin, admin);
    browser = await chromium.launch({
      channel: process.env.BROWSER_CHANNEL || undefined,
    });
    const errors = [];
    const open = async (options = {}) => {
      const context = await browser.newContext({
        baseURL: origin,
        locale: "zh-TW",
        viewport: { width: 1280, height: 820 },
        ...options,
      });
      const page = await context.newPage();
      // Waits may include work by the engine, which takes its time on a busy machine.
      page.setDefaultTimeout(25000);
      page.on("pageerror", (e) => errors.push(String(e)));
      page.on("console", (m) => {
        // The browser logs every refused request. The tests below expect those.
        if (m.type() === "error" && !/Failed to load resource/.test(m.text()))
          errors.push(m.text());
      });
      return page;
    };
    const shot = async (page, name) =>
      shots && page.screenshot({ path: `${shots}/${name}.png` });
    const overflow = (page) =>
      page.evaluate(
        () =>
          document.documentElement.scrollWidth -
          document.documentElement.clientWidth,
      );
    const signIn = async (page, person) => {
      await page.goto("/");
      await page.getByLabel("帳號").fill(person.login);
      await page.getByLabel("密碼", { exact: true }).fill(person.password);
      await page.getByRole("button", { name: "登入" }).click();
      if (person.next) {
        await page.getByLabel("目前的臨時密碼").fill(person.password);
        await page.getByLabel("新密碼", { exact: true }).fill(person.next);
        await page.getByLabel("再輸入一次新密碼").fill(person.next);
        await page.getByRole("button", { name: "儲存並開始使用" }).click();
        [person.password, person.next] = [person.next, null];
      }
      await page
        .getByRole("heading", { level: 1, name: /，(早安|午安|晚安)$/ })
        .waitFor();
    };
    const side = (page, name) =>
      page
        .getByRole("navigation", { name: "空間", exact: true })
        .getByRole("link", { name });
    const txt = (name, text) => ({
      name,
      mimeType: "text/plain",
      buffer: Buffer.from(text),
    });
    const row = (page, name) => page.getByRole("row").filter({ hasText: name });
    const long = Array.from(
      { length: 400 },
      (_, i) => `第 ${i + 1} 條 出差人員應於返回後七日內檢附單據辦理核銷。`,
    ).join("\n");

    // Administration: accounts, a restricted folder, a review and the audit trail.
    const administer = async () => {
      const run = people.ga.space.split(" ")[1];
      const boss = await open();
      await signIn(boss, admin);
      await boss.getByRole("link", { name: "管理", exact: true }).click();
      const staff = {};
      for (const [key, name, department] of [
        ["clerk", "周雅婷 " + run, people.ga.space],
        ["guard", "吳建宏 " + run, ""],
      ]) {
        const person = {
          login: `${key}-${run}`,
          name,
          password: secret(),
          next: secret(),
        };
        staff[key] = person;
        await boss.getByRole("button", { name: "建立帳號" }).click();
        const form = boss.getByRole("dialog");
        await form.getByLabel("姓名").fill(name);
        await form.getByLabel("帳號", { exact: true }).fill(person.login);
        await form.getByLabel("臨時密碼").fill(person.password);
        if (department) {
          await form
            .getByLabel("部門", { exact: true })
            .selectOption({ label: department });
          await form.getByLabel("部門主管").check();
        }
        await form.getByRole("button", { name: "建立帳號" }).click();
        await form.waitFor({ state: "detached" });
        await row(boss, name).waitFor();
      }
      await boss
        .getByRole("button", { name: "編輯 " + staff.guard.name })
        .click();
      const edit = boss.getByRole("dialog");
      await edit.getByLabel(/^資安/).check();
      await edit.getByLabel(/^稽核/).check();
      await edit.getByRole("button", { name: "儲存帳號" }).click();
      await edit.getByText("帳號已儲存。").waitFor();
      await edit.getByRole("button", { name: "新增職務" }).click();
      await edit.getByRole("button", { name: "儲存職務" }).click();
      await edit.getByText("職務已儲存。").waitFor();
      if (process.env.APPROVER_LOGIN) await agree(origin, staff.guard.login);
      await shot(boss, "9-admin-person");
      await edit.getByRole("button", { name: "關閉" }).click();
      for (const name of ["人員", "部門", "空間"]) {
        await boss
          .getByRole("navigation", { name: "管理項目" })
          .getByRole("link", { name })
          .click();
        await boss.getByRole("heading", { name, level: 1 }).waitFor();
        await boss.getByText(people.fin.space).first().waitFor();
        await shot(boss, "9-admin-" + name);
      }

      // The new manager makes a folder only the invited can see, and uploads a drawing nobody can scan.
      const clerk = await open();
      await signIn(clerk, staff.clerk);
      await side(clerk, people.ga.space).click();
      await clerk.getByRole("button", { name: "新增資料夾" }).click();
      await clerk.getByLabel("名稱").fill("設備圖面");
      await clerk
        .getByRole("dialog")
        .getByRole("button", { name: "新增資料夾" })
        .click();
      await side(clerk, "設備圖面").click();
      await clerk.getByRole("button", { name: "資料夾設定" }).click();
      await clerk.getByLabel(/^獨立授權/).check();
      await clerk.getByRole("button", { name: "儲存" }).click();
      await clerk.getByText("獨立授權", { exact: true }).waitFor();
      await clerk.getByRole("button", { name: "成員" }).click();
      await clerk.getByLabel("加入成員").fill(people.hr.name);
      await clerk.getByRole("option", { name: people.hr.name }).click();
      await clerk.getByRole("button", { name: "加入", exact: true }).click();
      await clerk
        .getByRole("listitem")
        .filter({ hasText: people.hr.name })
        .waitFor();
      await shot(clerk, "9-folder-members");
      await clerk.getByRole("button", { name: "關閉" }).click();
      await clerk.getByLabel("上傳檔案").setInputFiles({
        name: "空調配置.dwg",
        mimeType: "application/octet-stream",
        buffer: Buffer.from("AC1032 drawing"),
      });
      await row(clerk, "空調配置.dwg").getByText("待查核").waitFor();

      // A manual with an example password is stopped, and its uploader asks for a review.
      await clerk
        .getByLabel("上傳檔案")
        .setInputFiles(txt("操作手冊.txt", "password: example1234"));
      await row(clerk, "操作手冊.txt").getByText("已攔截").waitFor();
      await clerk
        .getByRole("table")
        .getByRole("link", { name: "操作手冊.txt" })
        .click();
      await clerk.getByRole("button", { name: "申請查核" }).click();
      await clerk.getByLabel("為什麼這是誤擋").fill("手冊裡的範例密碼");
      await shot(clerk, "9-appeal");
      await clerk.getByRole("button", { name: "送出申請" }).click();
      await clerk.getByRole("heading", { name: "等待人工查核" }).waitFor();
      await side(clerk, "設備圖面").click();

      // Security decides without seeing the content. The audit trail names who did what.
      const guard = await open();
      await signIn(guard, staff.guard);
      await guard.getByRole("link", { name: "管理", exact: true }).click();
      await guard.getByRole("button", { name: "查核 空調配置.dwg" }).click();
      await guard.getByLabel("查核說明").fill("已向上傳者確認來源");
      await shot(guard, "9-review");
      await guard.getByRole("button", { name: /^放行/ }).click();
      await row(guard, "空調配置.dwg").waitFor({ state: "detached" });
      await guard.getByRole("button", { name: "查核 操作手冊.txt" }).click();
      await guard.getByText("手冊裡的範例密碼").waitFor();
      await guard.getByText("可能含有密碼或金鑰，內容找到 憑證格式").waitFor();
      await guard.getByLabel("查核說明").fill("已向上傳者確認是範例");
      await shot(guard, "9-review-appeal");
      await guard.getByRole("button", { name: /^放行/ }).click();
      await row(guard, "操作手冊.txt").waitFor({ state: "detached" });
      await guard.getByRole("link", { name: "稽核", exact: true }).click();
      await row(guard, "空調配置.dwg").getByText("人工查核").waitFor();
      await shot(guard, "9-audit");
      await clerk.reload();
      await row(clerk, "空調配置.dwg").getByText("可用").waitFor();
      await row(clerk, "操作手冊.txt").getByText("可用").waitFor();

      // Turning off the only manager's account says which spaces need someone new.
      await boss
        .getByRole("navigation", { name: "管理項目" })
        .getByRole("link", { name: "人員" })
        .click();
      const chief = await client(
        origin,
        staff.guard.login,
        staff.guard.password,
      );
      await chief("POST", "/api/spaces", {
        kind: "Project",
        name: "搬遷 " + run,
      });
      await boss
        .getByRole("button", { name: "編輯 " + staff.guard.name })
        .click();
      await edit.getByLabel("可以登入").uncheck();
      await edit.getByRole("button", { name: "儲存帳號" }).click();
      await edit.getByText(new RegExp("目前沒有管理者.*搬遷 " + run)).waitFor();
      await edit.getByRole("button", { name: "關閉" }).click();
      await boss
        .getByRole("navigation", { name: "管理項目" })
        .getByRole("link", { name: "空間" })
        .click();
      await row(boss, "搬遷 " + run)
        .getByText("沒有管理者")
        .waitFor();

      // The back button does not bring the last page of a signed-out person back.
      await boss.getByRole("button", { name: "登出" }).click();
      await boss.getByLabel("帳號").waitFor();
      await boss.goBack();
      await boss.getByLabel("帳號").waitFor();
      console.log("9 administration");
    };
    const administration = administer();
    administration.catch(() => {}); // Reported where it is awaited.

    // 1. Drop two files. They appear as being checked, then become available.
    const fin = await open();
    await fin.goto("/");
    await shot(fin, "0-login");
    await signIn(fin, people.fin);
    await side(fin, people.fin.space).click();
    await fin.getByText("這裡還沒有文件").waitFor();
    const drop = await fin.evaluateHandle(
      ([a, b]) => {
        const data = new DataTransfer();
        data.items.add(new File([a], "差旅費管理辦法.txt"));
        data.items.add(new File([b], "週報.csv"));
        return data;
      },
      [long, "項目,金額\n文具,1200\n"],
    );
    await fin
      .locator("[data-drop]")
      .dispatchEvent("drop", { dataTransfer: drop });
    await Promise.all(
      ["差旅費管理辦法.txt", "週報.csv"].map(async (name) => {
        await row(fin, name).getByText("檢測中").waitFor();
        await row(fin, name).getByText("可用").waitFor();
      }),
    );
    await shot(fin, "1-files");
    console.log("1 upload and inspection");

    // 2. Read it, turn a page, upload the next version.
    await fin
      .getByRole("table")
      .getByRole("link", { name: "差旅費管理辦法.txt" })
      .click();
    await fin.getByText("第 1 條 出差人員").waitFor();
    await shot(fin, "2-document");
    await fin.getByRole("button", { name: "下一頁" }).click();
    await fin.getByText(/^第 2 頁，共/).waitFor();
    await fin
      .getByLabel("上傳新版")
      .setInputFiles(txt("差旅費管理辦法.txt", "第 1 條 修訂後的條文。"));
    await fin.getByText("第 1 條 修訂後的條文").waitFor();
    await fin.getByRole("tabpanel").getByText("v2", { exact: true }).waitFor();
    const address = fin.url();
    console.log("2 preview and versions");

    // 3. Share with another department.
    await fin.getByRole("tab", { name: "分享" }).click();
    await fin.getByLabel("分享給").fill(people.hr.space);
    await fin
      .getByRole("option", { name: people.hr.space + "（全部成員）" })
      .click();
    await fin.getByRole("button", { name: "分享", exact: true }).click();
    await fin
      .getByRole("listitem")
      .filter({ hasText: people.hr.space })
      .waitFor();
    await shot(fin, "3-share");
    const hr = await open();
    await signIn(hr, people.hr);
    await hr.getByRole("link", { name: "與我分享" }).click();
    await hr
      .getByRole("table")
      .getByRole("link", { name: "差旅費管理辦法.txt" })
      .click();
    await hr.getByText("第 1 條 修訂後的條文").waitFor();
    assert.equal(
      await hr.getByRole("link", { name: people.fin.space }).count(),
      0,
    );
    const [file] = await Promise.all([
      hr.waitForEvent("download"),
      hr.getByRole("button", { name: "下載", exact: true }).click(),
    ]);
    assert.equal(file.suggestedFilename(), "差旅費管理辦法.txt");
    await shot(hr, "3-shared");
    console.log("3 share with another department");

    // 4. A third department opens the address directly.
    const ga = await open();
    await signIn(ga, people.ga);
    await ga.goto(address);
    await ga.getByRole("heading", { name: "找不到文件" }).waitFor();
    await shot(ga, "4-not-found");
    console.log("4 isolation");

    // 5. A private key is stopped, with a reason and a next step.
    await side(fin, people.fin.space).click();
    await fin
      .getByLabel("上傳檔案")
      .setInputFiles(
        txt("連線設定.txt", "-----BEGIN RSA PRIVATE KEY-----\nabc"),
      );
    await row(fin, "連線設定.txt").getByText("已攔截").waitFor();
    await fin
      .getByRole("table")
      .getByRole("link", { name: "連線設定.txt" })
      .click();
    await fin.getByText("檔案含有密碼或金鑰").first().waitFor();
    await fin.getByText("移除後再上傳新版").first().waitFor();
    await shot(fin, "5-blocked");
    console.log("5 blocked file");

    // 6. The same name again becomes a new version.
    await side(fin, people.fin.space).click();
    await fin
      .getByLabel("上傳檔案")
      .setInputFiles(txt("週報.csv", "項目,金額\n文具,1500\n"));
    await fin.getByRole("button", { name: "上傳為新版本" }).click();
    await row(fin, "週報.csv").getByText("v2").waitFor();
    await shot(fin, "6-new-version");
    console.log("6 same name");

    const listed = new URL(fin.url()).pathname;

    // 7. Keyboard only: sign in, open, share.
    const typing = async () => {
      const keys = await open();
      await keys.goto("/");
      const focus = async (page, name, role) => {
        for (let i = 0; i < 80; i++) {
          const at = await page.evaluate(() => {
            const e = document.activeElement;
            return {
              text: (
                e.getAttribute("aria-label") ||
                e.labels?.[0]?.innerText ||
                e.innerText ||
                ""
              ).trim(),
              role: e.getAttribute("role") || e.tagName.toLowerCase(),
              ring: getComputedStyle(e).outlineStyle !== "none",
            };
          });
          if (at.text.startsWith(name) && (!role || at.role === role)) {
            assert.ok(at.ring, `${name} has no visible focus`);
            return;
          }
          await page.keyboard.press("Tab");
        }
        throw Error(`Tab never reached ${name}`);
      };
      await focus(keys, "帳號");
      await keys.keyboard.type(people.fin.login);
      await focus(keys, "密碼");
      await keys.keyboard.type(people.fin.password);
      await keys.keyboard.press("Enter");
      await keys.getByRole("link", { name: "文件", exact: true }).waitFor();
      await focus(keys, "文件", "a");
      await keys.keyboard.press("Enter");
      await keys.waitForURL("**/files");
      await side(keys, people.fin.space).waitFor(); // Tab only finds what has arrived.
      await focus(keys, people.fin.space, "a");
      await keys.keyboard.press("Enter");
      await row(keys, "週報.csv").waitFor();
      await focus(keys, "週報.csv", "a");
      await keys.keyboard.press("Enter");
      await keys.getByRole("tab", { name: "版本" }).waitFor();
      await focus(keys, "版本", "tab");
      await keys.keyboard.press("ArrowRight");
      await keys.keyboard.press("ArrowRight"); // Past the discussion.
      await focus(keys, "分享給");
      // Enter never takes somebody found by what was typed before.
      await keys.keyboard.type(people.ga.name.split(" ")[1]);
      await keys.getByRole("option", { name: people.hr.name }).waitFor();
      await keys.keyboard.press("ControlOrMeta+a");
      await keys.keyboard.type(people.ga.name);
      await keys.keyboard.press("Enter");
      const sought = await keys.getByLabel("分享給").inputValue();
      assert.equal(sought, people.ga.name);
      await keys.getByRole("option", { name: people.ga.name }).waitFor();
      await keys.keyboard.press("ArrowDown");
      await keys.keyboard.press("Enter");
      await focus(keys, "分享", "button");
      await keys.keyboard.press("Enter");
      await keys
        .getByRole("listitem")
        .filter({ hasText: people.ga.name })
        .waitFor();
      console.log("7 keyboard only");
    };

    // 8. A phone never scrolls sideways.
    const narrow = async () => {
      const phone = await open({ viewport: { width: 375, height: 760 } });
      await phone.goto("/");
      assert.equal(await overflow(phone), 0, "login");
      await signIn(phone, people.fin);
      for (const [name, url, ready] of [
        ["home", "/", "最近文件"],
        ["files", listed, "週報.csv"],
        ["document", new URL(address).pathname, "第 1 條 修訂後的條文"],
      ]) {
        await phone.goto(url);
        await phone.getByText(ready).first().waitFor();
        assert.equal(await overflow(phone), 0, name);
        await shot(phone, "8-phone-" + name);
      }
      console.log("8 phone width");
    };

    // 10. The next person on the same tab finds nothing of the last one.
    const leaving = async () => {
      const kept = () =>
        fin.evaluate(() => localStorage.getItem("upload:unfinished"));
      await fin.evaluate(() => localStorage.setItem("upload:unfinished", "1"));
      await fin.reload();
      await fin.getByLabel("上傳檔案").waitFor({ state: "attached" });
      assert.equal(await kept(), "1", "a reload can still resume an upload");
      await fin.route("**/chunks/*", () => {}); // Never answers, so the upload stays active.
      await fin.getByLabel("上傳檔案").setInputFiles(txt("進行中.txt", "abc"));
      await fin.getByRole("progressbar").waitFor();
      await fin.getByRole("button", { name: "登出" }).click();
      await fin.getByRole("button", { name: "取消" }).click();
      await fin.getByRole("progressbar").waitFor();
      await fin.getByRole("button", { name: "登出" }).click();
      await fin.getByRole("button", { name: "停止上傳並登出" }).click();
      await signIn(fin, people.hr);
      assert.equal(await kept(), null);
      assert.equal(await fin.getByText("進行中.txt").count(), 0);
      assert.equal(await fin.getByText("連線設定.txt").count(), 0);
      console.log("10 sign-out clears uploads");
    };

    // 11. Renaming a folder leaves it where it is, even when the folder above is hidden.
    const renaming = async () => {
      const manage = await client(origin, people.ga.login, people.ga.password);
      const home = (await manage("GET", "/api/spaces")).find(
        (s) => s.name === people.ga.space,
      );
      const folder = async (name, parentId) => {
        const made = await manage("POST", "/api/folders", {
          spaceId: home.id,
          name,
          parentId,
        });
        return manage(
          "PATCH",
          `/api/folders/${made.id}`,
          { name, restricted: true, parentId },
          made.revision,
        );
      };
      const outer = await folder("人事案", null);
      const inner = await folder("面試", outer.id);
      const { people: found } = await manage(
        "GET",
        "/api/directory?q=" + encodeURIComponent(people.hr.name),
      );
      await manage("POST", `/api/spaces/${home.id}/grants`, {
        kind: "Person",
        principalId: found[0].id,
        role: "Editor",
        folderId: inner.id,
      });
      await hr.goto(`/files/${home.id}/${inner.id}`);
      await hr.getByRole("button", { name: "資料夾設定" }).click();
      await hr.getByLabel("名稱").fill("面試紀錄");
      await hr.getByRole("button", { name: "儲存" }).click();
      await hr.getByRole("heading", { name: "面試紀錄", level: 1 }).waitFor();
      const after = await manage("GET", `/api/spaces/${home.id}/folders`);
      assert.equal(after.find((f) => f.id === inner.id).parentId, outer.id);
      console.log("11 rename keeps the place");
    };

    // 12. A list keeps itself current through a short outage and keeps every row while pages shift.
    const listing = async () => {
      const list = await open();
      await signIn(list, people.hr);
      const item = (name, pending = null) => ({
        ...{ id: name, name, spaceId: "x", spaceName: "x", folderId: null },
        ...{ level: "L2", currentVersion: 1, responsibleName: "x", pending },
        ...{ updatedAt: new Date().toISOString(), deletedAt: null },
      });
      let asked = 0;
      await list.route("**/api/documents?**", (route) => {
        const cursor = new URL(route.request().url()).searchParams.get(
          "cursor",
        );
        const page = (items, next = null) =>
          route.fulfill({ json: { items, next } });
        if (cursor === "one") return page([item("丁")]);
        if (cursor === "two") return page([item("丙"), item("丁")]);
        asked++;
        if (asked === 1)
          return page([item("乙", "Checking"), item("丙")], "one");
        if (asked === 2) return route.fulfill({ status: 503, json: {} });
        return page([item("甲"), item("乙")], "two");
      });
      await list.goto("/files/shared");
      await list.getByRole("button", { name: "載入更多" }).click();
      await list.getByRole("link", { name: "甲" }).waitFor();
      for (const name of ["乙", "丙", "丁"])
        await list.getByRole("link", { name, exact: true }).waitFor();
      console.log("12 lists stay complete");
    };

    // 13. Everyday shortcuts: upload from home, search from anywhere, open by the whole row.
    const everyday = async () => {
      const page = await open();
      await signIn(page, people.fin);
      await page.getByRole("button", { name: "上傳檔案" }).click();
      const form = page.getByRole("dialog");
      await form.getByLabel("空間").selectOption({ label: people.fin.space });
      await form
        .getByLabel("選擇檔案")
        .setInputFiles(txt("付款流程.txt", "付款前應核對發票。"));
      await page
        .getByRole("heading", { level: 1, name: people.fin.space })
        .waitFor();
      await row(page, "付款流程.txt").getByText("可用").waitFor();

      await page.keyboard.press("/");
      await page.keyboard.type("週報");
      await page.keyboard.press("Enter");
      await page
        .getByRole("heading", { level: 1, name: "「週報」的搜尋結果" })
        .waitFor();
      const hit = page.getByRole("link", { name: "週報.csv", exact: true });
      await hit.waitFor();
      const within = page.getByRole("combobox", { name: "空間" });
      await within.selectOption({ label: "與我分享" });
      await page.getByText("沒有符合「週報」的文件").waitFor();
      await within.selectOption({ label: people.fin.space });
      await hit.waitFor();
      await shot(page, "13-search");
      await side(page, people.fin.space).click();
      await row(page, "週報.csv").locator("td").nth(1).click();
      await page.getByRole("heading", { level: 1, name: "週報.csv" }).waitFor();
      assert.equal(
        await side(page, people.fin.space).getAttribute("aria-current"),
        "location",
        "a document shows which space it is in",
      );

      // A file dropped beside the target must not replace the page.
      const dropped = await page.evaluate(() => {
        const dataTransfer = new DataTransfer();
        dataTransfer.items.add(new File(["a"], "a.txt"));
        const event = new DragEvent("drop", {
          ...{ dataTransfer, bubbles: true, cancelable: true },
        });
        document.querySelector("nav").dispatchEvent(event);
        return event.defaultPrevented;
      });
      assert.ok(dropped, "a stray drop would leave the page");
      await side(page, people.fin.space).click();
      const files = await page.evaluateHandle(() => {
        const data = new DataTransfer();
        data.items.add(new File(["a"], "a.txt"));
        return data;
      });
      await page
        .locator("[data-drop]")
        .dispatchEvent("dragover", { dataTransfer: files });
      await page.getByText(`放開後上傳到「${people.fin.space}」`).waitFor();
      await shot(page, "13-drop");

      // Titles use the font that comes with the platform, and browsers keep it.
      await page.evaluate(() => document.fonts.ready);
      const fonts = await page.evaluate(() =>
        performance
          .getEntriesByType("resource")
          .map((e) => e.name)
          .filter((name) => /\.woff2?$/.test(name)),
      );
      assert.ok(fonts.length, "the title font never loaded");
      assert.ok(fonts.every((f) => f.startsWith(origin) && /2$/.test(f)));
      const font = await page.request.get(fonts[0]);
      assert.match(font.headers()["cache-control"], /immutable/);
      console.log("13 everyday shortcuts");
    };

    // 14. On a phone the menu and the search open on request.
    const pocket = async () => {
      const page = await open({ viewport: { width: 375, height: 760 } });
      await signIn(page, people.fin);
      await page.getByRole("heading", { name: "等你處理" }).waitFor();
      await page.getByRole("button", { name: "選單" }).click();
      await shot(page, "14-phone-menu");
      await side(page, people.fin.space).click();
      await page
        .getByRole("heading", { level: 1, name: people.fin.space })
        .waitFor();
      assert.equal(await page.getByRole("dialog").count(), 0);
      await page.getByRole("button", { name: "搜尋" }).click();
      await page.keyboard.type("週報");
      await page.keyboard.press("Enter");
      await page.getByRole("link", { name: "週報.csv", exact: true }).waitFor();
      assert.equal(await overflow(page), 0, "search");
      await shot(page, "14-phone-search");
      console.log("14 phone menu and search");
    };

    // These do not depend on each other.
    const results = await Promise.allSettled([
      administration,
      typing(),
      narrow(),
      leaving(),
      renaming(),
      listing(),
      everyday(),
      pocket(),
    ]);
    const failed = results.filter((r) => r.status === "rejected");
    for (const { reason } of failed.slice(1)) console.error(reason);
    if (failed.length) throw failed[0].reason;
    assert.deepEqual(errors, []);
    console.log("All journeys passed.");
  } catch (error) {
    if (shots && browser)
      for (const [i, c] of browser.contexts().entries())
        for (const p of c.pages())
          await p
            .screenshot({ path: `${shots}/failed-${i}.png` })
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
