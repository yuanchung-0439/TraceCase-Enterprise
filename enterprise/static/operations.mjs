import { board, esc, ops } from "./canvas.mjs";
Object.assign(ops, {
  source: "案件快照",
  category: "篩選類別",
  actor: "比對帳號",
  result: "引用事件",
});
const groups = {
  all: "全部事件",
  approval: "簽核與申請",
  delivery: "傳輸過程",
  refused: "拒絕與失效",
  complete: "完成回應",
};
const states = {
  new: "待調查",
  open: "調查中",
  submitted: "待覆核",
  returned: "已退回",
  closed: "已結案",
};
const verbs = { open: "立案", submit: "送審", return: "退回", close: "結案" };
const $ = (s) => document.querySelector(s);
const stamp = (s) => s.slice(0, 19).replace("T", " ");
export function classification(scan) {
  if (!scan) return "<p>此版本尚無檢測結果</p>";
  const hits = Object.entries(scan.fields).map(
    ([field, n]) => esc(field) + " × " + n,
  );
  return `<div class="scan ${scan.level}"><b>${esc(scan.level)}</b> ${hits.join("　") || "未命中敏感欄位"}<small>${esc(scan.method)} · ${esc(scan.rule)}　僅顯示分類與命中數</small></div>`;
}
export function operations({ api, save, labels }) {
  const root = $("#operations");
  let reviewer = false,
    active = null,
    timer,
    seq = 0,
    sync = 0;
  function clear() {
    clearInterval(timer);
    active = null;
    seq++;
    sync++;
    root.replaceChildren();
    root.hidden = true;
    $("#regular").hidden = false;
    $("nav").hidden = true;
    $("#sync").textContent = "";
    $("#alerts").textContent = "告警與案件";
  }
  function show(role) {
    if (!["analyst", "reviewer"].includes(role)) return;
    reviewer = role === "reviewer";
    $("nav").hidden = false;
    $("#activity").hidden = reviewer;
    $("#activity").onclick = () => switchView(false);
    $("#alerts").onclick = () => switchView(true);
    clearInterval(timer);
    switchView(reviewer || !root.hidden);
    timer = setInterval(() => {
      if (!document.hidden) queue();
    }, 15000);
  }
  function switchView(open) {
    root.hidden = !open;
    $("#regular").hidden = open;
    $("#activity").setAttribute("aria-pressed", !open);
    $("#alerts").setAttribute("aria-pressed", open);
    if (open && !root.children.length)
      root.innerHTML =
        '<aside class="panel"><h2>案件佇列</h2><div id="queue"></div></aside><section class="panel" id="detail"></section>';
    queue();
  }
  async function queue() {
    const request = ++sync;
    const rows = await api("alerts");
    if (request !== sync) return;
    $("#alerts").textContent =
      (reviewer ? "待辦與歸檔" : "告警與案件") +
      " · " +
      rows.filter((r) => r.state !== "closed").length;
    $("#sync").textContent =
      "每 15 秒更新佇列　" + new Date().toISOString().slice(11, 19) + " UTC";
    if (root.hidden) return;
    const box = $("#queue");
    box.innerHTML = rows.length ? "" : "<p>目前沒有待辦或歷史案件。</p>";
    for (const row of rows) {
      const btn = document.createElement("button");
      btn.className = "alert";
      btn.setAttribute("aria-pressed", active === row.id);
      btn.innerHTML = `<small>C${row.id}　·　申請 #${row.ticket}　<span>${states[row.state]}</span></small><b>${esc(row.rule)}</b><small>${esc(row.actor)}　${stamp(row.at).slice(5)}</small>`;
      btn.onclick = () => select(row);
      box.append(btn);
    }
    if (active === null && rows.length) select(rows[0]);
    if (!rows.length)
      $("#detail").innerHTML =
        "<h2>尚無案件</h2><p>" +
        (reviewer
          ? "由分析師送審後出現在這裡。"
          : "交付含有 salary 欄位的測試文件，即可查看敏感文件告警。") +
        "</p>";
  }
  async function select(row) {
    const start = ++seq;
    active = row.id;
    $("#queue")
      .querySelectorAll("button")
      .forEach((b) =>
        b.setAttribute(
          "aria-pressed",
          b.querySelector("small").textContent.startsWith("C" + row.id + "　"),
        ),
      );
    const box = $("#detail");
    box.innerHTML = `<small>事件 E${row.id}　/　申請 #${row.ticket}</small><h2>${esc(row.rule)}</h2>`;
    if (row.state === "new") {
      box.innerHTML += `<p>${stamp(row.at)} UTC　·　${esc(row.actor)}</p><p>立案時固定文件雜湊、檢測結果和目前的相關事件。後續交付紀錄仍可在「交付紀錄」查詢。</p><button id="openCase" class="primary">立案並保存證據</button>`;
      $("#openCase").onclick = async () => {
        const item = await api("cases/" + row.id, {
          action: "open",
          revision: 0,
        });
        if (start === seq) {
          render(item);
          queue();
        }
      };
    } else {
      const item = await api("cases/" + row.id);
      if (start === seq) render(item);
    }
  }
  function render(item) {
    const start = ++seq;
    const path = "cases/" + item.case;
    const editable = reviewer
      ? item.state === "submitted"
      : ["open", "returned"].includes(item.state);
    const prior = item.history.filter((h) => h.query).at(-1)?.query;
    const actors = [...new Set(item.events.map((e) => e.actor))];
    $("#detail").innerHTML =
      `<small>CASE　C${item.case}　/　DOC-${item.doc} v${item.version}　/　申請 #${item.ticket}</small>
   <div class="line"><h2>${esc(item.rule)}　·　${states[item.state]}</h2> </div>
   <details><summary>版本檢測與 SHA-256</summary>${classification(item.scan)}<code>${item.digest}</code></details>
   <h3>調查畫布</h3>
   ${reviewer ? "" : '<form id="plan" class="line"><input id="question" required maxlength="240" placeholder="例如，哪些下載已完成回應？"><button>產生篩選草稿</button></form><small id="draft">僅將問題傳給本機模型，請勿輸入個資。確認條件後執行。</small>'}
   <form id="filters" class="line"><select aria-label="事件類別" id="group">${Object.entries(
     groups,
   )
     .map(([id, name]) => `<option value="${id}">${name}</option>`)
     .join("")}</select>
   <select aria-label="事件帳號" id="actor"><option value="">所有帳號</option>${actors.map((a) => `<option>${esc(a)}</option>`).join("")}</select>
   <button class="primary">執行流程</button></form>
   <div id="board"></div><div id="finding"></div><div id="evidence"></div>
   <h3>調查與覆核紀錄</h3>
   ${item.history.map((h) => `<div class="event"><b>${esc(h.actor)} · ${verbs[h.action]}</b>　${esc(h.note)}<small>${stamp(h.at)}　${h.query ? "引用 " + h.query.citations.map((id) => "E" + id).join("、") : ""}</small></div>`).join("")}
   ${editable ? `<form id="reviewForm"><textarea maxlength="800" minlength="2" required placeholder="${reviewer ? "覆核意見或退回原因" : "填寫判讀依據與待確認事項，連同流程結果送審"}"></textarea><div class="line">${reviewer ? '<button value="return">退回補件</button><button value="close" class="primary">覆核結案</button>' : '<button value="submit" class="primary">引用結果並送審</button>'}</div></form>` : ""}
   ${item.state === "closed" ? '<button id="report" class="primary">下載簽章報告</button>' : ""}`;
    let query,
      version = 0;
    if (prior) {
      $("#group").value = prior.group;
      $("#actor").value = prior.actor;
    }
    function changed() {
      query = null;
      version++;
      $("#board").replaceChildren();
      $("#evidence").replaceChildren();
      $("#finding").textContent = "篩選條件已更新，請執行流程。";
    }
    $("#filters").onchange = changed;
    if ($("#plan"))
      $("#plan").onsubmit = async (e) => {
        e.preventDefault();
        const output = $("#draft");
        output.textContent = "正在轉換調查問題…";
        const v = ++version;
        const data = await api(path + "/plan", {
          question: $("#question").value,
        });
        if (start !== seq || v !== version) return;
        $("#group").value = data.group;
        $("#actor").value = "";
        changed();
        output.textContent =
          {
            rules: "關鍵字比對",
            model: "本機模型",
            offline: "模型離線，改用關鍵字",
            rejected: "草稿無效，改用關鍵字",
          }[data.mode] +
          " · " +
          groups[data.group] +
          "　請確認下方條件";
      };
    async function run(e) {
      e?.preventDefault();
      const v = ++version,
        params = { group: $("#group").value, actor: $("#actor").value };
      const result = await api(path + "/query", params);
      if (start !== seq || v !== version) return;
      query = params;
      $("#finding").textContent = result.summary;
      const nodes = [
        ["source", "C" + item.case, item.events.map((e) => e.id)],
        ["category", groups[query.group], result.matched],
        ["actor", query.actor || "所有帳號", result.citations],
        ["result", "送審範圍", result.citations],
      ].map(([op, value, ids], i) => ({
        id: i + 1,
        x: 20 + i * 218,
        y: 102,
        op,
        value,
        count: ids.length,
        ids,
      }));
      const inspect = (n) => {
        $("#evidence").innerHTML =
          `<small>${ops[n.op]}　/　${n.ids.length} 筆</small>` +
          item.events
            .filter((e) => n.ids.includes(e.id))
            .map(
              (e) =>
                `<div class="event"><b>E${e.id}　${labels[e.kind]}</b>　${esc(e.actor)}　${e.bytes === null ? "" : e.bytes + " B"} ${esc(e.reason)}<small>${stamp(e.at)}　·　DOC-${e.doc} v${e.version} ${e.ticket ? " · #" + e.ticket : ""}</small></div>`,
            )
            .join("");
      };
      board(
        $("#board"),
        nodes,
        [1, 2, 3].map((i) => ({ from: i, to: i + 1 })),
        true,
        4,
        inspect,
      );
      inspect(nodes[3]);
    }
    $("#filters").onsubmit = run;
    run();
    if (editable)
      $("#reviewForm").onsubmit = async (e) => {
        e.preventDefault();
        if (!reviewer && !query) throw Error("請執行流程後再送審");
        const action = e.submitter.value;
        const data = await api(path, {
          action,
          revision: item.history.length,
          query: reviewer ? null : query,
          note: $("#reviewForm textarea").value,
        });
        if (start !== seq) return;
        if (action === "return") {
          active = null;
          seq++;
          $("#detail").innerHTML = "<h2>已退回補件</h2>";
        } else render(data);
        queue();
      };
    if ($("#report"))
      $("#report").onclick = async () =>
        save(
          "C" + item.case + ".json",
          new Blob([JSON.stringify(await api(path + "/report"), null, 2)], {
            type: "application/json",
          }),
        );
  }
  return { show, clear };
}
