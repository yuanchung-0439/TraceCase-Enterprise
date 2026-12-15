import { esc } from "./canvas.mjs";
const $ = (s) => document.querySelector(s);
const names = {
  admin: "平台管理員",
  employee: "文件成員",
  analyst: "資安管理",
  manager: "部門主管",
  reviewer: "獨立稽核",
  scanner: "檢測服務",
  gateway: "文件閘道",
};
const grades = { L1: "公開", L2: "內部", L3: "敏感", L4: "機密", L5: "極機密" };
const actions = {
  pending: "隔離待審",
  blocked: "安全攔截",
  cancelled: "已撤回",
  rejected: "已退回",
  released: "已入庫",
  submitted: "上傳",
  approve: "核准",
  reject: "退回",
  cancel: "撤回",
};
const reasons = {
  recheck: "擁有者重新送檢",
  regrade: "申請變更防禦等級",
  manual: "已查核外部檢測紀錄",
  verified: "檢測結果已核對",
  business: "業務需求已核對",
  risk: "未符合安全要求",
  withdrawn: "本人撤回",
  restore: "復原後失效",
  upload: "送交檢查",
  approved: "已完成核准",
  policy: "自動檢測通過",
};
export const formatSize = (n) =>
  n < 1024
    ? n + " B"
    : n < 1048576
      ? (n / 1024).toFixed(1) + " KB"
      : (n / 1048576).toFixed(1) + " MB";
export const levelTag = (l) =>
  '<span class="grade ' + l + '">' + esc(l) + " " + esc(grades[l]) + "</span>";
const icons = {
  organization:
    "M12 3l4 2v5H8V5z M12 10v4 M5 17v-3h14v3 M2 17h6v5H2z M16 17h6v5h-6z",
  home: "M3 7h7l2 2h9v11H3z M3 7V4h7l2 3h8v2",
  shared:
    "M4 20v-2a5 5 0 0 1 5-5h2a5 5 0 0 1 5 5v2 M10 4a3.5 3.5 0 1 0 .01 0 M16 5a3 3 0 0 1 0 6 M18 14q4 1 3 6",
  inbox: "M4 4h16l2 11v5H2v-5z M2 14h6v3h8v-3h6",
  policy: "M12 3l8 3v5q0 7-8 10-8-3-8-10V6z M8 11l3 3 5-5",
  studio: "M3 3h6v6H3z M15 15h6v6h-6z M6 9v9h9",
  answers: "M3 4h18v13H9l-6 4z M7 9h9 M7 12h5",
  library: "M3 4h18v5H3z M5 9v11h14V9 M10 13h4",
  flows: "M3 5h18 M3 12h18 M3 19h18 M8 3v4 M16 10v4 M10 17v4",
  graph: "M12 2l10 6-10 5L2 8z M2 12l10 5 10-5 M2 16l10 5 10-5",
  refresh: "M20 11a8 8 0 1 0-1 5 M20 4v7h-7",
  upload: "M12 16V3 M6 9l6-6 6 6 M4 15v6h16v-6",
  doc: "M5 2h9l5 5v15H5z M14 2v6h5 M9 12h6 M9 16h6",
};
export const icon = (k) =>
  '<svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-linecap="round" stroke-linejoin="round" stroke-width="1.75" aria-hidden="true"><path d="' +
  (icons[k] || icons.policy) +
  '"/></svg>';
export function shell({ api, workspace: w, data, refresh, save, message }) {
  const staff = w.role === "employee";
  const receipts = data.receipts;
  const waiting = receipts.filter((r) =>
    staff ? r.state === "pending" : r.canReview,
  ).length;
  $("#label").textContent =
    names[w.duty] + "　/　" + w.user + (w.unit ? " · " + w.unit : "");
  $("#upload").innerHTML = icon("upload") + "上傳文件";
  $("#refresh").innerHTML = icon("refresh") + "更新";
  $("#studio").innerHTML = icon("studio") + "流程設計中心";
  $("#upOptions").hidden = !staff;
  const choice = $("#grade"),
    hint = $("#gradeHint");
  choice.onchange = () => {
    const l = choice.value;
    hint.hidden = !staff || l === "auto";
    hint.textContent = hint.hidden
      ? ""
      : describe(data, l) + "　實際等級依檢測與前版下限調整。";
  };
  choice.onchange();
  const caps = data.settings.map((x) => x.max_mib).filter(Boolean);
  const formats = data.settings
    .filter((x) => x.extensions.length)
    .map((x) => x.extensions.join("、"));
  $("#quota").hidden = !staff;
  $("#quota").textContent =
    (caps.length ? "單檔 " + Math.min(...caps) + " MiB" : "未設定單檔上限") +
    (formats.length ? " · 允許 " + formats.join(" ∩ ") : " · 所有格式可送檢");
  const menu = $("#driveNav");
  const item = (k, label, n = "") =>
    '<button data-place="' +
    k +
    '">' +
    icon(k) +
    label +
    (n !== "" ? "<em>" + n + "</em>" : "") +
    "</button>";
  menu.innerHTML =
    item(
      "home",
      staff
        ? "所有文件"
        : { analyst: "交付調查", manager: "下載簽核", reviewer: "案件覆核" }[
            w.role
          ],
      staff ? w.documents.length : "",
    ) +
    (staff
      ? item(
          "shared",
          "與我共用",
          w.documents.filter((d) => d.owner !== w.user).length,
        )
      : "") +
    item("inbox", staff ? "我的上傳" : "入庫審核", waiting) +
    (data.settings.length && !staff ? item("policy", "上傳與分級政策") : "");
  const tools = $("#toolbox > .line");
  $("#toolMenu").replaceChildren(...tools.children);
  tools.remove();
  for (const el of $("#toolMenu").querySelectorAll("button"))
    el.insertAdjacentHTML("afterbegin", icon(el.dataset.section));
  const home = $("h1").textContent;
  const canvas = $("#admission");
  function place(k) {
    const files = ["home", "shared"].includes(k);
    if (k !== "tools") $("#tools").hidden = true;
    if (k !== "tools")
      $("#toolMenu")
        .querySelectorAll("button")
        .forEach((el) => el.setAttribute("aria-pressed", "false"));
    $("#fileView").hidden = !files;
    $("#toolbox").hidden = k !== "tools";
    canvas.hidden = files || k === "tools";
    menu
      .querySelectorAll("button")
      .forEach((el) => el.setAttribute("aria-pressed", el.dataset.place === k));
    $("h1").textContent =
      k === "home"
        ? home
        : k === "shared"
          ? "與我共用"
          : k === "policy"
            ? "上傳與分級政策"
            : k === "tools"
              ? "文件工具"
              : staff
                ? "我的上傳"
                : "入庫審核";
    if (files && staff) $("#search")?.reset();
    if (k === "inbox") inbox();
    if (k === "policy") policy();
  }
  for (const el of menu.querySelectorAll("button"))
    el.onclick = () => place(el.dataset.place);
  $("#toolMenu").onclick = (e) => {
    const el = e.target.closest("button");
    if (!el) return;
    const open = el.getAttribute("aria-pressed") === "true";
    place(open ? "tools" : "home");
    if (open) $("h1").textContent = el.textContent;
  };
  menu.firstElementChild.setAttribute("aria-pressed", "true");
  $("#toolbox").hidden = true;
  $("#fileView").hidden = false;
  canvas.hidden = true;
  canvas.replaceChildren();
  function policy() {
    const title = (s) =>
      s.scope === "company"
        ? "全公司"
        : s.scope === "level"
          ? s.target + " · " + grades[s.target]
          : "員工 · " + s.target;
    canvas.innerHTML =
      '<div class="policy-grid"><div id="policies">' +
      data.settings
        .map(
          (s, i) =>
            '<button data-rule="' +
            i +
            '">' +
            esc(title(s)) +
            "<small>" +
            (s.max_mib ? s.max_mib + " MiB" : "無容量上限") +
            "</small></button>",
        )
        .join("") +
      '</div><div class="panel" id="spec"></div></div>';
    const open = (i) => {
      const s = data.settings[i],
        l = s.scope === "level",
        blind = l && s.target === "L5";
      canvas
        .querySelectorAll("[data-rule]")
        .forEach((x) => x.setAttribute("aria-pressed", +x.dataset.rule === i));
      $("#spec").innerHTML =
        "<h2>" +
        esc(title(s)) +
        '</h2><p>公司、個人與分級限制同時生效。容量取最小值，格式取交集。</p><form id="quotaForm"><label>單檔上限（MiB）<input type="number" min="1" step="1" placeholder="留空表示不限制" name="size" value="' +
        (s.max_mib ?? "") +
        '"/></label><label>允許副檔名<input name="ext" value="' +
        esc(s.extensions.join(", ")) +
        '" placeholder="全部格式，或輸入 pdf, docx, xlsx"/></label>' +
        (l
          ? '<label>入庫方式<select name="gate">' +
            Object.entries({
              auto: "檢測通過後入庫",
              security: "資安審核",
              dual: "部門主管及獨立稽核",
              deny: "暫停入庫與存取",
            })
              .filter(([k]) => !blind || ["dual", "deny"].includes(k))
              .map(
                ([k, v]) =>
                  '<option value="' +
                  k +
                  '" ' +
                  (k === s.admission ? "selected" : "") +
                  ">" +
                  v +
                  "</option>",
              )
              .join("") +
            '</select></label><label><input type="checkbox" name="preview" ' +
            (s.preview ? "checked " : "") +
            (blind ? "disabled" : "") +
            '> 允許閱讀與內容處理</label><label><input type="checkbox" name="share" ' +
            (s.share ? "checked " : "") +
            (blind ? "disabled" : "") +
            "> 允許同部門分享</label>"
          : "") +
        (blind
          ? "<p>極機密文件由主管及獨立稽核盲審，禁止預覽、共用及模型讀取。</p>"
          : "") +
        '<button class="primary">儲存政策</button></form><small>版本 ' +
        s.id +
        " · " +
        esc(s.actor) +
        (s.created ? " · " + new Date(s.created).toLocaleString() : "") +
        "</small>";
      $("#quotaForm").onsubmit = async (e) => {
        e.preventDefault();
        const f = new FormData(e.target);
        const result = await api("drive/rules", {
          scope: s.scope,
          target: s.target,
          base: s.id,
          max_mib: f.get("size") ? Number(f.get("size")) : null,
          extensions: f
            .get("ext")
            .split(/[,，\s]+/)
            .filter(Boolean),
          admission: f.get("gate") || "auto",
          share: !l || f.has("share"),
          preview: !l || f.has("preview"),
        });
        data.settings[i] = result;
        policy();
        canvas.querySelector('[data-rule="' + i + '"]').click();
        message("政策已儲存 · 版本 " + result.id);
      };
    };
    canvas
      .querySelectorAll("[data-rule]")
      .forEach((x) => (x.onclick = () => open(+x.dataset.rule)));
    if (data.settings.length) open(0);
    else canvas.innerHTML = "<p>目前沒有可設定的員工。</p>";
  }
  function inbox() {
    canvas.innerHTML =
      '<div class="receipt-top"><p>' +
      (staff
        ? "隔離中的檔案只顯示給您和負責審核的人員。通過後會出現在所有文件。"
        : "只顯示核對所需的資訊。簽核不會授予原文存取權。") +
      '</p><button id="receiptsRefresh">更新紀錄</button></div><div id="receipts"></div>';
    $("#receiptsRefresh").onclick = async () => {
      await refresh();
      $("[data-place=inbox]")?.click();
    };
    if (!receipts.length)
      $("#receipts").innerHTML = '<div class="panel">目前沒有收件紀錄。</div>';
    for (const r of receipts) {
      const card = document.createElement("div");
      card.className = "panel receipt";
      card.dataset.receipt = r.id;
      const pending = r.state === "pending";
      card.innerHTML =
        '<div class="line">' +
        (r.change ? "調級 " + levelTag(r.change.current) + " → " : "") +
        levelTag(r.level) +
        "<b>" +
        esc(r.name || "收件單 #" + r.id) +
        "</b><strong>" +
        (r.change && pending
          ? "調級待審"
          : r.change && r.state === "released"
            ? "已調級"
            : actions[r.state]) +
        "</strong></div><small>#" +
        r.id +
        " · " +
        esc(r.owner) +
        " · " +
        formatSize(r.size) +
        " · " +
        new Date(r.created).toLocaleString() +
        (r.version ? " · DOC-" + r.doc + " v" + r.version : "") +
        "</small><p>" +
        (r.change
          ? "指定 " + esc(r.change.assignee) + "　"
          : r.chosen && r.chosen !== "auto"
            ? "選擇 " + esc(r.chosen) + "　"
            : "") +
        esc(r.inspection) +
        "　防毒 " +
        (r.antivirus === "clean" ? "通過" : "未啟用") +
        (r.opaque ? "　未完成內文檢測，需另行人工查核" : "") +
        (pending ? "　等待" + names[r.waiting] : "") +
        "</p><details><summary>檢視證據與簽核歷程</summary><code>SHA-256　" +
        r.sha256 +
        "</code>" +
        r.trail
          .map(
            (t) =>
              '<div class="event">' +
              esc(t.actor) +
              " · " +
              names[t.role] +
              " · " +
              actions[t.action] +
              " · " +
              esc(reasons[t.reason]) +
              "<small>" +
              new Date(t.at).toLocaleString() +
              "</small></div>",
          )
          .join("") +
        '</details><div class="line controls"><button data-report>簽章收據</button>' +
        (r.canRecheck
          ? '<button class="primary" data-recheck>重新送檢</button>'
          : "") +
        (pending && staff && r.owner === w.user
          ? '<button data-vote="cancel">' +
            (r.change ? "撤回調級" : "撤回上傳") +
            "</button>"
          : "") +
        (r.canReview
          ? '<button data-vote="reject">退回</button><button class="primary" data-vote="approve">' +
            (r.opaque
              ? "已另行查核，核准"
              : r.change
                ? "核准調級"
                : "核准入庫關卡") +
            "</button>"
          : "") +
        "</div>";
      const retry = card.querySelector("[data-recheck]");
      if (retry)
        retry.onclick = async () => {
          retry.disabled = true;
          retry.textContent = "檢查中…";
          try {
            const result = await api("drive/receipts/" + r.id + "/recheck", {
              fingerprint: r.fingerprint,
            });
            await refresh();
            document
              .querySelector('#list [data-key="' + result.doc + '"]')
              ?.click();
            message("檢測通過，已保留原分級並入庫。");
          } finally {
            retry.disabled = false;
            retry.textContent = "重新送檢";
          }
        };
      card.querySelector("[data-report]").onclick = async () =>
        save(
          "receipt-" + r.id + ".json",
          new Blob(
            [
              JSON.stringify(
                await api("drive/receipts/" + r.id + "/report"),
                null,
                2,
              ),
            ],
            { type: "application/json" },
          ),
        );
      for (const btn of card.querySelectorAll("[data-vote]"))
        btn.onclick = async () => {
          const action = btn.dataset.vote;
          if (
            !confirm(
              "收件單 #" +
                r.id +
                " · " +
                (r.change ? r.change.current + " → " : "") +
                r.level +
                " · " +
                r.owner +
                "\nSHA-256 " +
                r.sha256 +
                "\n" +
                btn.textContent +
                "？",
            )
          )
            return;
          btn.disabled = true;
          try {
            const result = await api("drive/receipts/" + r.id, {
              action,
              fingerprint: r.fingerprint,
              reason:
                action === "cancel"
                  ? "withdrawn"
                  : action === "reject"
                    ? "risk"
                    : r.opaque
                      ? "manual"
                      : w.role === "manager"
                        ? "business"
                        : "verified",
            });
            await refresh();
            $("[data-place=inbox]")?.click();
            message(
              "收件單 #" +
                r.id +
                " · " +
                (r.change && result.state === "released"
                  ? "防禦等級已調整"
                  : actions[result.state]),
            );
          } finally {
            btn.disabled = false;
          }
        };
      $("#receipts").append(card);
    }
  }
}
export function reading(box, path, api) {
  const panel = document.createElement("div");
  panel.className = "reader";
  panel.innerHTML =
    '<div class="line"><button id="readDoc" aria-pressed="true">安全閱讀</button><button id="discuss">版本討論</button></div><div class="sheet"></div>';
  box.querySelector("h2").after(panel);
  let seq = 0;
  const show = async (discuss = false, page = 1) => {
    const current = ++seq,
      out = panel.querySelector(".sheet");
    panel.querySelector("#readDoc").setAttribute("aria-pressed", !discuss);
    panel.querySelector("#discuss").setAttribute("aria-pressed", discuss);
    out.textContent = "載入中…";
    try {
      const data = await api(
        path + (discuss ? "comments" : "reader?page=" + page),
      );
      if (current !== seq || !panel.isConnected) return;
      if (discuss) {
        out.innerHTML =
          '<form><input name="body" required maxlength="1000" placeholder="新增版本留言" aria-label="新增版本留言"><button>留言</button></form>' +
          data
            .map(
              (x) =>
                '<div class="post"><small>' +
                esc(x.actor) +
                " · " +
                new Date(x.created).toLocaleString() +
                "</small>" +
                esc(x.body) +
                "</div>",
            )
            .join("");
        out.querySelector("form").onsubmit = async (e) => {
          e.preventDefault();
          await api(path + "comments", {
            body: new FormData(e.target).get("body"),
          });
          show(true);
        };
      } else {
        out.innerHTML =
          "<pre>" +
          esc(data.text) +
          "</pre><small>敏感欄位已遮罩 · " +
          data.page +
          " / " +
          data.pages +
          "</small><small>" +
          esc(data.watermark) +
          "</small>";
        if (data.image?.startsWith("data:image/webp;base64,")) {
          const img = new Image();
          img.alt = "文件圖片預覽";
          img.src = data.image;
          out.querySelector("pre").replaceWith(img);
        }
        if (page > 1 || page < data.pages)
          for (const d of [-1, 1]) {
            if (page + d < 1 || page + d > data.pages) continue;
            const b = document.createElement("button");
            b.textContent = d === -1 ? "上一頁" : "下一頁";
            b.onclick = () => show(false, page + d);
            out.append(b);
          }
      }
    } catch (e) {
      out.textContent = e.message;
    }
  };
  panel.querySelector("#readDoc").onclick = () => show();
  panel.querySelector("#discuss").onclick = () => show(true);
  show();
}

function describe(data, level) {
  const rule = data.levels[level];
  const gate = {
    auto: "檢測通過即入庫",
    security: "需資安審核",
    dual: "主管及獨立稽核雙人覆核",
    deny: "目前暫停入庫",
  };
  if (rule.admission === "deny") return gate.deny;
  const content = [
    gate[rule.admission],
    rule.preview ? "可閱讀" : "不可閱讀",
    rule.share ? "可共用" : "不可共用",
  ];
  if (level === "L1")
    content.unshift(
      data.publicPrefix
        ? "公開檔名須以「" + data.publicPrefix + "」開頭"
        : "尚未設定公開前綴，最低為 L2",
    );
  return content.join(" · ");
}

export function protection(box, d, data, path, api, refresh, message) {
  const current = d.scan.level;
  const pending = data.receipts.find(
    (r) =>
      r.doc === d.id &&
      r.base === d.version &&
      r.change &&
      r.state === "pending",
  );
  const panel = document.createElement("div");
  panel.className = "protection";
  box.querySelector("h2").after(panel);
  if (pending) {
    panel.innerHTML = `<div class="line">${levelTag(current)} → ${levelTag(pending.level)}<button>查看調級申請</button></div>`;
    panel.querySelector("button").onclick = () => {
      $("[data-place=inbox]").click();
      document
        .querySelector('[data-receipt="' + pending.id + '"]')
        ?.scrollIntoView({ block: "center" });
    };
    return;
  }
  const floor = d.scan.detected || current;
  const options = Object.keys(grades).filter(
    (l) => l !== current && l >= floor && data.levels[l].admission !== "deny",
  );
  panel.innerHTML = `<details><summary>${levelTag(current)} <span>申請調整防禦等級</span></summary>
 <form id="regrade">
 <small>檢測下限 ${esc(floor)}。核准前維持原等級，核准後撤銷原共用、下載授權、索引與未完成的工作。</small>
 <label>調整為<select name="target" required><option value="">選擇等級</option>${options.map((l) => `<option value="${l}">${l} ${grades[l]}</option>`).join("")}</select></label>
 <label>交由<select name="assignee" required><option value="">選擇主管或資安人員</option></select></label>
 <small role="status"></small>
 <button class="primary" disabled>送交審核</button>
 </form></details>`;
  const form = panel.querySelector("form"),
    { target, assignee } = form.elements;
  const info = form.querySelector("[role=status]"),
    submit = form.querySelector("button");
  const update = () => {
    const blind = target.value === "L5" || current === "L5";
    const candidates = data.approvers.filter(
      (p) => !blind || p.role === "manager",
    );
    assignee.innerHTML =
      '<option value="">選擇審核人</option>' +
      candidates
        .map(
          (p) =>
            `<option value="${esc(p.name)}">${esc(p.label)} · ${names[p.role]}${p.label === p.name ? "" : " (" + esc(p.name) + ")"}</option>`,
        )
        .join("");
    if (candidates.length === 1) assignee.value = candidates[0].name;
    info.textContent = !options.length
      ? "沒有可調整的等級，請洽資安人員複檢。"
      : !candidates.length
        ? "請管理員指派符合資格的審核人員。"
        : blind
          ? "涉及 L5 須由同部門主管與獨立稽核依序盲審。"
          : "指定人員只取得審核資料。依政策可能需要其他關卡。";
    submit.disabled = !options.length || !candidates.length;
  };
  update();
  target.onchange = update;
  form.onsubmit = async (e) => {
    e.preventDefault();
    submit.disabled = true;
    try {
      const result = await api(path + "protection", {
        current,
        target: target.value,
        assignee: assignee.value,
      });
      await refresh();
      message(
        "調級申請 #" +
          result.receipt +
          " · " +
          result.route.map((k) => names[k]).join(" → "),
      );
    } finally {
      submit.disabled = false;
    }
  };
}
