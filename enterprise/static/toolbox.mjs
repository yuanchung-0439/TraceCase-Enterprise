import { governance, evidence } from "./governance.mjs";
import { securityPanel } from "./security.mjs";
import { board, esc, ops } from "./canvas.mjs";
const $ = (s) => document.querySelector(s);
const choice = (value, label) =>
  `<option value="${esc(value)}">${esc(label)}</option>`;
const branch = { review: "主管覆核", deny: "停止處理", run: "執行替換" };
const options = Object.entries(branch)
  .map(([k, v]) => choice(k, v))
  .join("");
Object.assign(ops, { file: "文件版本", level: "敏感等級", ...branch });
const sections = {
  security: "資安防護中心",
  governance: "防護策略",
  graph: "文件關聯圖",
  library: "資料夾與回收桶",
  answers: "文件問答",
  flows: "流程畫布",
  inbox: "編輯覆核",
  risk: "帳號風險與服務",
};
export function toolbox({ api, workspace, refresh, message }) {
  const root = $("#toolbox");
  const { role, documents, user } = workspace;
  const own = documents.filter((d) => d.owner === user && !d.held);
  const items = own
    .map((d) => choice(d.id, `#${d.id}　${d.name}　v${d.version}`))
    .join("");
  const menu = {
    employee: ["library", "answers", "flows", "inbox"],
    manager: ["inbox"],
    analyst: ["security", "governance", "graph", "risk"],
    reviewer: ["security", "governance"],
  }[role];
  root.innerHTML = menu.length
    ? `<div class="line">${menu.map((id) => `<button data-section="${id}" aria-pressed="false">${sections[id]}</button>`).join("")}</div><section class="panel" hidden id="tools"></section>`
    : "";
  if (!menu.length) return;
  const panel = $("#tools");
  let active = "";
  const actions = {
    library,
    answers,
    flows,
    inbox,
    risk,
    governance: (box) =>
      governance(box, { api, role, documents, refresh, message }),
    graph: (box) => evidence(box, { api, documents }),
    security: (box) =>
      securityPanel(box, { api, role, documents, refresh, message }),
  };
  async function show(id) {
    active = id;
    root
      .querySelectorAll("[data-section]")
      .forEach((b) => b.setAttribute("aria-pressed", id === b.dataset.section));
    panel.hidden = !id;
    panel.replaceChildren();
    if (!id) return;
    const holder = document.createElement("div");
    panel.append(holder);
    holder.innerHTML = `<h2>${sections[id]}</h2>`;
    await actions[id](holder);
  }
  for (const b of root.querySelectorAll("[data-section]"))
    b.onclick = () =>
      show(active === b.dataset.section ? "" : b.dataset.section);
  const apply = async (action, ids, folder = "") => {
    if (!ids.length) throw Error("請選擇文件");
    await api("library", { action, ids, folder });
    await refresh();
    $("#toolbox [data-section=library]").click();
    message("已更新 " + ids.length + " 份文件。");
  };
  async function library(box) {
    const trash = await api("trash");
    if (!box.isConnected) return;
    const folders = [...new Set(own.map((d) => d.folder || ""))];
    box.innerHTML += `<div class="line"><select id="folders" aria-label="資料夾"><option value="*">全部資料夾</option>${folders.map((f) => choice(f, f || "根目錄")).join("")}</select><input id="destination" maxlength="96" placeholder="資料夾路徑，如財務/月結"><button data-op="move">移動</button><button data-op="lock">鎖定</button><button data-op="unlock">解鎖</button><button data-op="trash">移入回收桶</button></div><p>移入回收桶會清除分享和索引，並撤銷未用授權與待執行任務。還原只恢復文件。</p>
   <div class="scroll">${own.map((d) => `<label class="fileline" data-folder="${esc(d.folder)}"><input type="checkbox" value="${d.id}"> <b>${esc(d.name)}</b>　v${d.version}　${esc(d.folder || "根目錄")}　${d.locked ? "已鎖定" : ""}${d.version > 1 ? `<button data-compare="${d.id}">比較上一版</button>` : ""}</label>`).join("") || "尚無自有文件"}</div>
   <div id="diff"></div><h3>回收桶 · ${trash.length}</h3>${trash.map((d) => `<div class="fileline">${esc(d.name)}　v${d.version}<button data-restore="${d.id}">還原</button></div>`).join("")}`;
    $("#folders").onchange = (e) =>
      box
        .querySelectorAll("[data-folder]")
        .forEach(
          (row) =>
            (row.hidden =
              e.target.value !== "*" && row.dataset.folder !== e.target.value),
        );
    for (const b of box.querySelectorAll("[data-op]"))
      b.onclick = () =>
        apply(
          b.dataset.op,
          [
            ...box.querySelectorAll(".fileline:not([hidden]) input:checked"),
          ].map((i) => +i.value),
          $("#destination").value,
        );
    for (const b of box.querySelectorAll("[data-restore]"))
      b.onclick = () => apply("restore", [+b.dataset.restore]);
    for (const b of box.querySelectorAll("[data-compare]"))
      b.onclick = async () => {
        const d = own.find((x) => x.id === +b.dataset.compare);
        const result = await api(
          `documents/${d.id}/compare?left=${d.version - 1}&right=${d.version}`,
        );
        box.querySelector("#diff").innerHTML =
          `<div class="note"><b>${esc(d.name)}　${result.changed ? "內容不同" : "內容一致"}</b>${result.versions.map((v) => `<p>v${v.version}　${v.size} B　${esc(v.result?.level)}<br><code>${v.digest}</code></p>`).join("")}${result.count ? "差異行號（最多 100 行）　" + result.lines.join(", ") : ""}</div>`;
      };
  }
  function answers(box) {
    const indexed = own.filter((d) => d.index);
    box.innerHTML += `<p>請在「文件標籤與編輯」先建立私人索引。從已索引的文件抽取遮罩後的引用，最多選 6 份，問題與候選段落會送至已配置的本機模型。</p><form id="ask"><div class="scroll">${indexed.map((d) => `<label class="fileline"><input name="ids" value="${d.id}" type="checkbox"> ${esc(d.name)} · v${d.version}</label>`).join("")}</div>
   <div class="line"><input name="question" placeholder="例如，差旅核銷需要附什麼？" maxlength="200"><button value="ask" class="primary">查詢引用</button><button value="summary">摘要所選文件</button></div></form><div id="citations"></div>`;
    $("#ask").onsubmit = async (e) => {
      e.preventDefault();
      const mode = e.submitter.value;
      const form = new FormData(e.target);
      const output = $("#citations");
      output.textContent = "正在回查文件版本…";
      const a = await api("answers", {
        mode,
        question:
          form.get("question").trim() || (mode === "summary" ? "整理重點" : ""),
        ids: form.getAll("ids").map(Number),
      });
      output.innerHTML = a.citations.length
        ? `<small>${a.mode === "ollama" ? "本機模型選句" : "規則摘錄"} · 請核對來源</small>` +
          a.citations
            .map(
              (c) =>
                `<blockquote>${esc(c.quote)}<small>DOC-${c.doc} v${c.version}　·　第 ${c.part} 段</small></blockquote>`,
            )
            .join("")
        : "目前沒有足夠依據。";
    };
  }
  async function flows(box) {
    const saved = await api("flows");
    if (!box.isConnected) return;
    box.innerHTML += `<form id="design"><div class="line"><input required name="name" maxlength="60" placeholder="流程名稱"><label>等級達 <select name="level"><option>L3</option><option>L4</option><option>L2</option><option>L1</option><option>L5</option></select></label><label>命中 <select name="match">${options}</select></label><label>其餘 <select name="otherwise">${options}</select></label></div>
   <div id="pipeline"></div>
   <div class="line"><input name="find" required placeholder="尋找文字" maxlength="100"><input name="replacement" placeholder="替換成" maxlength="200"><button class="primary">儲存流程</button></div></form>
   <p>節點可拖曳。點選分支可切換處理方式。流程會保存替換文字，請勿輸入機密。覆核通過後由 Langflow 執行並重新檢測。</p>
   <form class="line" id="runFlow"><select required name="key" aria-label="已儲存流程">${saved.map((f) => choice(f.id, "#" + f.id + " " + f.spec.name)).join("")}</select><select required name="doc" aria-label="執行文件">${items}</select><button>執行所選流程</button></form><p id="flowState"></p>`;
    const form = $("#design");
    function draw() {
      const spec = Object.fromEntries(new FormData(form));
      const nodes = [
        ["file", "目前版本", 10, 110],
        ["level", spec.level + " 以上", 260, 110],
        [spec.match, "命中", 540, 40],
        [spec.otherwise, "其餘", 540, 180],
      ].map(([op, value, x, y], i) => ({
        id: i + 1,
        x,
        y,
        op,
        value,
        count: 1,
      }));
      board(
        $("#pipeline"),
        nodes,
        [
          { from: 1, to: 2 },
          { from: 2, to: 3 },
          { from: 2, to: 4 },
        ],
        true,
        1,
        (node) => {
          const field =
            form.elements[["", "", "level", "match", "otherwise"][node.id]];
          if (!field) return;
          field.selectedIndex =
            (field.selectedIndex + 1) % field.options.length;
          draw();
        },
      );
    }
    form.onchange = draw;
    draw();
    form.onsubmit = async (e) => {
      e.preventDefault();
      await api("flows", Object.fromEntries(new FormData(form)));
      await show("flows");
    };
    const selectFlow = $("#runFlow [name=key]");
    selectFlow.onchange = () => {
      const spec = saved.find((f) => f.id === +selectFlow.value)?.spec;
      if (spec) {
        for (const [key, value] of Object.entries(spec))
          form.elements[key].value = value;
        draw();
      }
    };
    selectFlow.onchange();
    $("#runFlow").onsubmit = async (e) => {
      e.preventDefault();
      const data = Object.fromEntries(new FormData(e.target));
      const d = own.find((d) => d.id === +data.doc);
      const result = await api(`flows/${data.key}/${d.id}/${d.version}`, {});
      if (box.isConnected)
        $("#flowState").textContent =
          `任務 #${result.id}　${result.state === "review" ? "待主管覆核" : "已加入排程"}`;
    };
  }
  async function inbox(box) {
    const data = await api("inbox");
    if (!box.isConnected) return;
    box.innerHTML += `${role === "manager" ? `<form class="line" id="delegate"><input name="agent" required placeholder="同部門代理人帳號"><input name="hours" type="number" min="1" max="168" value="8"><button>委派覆核（小時）</button></form>${data.delegations.map((d) => `<div class="fileline">${esc(d.agent)}　至 ${new Date(d.expires * 1000).toISOString()}<button data-agent="${esc(d.agent)}">撤銷</button></div>`).join("")}` : ""}<h3>待處理 · ${data.reviews.length}</h3>${data.reviews.map((j) => `<div class="fileline">#${j.id}　${esc(j.actor)} · DOC-${j.doc} v${j.version}　${esc(j.find)} → ${esc(j.replacement)}<button data-job="${j.id}" value="yes">同意編輯</button><button data-job="${j.id}" value="no">退回</button></div>`).join("")}`;
    if ($("#delegate"))
      $("#delegate").onsubmit = async (e) => {
        e.preventDefault();
        const f = new FormData(e.target);
        await api("delegations", {
          agent: f.get("agent"),
          hours: +f.get("hours"),
        });
        show("inbox");
      };
    for (const b of box.querySelectorAll("[data-agent]"))
      b.onclick = async () => {
        await api("delegations", { agent: b.dataset.agent, hours: 0 });
        show("inbox");
      };
    for (const b of box.querySelectorAll("[data-job]"))
      b.onclick = async () => {
        await api("inbox/" + b.dataset.job, { approve: b.value === "yes" });
        show("inbox");
      };
  }
  async function risk(box) {
    const [rows, h] = await Promise.all([api("behavior"), api("health")]);
    box.innerHTML += `<div class="note">${h.ok ? "服務正常" : "服務異常"} · ${esc(h.queue)}　待執行 ${h.jobs.queued || 0}　失敗 ${h.jobs.failed || 0}</div>
   <p>比較近 24 小時交付與前七天日平均，並計入拒絕兌換。非上班時段為台北時間 19 至 8 時。歷史不足時只使用規則，分數供調查排序。</p>
   ${rows.map((r) => `<div class="fileline"><b>${esc(r.actor)} · ${r.score} / 100</b><meter value="${r.score}" max="100"></meter>交付 ${r.downloads}　日均 ${r.baseline}　拒絕 ${r.denied}　跨單位拒絕 ${r.cross_unit} 次　非上班 ${r.night} 次　${r.distinct} 份文件<small>${r.signals.mode === "ml" ? `Isolation Forest ${r.signals.isolation} · 重建誤差 ${r.signals.error} / ${r.signals.limit} · 加分 ${r.signals.bonus}` : "規則基線"} · ${r.signals.samples} 筆歷史樣本</small><small>${r.evidence.map((i) => "E" + i).join(" · ")}</small></div>`).join("") || "尚無交付或拒絕事件"}`;
  }
}
