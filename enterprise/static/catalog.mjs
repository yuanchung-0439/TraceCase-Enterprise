import { esc } from "./canvas.mjs";

const $ = (s) => document.querySelector(s);
const stages = {
  queued: "待執行",
  running: "執行中",
  completed: "已發布",
  failed: "失敗",
  cancelled: "已取消",
};
const modes = {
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

export function catalog({ api, refresh, role, model }) {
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
  <label><input type="checkbox" id="useModel" ${model ? "checked" : "disabled"}> ${model ? "本機模型" : "關鍵字模式"}</label>
  <button class="primary">查找</button><button type="reset">清除</button></form>
  <small id="matches">查找範圍包含檔名、標籤、格式與檢測類別，請勿輸入敏感內容。</small>
  <details id="tasks"><summary>Langflow 編輯排程</summary><div id="jobs"></div></details></section>`;
  const search = $("#search"),
    matches = $("#matches");
  let seq = 0;
  search.onsubmit = async (e) => {
    e.preventDefault();
    const request = ++seq;
    matches.textContent = "查找中…";
    const { filters, hits } = await api("search", {
      question: $("#search input").value.trim(),
      use_model: $("#useModel").checked,
    });
    if (request !== seq || !search.isConnected) return;
    matches.textContent = `${modes[filters.mode]}　·　${[filters.group, filters.ext, filters.level, filters.term].filter(Boolean).join(" / ")}　·　${hits.length} 份符合條件`;
    let picked;
    for (const row of document.querySelectorAll("#list .row")) {
      row.hidden = !hits.some((d) => d.id === Number(row.dataset.key));
      if (!row.hidden && !picked) picked = row;
    }
    if (picked) picked.click();
    else
      $("#info").innerHTML =
        "<h2>查無可存取的文件</h2><p>嘗試改用檔名或標籤。</p>";
  };
  search.onreset = () => {
    seq++;
    refresh();
  };
  const tasks = $("#tasks");
  async function load() {
    const jobs = await api("edits");
    if (!tasks.isConnected) return;
    $("#jobs").innerHTML =
      jobs
        .map(
          (j) =>
            `<div class="event"><b>#${j.id}　DOC-${j.doc} v${j.version}　·　${stages[j.state]}</b>　${j.state === "cancelled" ? "" : esc(j.result)} ${j.state === "queued" ? `<button data-cancel="${j.id}">取消</button>` : ""}<small>預定 ${new Date(j.due * 1000).toISOString()}${j.finished ? "　結束 " + new Date(j.finished * 1000).toISOString() : ""}</small></div>`,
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

export function editor(d, api, refresh, message) {
  const path = `documents/${d.id}/${d.version}/`;
  const box = $("#info");
  const enabled = /\.(txt|csv)$/i.test(d.name) && d.size <= 262144;
  const section = document.createElement("section");
  section.innerHTML = `<details id="metadata"><summary>文件標籤與編輯</summary>
  <form id="tags" class="line"><input maxlength="100" placeholder="標籤，例如年度預算" value="${esc(d.tags)}"><button>儲存標籤</button></form>
  ${
    enabled
      ? `<h3>Langflow 文字替換</h3>
   <div class="steps"><span>讀取 v${d.version}</span> → <span>替換全文</span> → <span>檢測並升版</span></div>
   <p>完全比對並替換所有相符文字。升版將使未使用的申請及當版分享失效。</p>
   <form id="edit"><label>原文字<input required maxlength="100" name="find"></label><label>替換成<input name="replacement" maxlength="200" placeholder="留空表示刪除"></label>
   <label>執行時間（本地時區，留空立即排入）<input type="datetime-local" name="when"></label>
   <button class="primary">建立編輯排程</button></form>`
      : "<p>文字替換支援 256 KiB 以內的 TXT 和 CSV。</p>"
  }</details>`;
  box.append(section);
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
      const { find, replacement, when } = Object.fromEntries(
        new FormData(form),
      );
      const job = await api(path + "edits", {
        find,
        replacement,
        due: when ? Math.floor(new Date(when).getTime() / 1000) : null,
      });
      form.reset();
      $("#tasks").open = true;
      message("已建立排程 #" + job.id + "。請在 Langflow 編輯排程查看進度。");
    };
}
