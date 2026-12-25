// Keeping, ending, reviewing and handing over documents, unusual activity, rules and personal cards, through the real interface.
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
    const { origin, admin, keys, sql, card } = stack;
    const people = await seed(origin, admin);
    const root = await client(origin, admin.login, admin.password);
    const hire = (...about) => join(origin, root, people, ...about);
    const { fin, hr, ga } = people;
    await Promise.all([fin, hr, ga].map((p) => enter(origin, p)));
    // The first with duties. The next one waits for this one to agree.
    const guard = await hire("guard", "吳建宏", ga.space, [
      ...["Audit", "Security", "Records"],
    ]);
    const [writer, second, leaver, busy, other] = await Promise.all([
      hire("writer", "周雅婷", fin.space),
      hire("second", "林佩君", fin.space),
      hire("leaver", "許文彥", fin.space),
      hire("busy", "王志豪", fin.space),
      hire("other", "劉芳瑜", ga.space, ["Audit", "Security"]),
    ]);
    for (const person of [writer, second, leaver, busy])
      person.id = (await person.call("GET", "/api/me")).id;

    // Files are prepared without the browser. Uploading has its own journeys in spaces.cjs.
    const spaces = await writer.call("GET", "/api/spaces");
    const shared = spaces.find((s) => s.name === fin.space).id;
    const types = await guard.call("GET", "/api/document-types");
    const upload = async (name, body, { type, by = writer, to } = {}) => {
      const { call } = by;
      const { id } = await call("POST", "/api/uploads", {
        spaceId: to ?? shared,
        name,
        size: body.length,
      });
      await call.raw("PUT", `/api/uploads/${id}/chunks/1`, body, {});
      const made = await call("POST", `/api/uploads/${id}/complete`, {});
      const at = "/api/documents/" + made.documentId;
      await until(
        async () => (await call("GET", at)).versions[0].safety === "Available",
        name,
      );
      if (type) {
        const { revision, responsible } = await call("GET", at);
        const typeId = types.find((t) => t.name === type).id;
        const change = { name, responsibleId: responsible.id, typeId };
        await call("PATCH", at, change, revision);
      }
      return made;
    };
    const reached = (id, state) =>
      until(async () => {
        const seen = await writer.call("GET", "/api/approvals/" + id);
        return seen.state === state;
      }, `${id} ${state}`);
    const agree = async (person, id) => {
      const { password } = person;
      await person.call("POST", "/api/auth/confirm", { password });
      await person.call("POST", `/api/approvals/${id}/approve`, {});
    };
    const publish = async (made) => {
      const { id } = await writer.call("POST", "/api/approvals", {
        kind: "Publish",
        versionId: made.versionId,
        reason: "年度修訂",
      });
      await reached(id, "Open");
      await agree(fin, id);
      await reached(id, "Done");
      return made;
    };
    const text = (s) => Buffer.from(s);
    const form = { type: "內部表單" };
    const personal = (await leaver.call("GET", "/api/spaces")).find(
      (s) => s.kind === "Personal",
    ).id;
    const [kept, old, current] = await Promise.all([
      upload("採購合約_晨光印刷.txt", text("年度印刷合約")),
      upload("2018 年度費用彙總.txt", text("差旅與印刷"), form).then(publish),
      upload("差旅費管理辦法.txt", text("差旅規定"), form).then(publish),
      upload("設備盤點表.txt", text("盤點"), { by: leaver }),
      upload("廠商聯絡紀錄.txt", text("聯絡"), { by: leaver, to: personal }),
    ]);
    // Time that no test can wait for.
    await fin.call("POST", `/api/documents/${old.documentId}/retire`, {
      reason: "年度結束",
    });
    sql(
      `update versions set effective_on = '2018-01-01', retired_on = '2018-12-31' where document_id = '${old.documentId}'`,
    );
    sql(
      `update documents set next_review_on = current_date - 1 where id = '${current.documentId}'`,
    );
    sql(
      `insert into audit_events (at, request_id, policy_revision, actor_id, action, result, detail) select now() - make_interval(secs => n), 'load', 0, '${busy.id}', 'download.start', 'ok', '{"level": "L2"}' from generate_series(1, 60) n`,
    );
    console.log("prepared");

    browser = await chromium.launch({
      channel: process.env.BROWSER_CHANNEL || undefined,
    });
    const errors = [];
    const visit = async (person, options = {}) => {
      const context = await browser.newContext({
        baseURL: origin,
        locale: "zh-TW",
        viewport: { width: 1360, height: 900 },
        ...options,
      });
      const page = await context.newPage();
      page.setDefaultTimeout(25000);
      page.on("pageerror", (e) => errors.push(String(e)));
      page.on("console", (m) => {
        if (m.type() === "error" && !/Failed to load resource/.test(m.text()))
          errors.push(m.text());
      });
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
      return page;
    };
    const shot = async (page, name) =>
      shots &&
      page.screenshot({ path: `${shots}/g${name}.png`, fullPage: true });
    const button = (at, name) => at.getByRole("button", { name, exact: true });
    const link = (at, name) => at.getByRole("link", { name, exact: true });

    // 0. An administrator cannot give a duty alone.
    const mine = async () => (await other.call("GET", "/api/me")).duties;
    assert.deepEqual(await mine(), []);
    const approver = await visit(guard);
    await button(approver, /^通知/).click();
    await approver.getByText(/職責或登入方式變更等待核准/).click();
    const asked = approver.getByRole("region", { name: /^劉芳瑜.*的變更$/ });
    await asked.getByText("資安、稽核").waitFor();
    await shot(approver, "00-account");
    await button(asked, "核准並立即生效").click();
    const sure = approver.getByRole("dialog");
    await sure.getByLabel("說明").fill("已向本人確認");
    await button(sure, "核准並立即生效").click();
    await asked.waitFor({ state: "detached" });
    await approver.getByRole("cell", { name: /核准.*已向本人確認/ }).waitFor();
    assert.deepEqual(await mine(), ["Security", "Audit"]);
    // The page of whoever asks.
    const chief = await visit({ ...admin, name: "admin" });
    await chief.goto("/admin/people");
    await chief.getByRole("searchbox", { name: "找人員" }).fill(second.login);
    await chief.getByRole("searchbox", { name: "找人員" }).press("Enter");
    await button(chief, `編輯 ${second.name}`).click();
    const form0 = chief.getByRole("dialog");
    await form0.getByLabel(/^稽核/).check();
    await button(form0, "儲存帳號").click();
    await form0.getByText(/等另一位人員核准後才生效/).waitFor();
    assert.equal(await form0.getByLabel(/^稽核/).isChecked(), false);
    await shot(chief, "00-asked");
    await link(form0, "查看帳號核准").click();
    const own = chief.getByRole("region", { name: /^林佩君.*的變更$/ });
    await button(own, "退回").waitFor();
    assert.equal(await button(own, "核准並立即生效").count(), 0);
    await button(own, "退回").click();
    await chief.getByRole("dialog").getByLabel("說明").fill("選錯人");
    await button(chief.getByRole("dialog"), "退回").click();
    await own.waitFor({ state: "detached" });
    console.log("0 a duty given by two people");
    const row = (page, name) => page.getByRole("row").filter({ hasText: name });
    const heading = (page, name) =>
      page.getByRole("heading", { level: 1, name });
    const pick = async (ask, label, person) => {
      await ask.getByLabel(label).fill(person.login);
      await ask.getByRole("listbox").getByRole("option").first().click();
    };

    // 1. A hold keeps everybody from deleting, and only its keepers learn why.
    const holding = async () => {
      const page = await visit(guard);
      await page.goto("/admin/records/holds");
      await button(page, "建立保留").click();
      let ask = page.getByRole("dialog");
      await ask.getByLabel("名稱").fill("晨光印刷合約爭議");
      await ask.getByLabel("原因").fill("存證信函已送達，等候調解結果。");
      await shot(page, "01-new-hold");
      await button(ask, "建立保留").click();
      await heading(page, "晨光印刷合約爭議").waitFor();
      await link(page, "加入文件").click();
      const find = page.getByRole("searchbox", { name: "找文件" });
      await find.fill("晨光");
      await find.press("Enter");
      await page.getByRole("checkbox", { name: /採購合約_晨光印刷/ }).check();
      await page.getByText("已選取 1 份文件").waitFor();
      await shot(page, "02-records");
      await button(page, "加入保留").click();
      ask = page.getByRole("dialog");
      await button(ask, "凍結 1 份文件").click();
      await heading(page, "晨光印刷合約爭議").waitFor();
      await row(page, "採購合約_晨光印刷.txt").getByText("保留中").waitFor();
      await shot(page, "03-hold");

      const boss = await visit(fin);
      await boss.goto("/documents/" + kept.documentId);
      await boss.getByText("這份文件受法務保留。").waitFor();
      assert.equal(await boss.getByText("晨光印刷合約爭議").count(), 0);
      await button(boss, "更多").click();
      await button(boss, "刪除").click();
      await button(boss.getByRole("dialog"), "移到回收桶").click();
      await boss
        .getByRole("dialog")
        .getByRole("alert")
        .filter({ hasText: "法務保留" })
        .waitFor();
      await shot(boss, "04-refused");

      await button(page, "解除保留").click();
      ask = page.getByRole("dialog");
      await ask.getByLabel("解除原因").fill("雙方達成和解");
      await button(ask, "解除保留").click();
      await page.getByText("雙方達成和解").waitFor();
      await button(boss.getByRole("dialog"), "移到回收桶").click();
      await boss.waitForURL(/\/files\//);
      // From the bin it can only go for good after 30 days, and the page says when.
      await boss.goto("/files/trash");
      await boss
        .getByRole("button", { name: "申請銷毀 採購合約_晨光印刷.txt" })
        .click();
      ask = boss.getByRole("dialog");
      await ask.getByLabel("原因").fill("重複上傳");
      await button(ask, "送出申請").click();
      await ask.getByRole("alert").filter({ hasText: "滿 30 天" }).waitFor();
      console.log("1 a hold stops deleting until it is released");
    };

    // 2. Archive, ask, agree, and read what is left.
    const ending = async () => {
      const boss = await visit(fin);
      await boss.goto("/documents/" + old.documentId);
      await button(boss, "更多").click();
      await button(boss, "封存").click();
      await button(boss.getByRole("dialog"), "封存").click();
      await boss.getByText("已封存，只能閱讀。").waitFor();
      // The type has no period yet, so nobody can say that its time is over.
      await boss.getByText("還沒有設定保存期限").waitFor();
      assert.equal(await button(boss, "申請銷毀").count(), 0);

      const keeper = await visit(guard);
      await keeper.goto("/admin/types");
      await button(keeper, "編輯 內部表單").click();
      let edit = keeper.getByRole("dialog");
      await edit.getByLabel("保存幾年").fill("5");
      await edit.getByLabel("每幾個月複審一次").fill("12");
      await shot(keeper, "06-type");
      await button(edit, "儲存").click();
      await row(keeper, "內部表單").getByText("失效後 5 年").waitFor();
      // Saving it again for another reason keeps the period.
      await button(keeper, "編輯 內部表單").click();
      edit = keeper.getByRole("dialog");
      await button(edit, "儲存").click();
      await edit.waitFor({ state: "detached" });
      await row(keeper, "內部表單").getByText("失效後 5 年").waitFor();
      await row(keeper, "內部表單").getByText("每 12 個月複審").waitFor();

      await boss.reload();
      await button(boss, "申請銷毀").click();
      const ask = boss.getByRole("dialog");
      await ask.getByLabel("原因").fill("保存期滿，沒有其他用途。");
      await ask
        .getByRole("list", { name: "會經過的關卡" })
        .getByText(guard.name)
        .waitFor();
      await shot(boss, "05-ask-destroy");
      await button(ask, "送出申請").click();
      await boss.getByText(/銷毀申請已送出/).waitFor();
      await shot(boss, "07-asked");
      await keeper.goto("/approvals");
      await row(keeper, "2018 年度費用彙總.txt").getByRole("link").click();
      await keeper.getByText("核准後會永久刪除這份文件。").waitFor();
      await shot(keeper, "08-decide");
      await button(keeper, "同意銷毀").click();
      const again = keeper.getByRole("dialog");
      const password = again.getByLabel(/^輸入密碼/);
      if (await password.count()) await password.fill(guard.password);
      await button(again, "確認銷毀").click();
      await heading(keeper, "簽核").waitFor();
      const digest = sql(
        `select sha256 from versions where document_id = '${old.documentId}'`,
      );
      await until(
        () =>
          sql(
            `select destroyed_at is not null and exists (select 1 from destruction_certificates where document_id = '${old.documentId}') from documents where id = '${old.documentId}'`,
          ) === "t",
        "The end of the document",
      );
      await keeper.goto("/admin/records/certificates");
      await link(row(keeper, "2018 年度費用彙總.txt"), "查看證明").click();
      await heading(keeper, "銷毀證明").waitFor();
      await keeper.getByText(digest).waitFor();
      await keeper.getByText("保存期滿，沒有其他用途。").waitFor();
      await shot(keeper, "09-certificate");
      await boss.goto("/documents/" + old.documentId);
      await heading(boss, "找不到文件").waitFor();
      await boss.goto("/approvals/finished");
      await row(boss, "2018 年度費用彙總.txt")
        .filter({ hasText: "銷毀" })
        .getByRole("link")
        .click();
      await boss.getByText(digest).waitFor();
      console.log("2 archived, destroyed by two people, certificate kept");
    };

    // 3. The responsible person confirms that a rule still holds.
    const reviewing = async () => {
      const page = await visit(writer);
      const due = page.getByRole("region", { name: "該複審的文件" });
      await due.getByText(/昨天到期|到期/).waitFor();
      await shot(page, "10-home");
      await due.getByRole("link", { name: "複審 差旅費管理辦法.txt" }).click();
      await page.getByText(/該複審/).waitFor();
      await shot(page, "11-due");
      await button(page, "確認續用").click();
      const ask = page.getByRole("dialog");
      await ask.getByLabel("複審說明").fill("與法規逐條比對，不受影響。");
      await button(ask, "確認續用").click();
      await ask.waitFor({ state: "detached" });
      await button(page, "確認續用").waitFor({ state: "detached" });
      await page.getByRole("tab", { name: "紀錄" }).click();
      await page.getByText("與法規逐條比對，不受影響。").waitFor();
      console.log("3 reviewed and good for another year");
    };

    // 4. Somebody leaves and a manager says who takes over.
    const leaving = async () => {
      const found = await root(
        "GET",
        `/api/admin/people?q=${encodeURIComponent(leaver.login)}`,
      );
      const { id, name, revision, duties } = found.items[0];
      await root(
        "PATCH",
        `/api/admin/people/${id}`,
        { name, active: false, duties, email: "" },
        revision,
      );
      const boss = await visit(fin);
      const waiting = boss.getByRole("region", { name: "等你安排接手" });
      await waiting.getByText("2 份文件需要新的責任人").waitFor();
      await waiting.getByRole("button", { name: /安排接手/ }).click();
      const ask = boss.getByRole("dialog");
      await ask.getByText("設備盤點表.txt").waitFor();
      await ask.getByText("個人空間", { exact: true }).waitFor();
      await pick(ask, "接手人", hr);
      await button(ask, `交給${hr.name}`).click();
      await ask.getByRole("alert").filter({ hasText: fin.space }).waitFor();
      await ask.getByLabel("接手人").fill("");
      await pick(ask, "接手人", second);
      await shot(boss, "12-handover");
      await button(ask, `交給${second.name}`).click();
      await waiting.waitFor({ state: "detached" });
      const next = await visit(second);
      await next.getByRole("button", { name: /^通知/ }).click();
      await next.getByText(/文件交接給你/).waitFor();
      const all = await second.call("GET", "/api/documents");
      const mine = all.items.filter((d) => d.responsibleName === second.name);
      assert.deepEqual(mine.map((d) => d.name).sort(), [
        "廠商聯絡紀錄.txt",
        "設備盤點表.txt",
      ]);
      console.log("4 handed over after somebody left");
    };

    // 5. Many downloads become a case that two people close.
    const alarming = async () => {
      await until(
        () => sql("select count(*) from security_cases where kind = 0") === "1",
        "The case",
        90,
      );
      const page = await visit(guard);
      await page.getByRole("button", { name: /^通知/ }).click();
      await page.getByRole("link", { name: /資安中心有新的案件/ }).click();
      await heading(page, "資安").waitFor();
      await shot(page, "13-cases");
      await row(page, busy.name).getByRole("link").click();
      await heading(
        page,
        new RegExp(`${busy.name}.*短時間大量取得文件`),
      ).waitFor();
      await page.getByText(/60 份/).waitFor();
      await button(page, "接手處理").click();
      await page.getByLabel("處理紀錄").fill("整理搬遷資料，主管已確認。");
      await shot(page, "14-case");
      await button(page, "寫結論送複核").click();
      await page.getByText("等另一位資安或稽核人員複核").waitFor();
      assert.equal(await button(page, "同意結案").count(), 0);

      const auditor = await visit(other);
      await auditor.goto(page.url());
      await auditor.getByText("整理搬遷資料，主管已確認。").waitFor();
      await auditor.getByLabel("複核意見").fill("同意。");
      await shot(auditor, "15-review");
      await button(auditor, "同意結案").click();
      await auditor.getByText("已結案").first().waitFor();
      await shot(auditor, "16-closed");
      console.log("5 unusual downloads looked into by two people");
    };

    // 6. Two people decide about the rules.
    const ruling = async () => {
      const page = await visit(guard);
      await page.goto("/admin/security/policies");
      await button(page, "提出修改").click();
      const ask = page.getByRole("dialog");
      await ask.getByLabel("L2 內部").selectOption("Approval");
      await ask.getByLabel("原因").fill("年底盤點");
      await button(ask, "送出修改").click();
      await ask.getByRole("alert").filter({ hasText: "寬鬆" }).waitFor();
      await ask.getByLabel("L2 內部").selectOption("Direct");
      await ask.getByLabel("核准後幾分鐘內可下載").fill("30");
      await ask.getByLabel("深夜從").selectOption("21");
      await shot(page, "17-propose");
      await button(ask, "送出修改").click();
      await page.getByText(/等另一位資安或稽核人員核准/).waitFor();
      assert.equal(await button(page, "核准並立即生效").count(), 0);

      const auditor = await visit(other);
      await auditor.goto("/admin/security/policies");
      const pending = auditor.getByRole("region", { name: "等候核准的修改" });
      await pending.getByText("30 分鐘").waitFor();
      await shot(auditor, "18-pending");
      await button(pending, "核准並立即生效").click();
      const why = auditor.getByRole("dialog");
      await why.getByLabel("說明").fill("同意");
      await button(why, "核准並立即生效").click();
      await pending.waitFor({ state: "detached" });
      await auditor.getByText("21:00 至 6:00").first().waitFor();
      await shot(auditor, "19-policies");
      console.log("6 rules changed by two people");
    };

    // 7. A named person signs with their own card, after one wrong file.
    const signing = async () => {
      const cards = {
        right: card("issue", keys, writer.name, "30"),
        wrong: card("issue", keys, "somebody", "30"),
      };
      const desk = await visit({ ...admin, name: "admin" });
      await desk.goto("/admin/people");
      await desk.getByRole("searchbox", { name: "找人員" }).fill(writer.login);
      await desk.getByRole("searchbox", { name: "找人員" }).press("Enter");
      await button(desk, `編輯 ${writer.name}`).click();
      const edit = desk.getByRole("dialog");
      await edit.getByLabel(/^上傳憑證/).setInputFiles({
        name: "card.pem",
        mimeType: "application/x-pem-file",
        buffer: text(cards.right),
      });
      await edit.getByText(/有效到/).waitFor();
      await shot(desk, "20-card");

      const page = await visit(guard);
      await page.goto("/admin/types");
      await button(page, "建立類型").click();
      const make = page.getByRole("dialog");
      await make.getByLabel("名稱").fill("保密協議");
      await make.getByLabel(/由指定的人用個人憑證簽署/).check();
      await button(make, "建立類型").click();
      await row(page, "保密協議")
        .getByText("由指定的人用個人憑證簽署")
        .waitFor();

      const all = await guard.call("GET", "/api/document-types");
      const type = all.find((t) => t.name === "保密協議");
      const step = { name: "直屬主管", mode: "Any", who: "RequesterManager" };
      await guard.call("PUT", "/api/admin/routes", {
        kind: "Publish",
        typeId: type.id,
        steps: [{ ...step, dueDays: 2 }],
      });

      const made = await upload("保密協議.pdf", pdf("Both sides agree."));
      const editor = await visit(fin);
      await editor.goto("/documents/" + made.documentId);
      await button(editor, "更多").click();
      await button(editor, "文件資料").click();
      await editor.getByLabel("文件類型").selectOption({ label: "保密協議" });
      await button(editor.getByRole("dialog"), "儲存").click();
      const owner = await visit(writer);
      await owner.goto("/documents/" + made.documentId);
      await button(owner, "送審").click();
      const ask = owner.getByRole("dialog");
      await ask.getByLabel("送件說明").fill("年度保密協議");
      assert.ok(await button(ask, "送審").isDisabled());
      await ask.getByLabel("新增簽署人").selectOption({ label: writer.name });
      await ask
        .getByRole("list", { name: "簽署人" })
        .getByText(writer.name)
        .waitFor();
      await shot(owner, "21-signers");
      await button(ask, "送審").click();
      await owner.getByText(/審核中，等待.*決定/).waitFor();
      const [about] = (await writer.call("GET", "/api/inbox?view=Sent")).items;
      await agree(fin, about.id);
      await owner.getByText(/等待.*簽署/).waitFor();
      await link(owner, "前往簽署").click();
      await owner.getByText("輪到你簽署。").waitFor();
      await shot(owner, "22-sign");

      const saving = owner.waitForEvent("download");
      await link(owner, "下載 PDF").click();
      const given = path.join(keys, "given.pdf");
      await (await saving).saveAs(given);
      const send = (name, body) =>
        owner.getByLabel("上傳簽好的 PDF").setInputFiles({
          name,
          mimeType: "application/pdf",
          buffer: body,
        });
      await send("unsigned.pdf", readFileSync(given));
      await owner
        .getByRole("alert")
        .filter({ hasText: "還沒有加上你的簽章" })
        .waitFor();
      const back = path.join(keys, "back.pdf");
      card("sign", keys, "somebody", given, back);
      await send("wrong.pdf", readFileSync(back));
      await owner.getByText("這不是登記在你名下的憑證。").waitFor();
      await shot(owner, "23-wrong-card");
      card("sign", keys, writer.name, given, back, stack.time);
      await send("signed.pdf", readFileSync(back));
      await reached(about.id, "Done");
      await owner.goto("/documents/" + made.documentId);
      await owner.getByText(`${writer.name}的簽章有效。`).waitFor();
      await owner.getByRole("tab", { name: "簽核" }).click();
      await owner.getByText(/附時間戳記/).waitFor();
      await shot(owner, "24-signed");
      const file = owner.waitForEvent("download");
      await button(owner, "下載已簽署 PDF").click();
      writeFileSync(
        path.join(keys, "ui.pdf"),
        readFileSync(await (await file).path()),
      );
      console.log("7 signed with a personal card after two wrong files");
    };

    // 8. The audit page says whether the log is whole.
    const auditing = async () => {
      const page = await visit(other);
      await page.goto("/admin/audit");
      await page.getByText("紀錄完整。").waitFor();
      await shot(page, "25-audit");
      const tabs = page.getByRole("navigation", { name: "管理項目" });
      assert.equal(await link(tabs, "文件保存").count(), 0);
      await page.goto("/admin/records");
      await heading(page, "沒有這項管理職責").waitFor();
      console.log("8 the log is whole, and records stay with records staff");
    };

    // 9. Nothing is wider than a phone, and the keyboard reaches everything.
    const small = async () => {
      const page = await visit(guard, {
        viewport: { width: 390, height: 844 },
        hasTouch: true,
        isMobile: true,
      });
      for (const [i, at] of [
        "/admin/records",
        "/admin/records/holds",
        "/admin/records/certificates",
        "/admin/security",
        "/admin/security/policies",
        "/admin/types",
        "/admin/audit",
      ].entries()) {
        await page.goto(at);
        await page.getByRole("heading", { level: 1 }).waitFor();
        await page.getByText("載入中").first().waitFor({ state: "detached" });
        const [wide, view] = await page.evaluate(() => [
          document.documentElement.scrollWidth,
          document.documentElement.clientWidth,
        ]);
        assert.ok(wide <= view, `${at} is ${wide} px wide`);
        await shot(page, `30-phone-${i}`);
      }
      const desk = await visit(guard);
      await desk.goto("/admin/records");
      const box = desk.getByRole("checkbox").first();
      await box.focus();
      await desk.keyboard.press("Space");
      await desk.getByText("已選取 1 份文件").waitFor();
      await button(desk, "加入保留").focus();
      await desk.keyboard.press("Enter");
      await desk.getByRole("dialog").waitFor();
      await desk.keyboard.press("Escape");
      await desk.getByRole("dialog").waitFor({ state: "detached" });
      await button(desk, "取消選取").waitFor();
      console.log("9 phone and keyboard");
    };

    const only = process.env.ONLY?.split(",");
    const all = { holding, ending, reviewing, leaving, alarming, ruling };
    Object.assign(all, { signing, auditing, small });
    const results = await Promise.allSettled(
      Object.entries(all)
        .filter(([name]) => !only || only.includes(name))
        .map(([name, journey]) =>
          journey().catch((error) => {
            console.error(`${name}: ${error.stack}`);
            throw error;
          }),
        ),
    );
    const failed = results.filter((r) => r.status === "rejected");
    if (failed.length) throw failed[0].reason;
    assert.deepEqual(errors, []);
    console.log(only ? "Chosen journeys passed." : "All journeys passed.");
  } catch (error) {
    if (shots && browser)
      for (const [i, c] of browser.contexts().entries())
        for (const p of c.pages())
          await p
            .screenshot({ path: `${shots}/g-failed-${i}.png` })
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
