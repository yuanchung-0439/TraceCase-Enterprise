import { esc } from "./canvas.mjs";

const $ = (s) => document.querySelector(s);
const modes = {
  keyword: "內文詞組",
  semantic: "語意相似度",
  rules: "關鍵字",
  model: "Ollama",
  offline: "模型離線，改用關鍵字",
  rejected: "無效條件，改用關鍵字",
};

export function resetCatalog() {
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
  <small id="matches">查找範圍包含檔名、標籤、格式與檢測類別，請勿輸入敏感內容。</small></section>`;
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
${enabled ? '<button type="button" id="applyFlow">在流程設計中心編輯</button>' : ""}</details>`;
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
  if (enabled) $("#applyFlow").onclick = () => $("#studio").click();
  $("#tags").onsubmit = async (e) => {
    e.preventDefault();
    await api(path + "tags", { labels: $("#tags input").value });
    await refresh();
    message("已更新文件標籤。");
  };
}
