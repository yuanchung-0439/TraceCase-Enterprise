import { esc } from "./canvas.mjs";

const $ = (s) => document.querySelector(s);
const stages = {
  review: "待主管覆核",
  queued: "待執行",
  running: "執行中",
  completed: "已發布",
  failed: "失敗",
  cancelled: "已取消",
};
const modes = {
  keyword: "內文詞組",
  semantic: "語意相似度",
  rules: "關鍵字",
  model: "Ollama",
  offline: "模型離線，改用關鍵字",
  rejected: "無效條件，改用關鍵字",
};
let timer;

export function resetCatalog() {
  clearInterval(timer);
  $("#catalog").replaceChildren();
}

export function catalog({ api, role, model, embedding }) {
  resetCatalog();
  const box = $("#catalog");
  if (role === "analyst") {
    box.innerHTML = `<details class="panel"><summary>操作稽核　·　最近 100 筆</summary><div class="line"><button id="reloadAudit">更新紀錄</button><label><input type="checkbox" id="denied"> 只看錯誤與拒絕</label></div><div id="log"></div></details>`;
    const load = async () => {
      const log = $("#log");
      const events = await api("audit?denied=" + $("#denied").checked);
      log.innerHTML =
        events
          .map(
            (r) =>
              `<div class="event"><b>${r.status}　${esc(r.actor)}</b>　${r.method} ${esc(r.route)} ${esc(r.target)}<small>${r.at.slice(0, 19)} UTC　·　${r.ms} ms</small></div>`,
          )
          .join("") || "<p>查無紀錄</p>";
    };
    $("#reloadAudit").onclick = load;
    $("#denied").onchange = load;
    box.querySelector("details").ontoggle = (e) => {
      if (e.target.open) load();
    };
    return;
  }
  if (role !== "employee") return;
  box.innerHTML = `<section class="panel"><form class="line" id="search">
  <input required maxlength="160" placeholder="找文件，例如「找出薪資 CSV 文件」" aria-label="文件查找">
  <select id="scope" aria-label="查找範圍"><option value="catalog">授權目錄</option><option value="keyword">我的內文</option>${embedding ? '<option value="semantic">語意查找</option>' : ""}</select>
  <label><input type="checkbox" id="useModel" ${model ? "checked" : "disabled"}> ${model ? "本機模型" : "關鍵字模式"}</label>
  <button class="primary">查找</button><button type="reset">清除</button></form>
  <small id="matches">查找範圍包含檔名、標籤、格式與檢測類別，請勿輸入敏感內容。</small>
  <details id="tasks"><summary>Langflow 編輯排程</summary><div id="jobs"></div></details></section>`;
  const search = $("#search"),
    matches = $("#matches");
  const scope = $("#scope");
  const sharedOnly = () =>
    Boolean($("#driveNav [data-place=shared][aria-pressed=true]"));
  const initialHint = matches.textContent;
  scope.onchange = () => {
    $("#useModel").parentElement.hidden = scope.value !== "catalog";
    matches.textContent =
      scope.value === "catalog"
        ? "依檔名、標籤、格式與檢測類別查找。"
        : "僅查詢您已建立索引的文件。語意相似度不代表原文相同。";
  };
  let seq = 0;
  search.onsubmit = async (e) => {
    e.preventDefault();
    const request = ++seq;
    matches.textContent = "查找中…";
    const { filters, hits: results } = await api("search", {
      question: $("#search input").value.trim(),
      use_model: $("#useModel").checked,
      scope: scope.value,
    });
    if (request !== seq || !search.isConnected) return;
    const hits = sharedOnly()
      ? results.filter(
          (hit) =>
            $('#list [data-key="' + hit.id + '"]')?.dataset.mine === "false",
        )
      : results;
    matches.textContent = `${modes[filters.mode]}　·　${[filters.group, filters.ext, filters.level, filters.term].filter(Boolean).join(" / ")}　·　${hits.length} 份符合條件`;
    let picked;
    document.querySelectorAll(".hit").forEach((n) => n.remove());
    for (const row of document.querySelectorAll("#list .row")) {
      row.hidden = !hits.some((d) => d.id === Number(row.dataset.key));
      if (!row.hidden && !picked) picked = row;
    }
    for (const hit of hits) {
      const row = document.querySelector(`#list [data-key="${hit.id}"]`);
      if (!row) continue;
      $("#list").append(row);
      if (hit.part) {
        const marker = document.createElement("small");
        marker.className = "hit";
        marker.textContent =
          "內文第 " +
          hit.part +
          " 段" +
          (filters.mode === "semantic" ? "　相似度 " + hit.score : "");
        row.firstElementChild.append(marker);
      }
    }
    if (picked) $("#list .row:not([hidden])").click();
    else
      $("#info").innerHTML =
        "<h2>查無可存取的文件</h2><p>嘗試改用檔名或標籤。</p>";
  };
  search.onreset = () => {
    seq++;
    matches.textContent = initialHint;
    $("#useModel").parentElement.hidden = false;
    const shared = sharedOnly();
    const rows = Array.from(document.querySelectorAll("#list .row"));
    rows.sort((a, b) => Number(b.dataset.key) - Number(a.dataset.key));
    for (const row of rows) {
      row.querySelector(".hit")?.remove();
      row.hidden = shared && row.dataset.mine === "true";
      $("#list").append(row);
    }
    const first = rows.find((row) => !row.hidden);
    if (first) first.click();
    else
      $("#info").innerHTML = shared
        ? "<p>目前沒有其他人與您共用的文件。</p>"
        : "<h2>文件資訊</h2><p>已入庫的文件會顯示在這裡。</p>";
  };
  const tasks = $("#tasks");
  async function load() {
    const jobs = await api("edits");
    if (!tasks.isConnected) return;
    $("#jobs").innerHTML =
      jobs
        .map(
          (j) =>
            `<div class="event"><b>#${j.id}　DOC-${j.doc} v${j.version}　·　${stages[j.state]}</b> ${j.remaining > 1 ? (j.repeat === "daily" ? "每日" : "每週") + " · 剩 " + j.remaining + " 次" : ""}　${j.state === "cancelled" ? "" : esc(j.result)} ${["queued", "review"].includes(j.state) ? `<button data-cancel="${j.id}">取消</button>` : ""}<small>預定 ${new Date(j.due * 1000).toISOString()}${j.finished ? "　結束 " + new Date(j.finished * 1000).toISOString() : ""}</small></div>`,
        )
        .join("") || "<p>尚無排程。選擇自己的 TXT 或 CSV 建立編輯任務。</p>";
    $("#jobs")
      .querySelectorAll("button")
      .forEach(
        (b) =>
          (b.onclick = async () => {
            await api("edits/" + b.dataset.cancel + "/cancel", {});
            await load();
          }),
      );
    if (
      jobs.some(
        (j) =>
          j.state === "completed" &&
          document
            .querySelector(`#list [data-key="${j.doc}"]`)
            ?.innerText.includes("v" + j.version + "　"),
      )
    ) {
      $("#jobs").insertAdjacentHTML(
        "afterbegin",
        "<p>已發布新版本，請按「重新整理」取得最新文件。</p>",
      );
    }
  }
  tasks.ontoggle = () => {
    if (!tasks.isConnected) return;
    clearInterval(timer);
    if (tasks.open) {
      load();
      timer = setInterval(load, 3000);
    }
  };
}

export function editor(d, api, refresh, message, embedding) {
  const path = `documents/${d.id}/${d.version}/`;
  const box = $("#info");
  const enabled = /\.(txt|csv)$/i.test(d.name) && d.size <= 262144;
  const section = document.createElement("section");
  section.innerHTML = `<details id="metadata"><summary>文件標籤與編輯</summary>
  <h3>私人內文索引</h3><p>${d.index ? "已索引 · " + esc(d.index) : "尚未索引"}。僅本人可查找，升版後清除。語意索引會將規則遮罩後的內文送往本機嵌入模型。</p>
  <div class="line"><button data-index="keyword">建立詞組索引</button>${embedding ? '<button data-index="semantic">建立語意索引</button>' : ""}${d.index ? '<button data-index="remove">移除索引</button>' : ""}</div>
  <form id="tags" class="line"><input maxlength="100" placeholder="標籤，例如年度預算" value="${esc(d.tags)}"><button>儲存標籤</button></form>
  ${
    enabled
      ? `<h3>Langflow 文字替換</h3>
   <div class="steps"><span>讀取 v${d.version}</span> → <span>替換全文</span> → <span>檢測並升版</span></div>
   <p>完全比對並替換所有相符文字。升版將使未使用的申請及當版分享失效。</p>
   <form id="edit"><label>原文字<input required maxlength="100" name="find"></label><label>替換成<input name="replacement" maxlength="200" placeholder="留空表示刪除"></label>
   <label>執行時間（本地時區，留空立即排入）<input type="datetime-local" name="when"></label>
   <div class="line"><label>執行頻率<select name="repeat"><option value="once">單次</option><option value="daily">每日</option><option value="weekly">每週</option></select></label><label hidden>總次數<input name="runs" type="number" value="2" min="2" max="52"></label></div>
   <p id="scheduleHelp" hidden>用 {{date}} 帶入預定日（台北時間）。例如將唯一的「更新日期待填」替換成「更新日 {{date}}」，後續會更新上次日期。</p>
   <button class="primary">建立編輯排程</button></form>`
      : "<p>文字替換支援 256 KiB 以內的 TXT 和 CSV。</p>"
  }</details>`;
  box.append(section);
  section.querySelectorAll("[data-index]").forEach(
    (b) =>
      (b.onclick = async () => {
        b.disabled = true;
        try {
          const result = await api(path + "index", { action: b.dataset.index });
          await refresh();
          message(
            result.parts
              ? "索引已建立，共 " + result.parts + " 段。"
              : "已移除內文索引。",
          );
        } finally {
          b.disabled = false;
        }
      }),
  );
  if (enabled) {
    const form = $("#edit");
    const frequency = form.elements.repeat;
    const toggle = () => {
      form.elements.runs.parentElement.hidden = frequency.value === "once";
      $("#scheduleHelp").hidden = frequency.value === "once";
      form.elements.runs.disabled = frequency.value === "once";
    };
    frequency.onchange = toggle;
    form.onreset = () => queueMicrotask(toggle);
    toggle();
  }
  $("#tags").onsubmit = async (e) => {
    e.preventDefault();
    await api(path + "tags", { labels: $("#tags input").value });
    await refresh();
    message("已更新文件標籤。");
  };
  if (enabled)
    $("#edit").onsubmit = async (e) => {
      e.preventDefault();
      const form = e.target;
      const { find, replacement, when, repeat, runs } = Object.fromEntries(
        new FormData(form),
      );
      const job = await api(path + "edits", {
        find,
        replacement,
        repeat,
        runs: repeat === "once" ? 1 : Number(runs),
        due: when ? Math.floor(new Date(when).getTime() / 1000) : null,
      });
      form.reset();
      $("#tasks").open = true;
      message("已建立排程 #" + job.id + "。請在 Langflow 編輯排程查看進度。");
    };
}
