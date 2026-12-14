import { esc, types, kinds, ops, graph, board } from "./canvas.mjs";

const $ = (s) => document.querySelector(s);
const body = $("#body");
const tabs = {
  timeline: "事件時間軸",
  map: "關聯圖譜",
  flow: "調查流程畫布",
  sources: "證據庫",
  notes: "調查筆記",
};
let cid,
  data,
  tab = "timeline",
  scope = null,
  selected,
  focus,
  page = 0,
  keyword = "",
  kind = "",
  onlyNotes = false;
let linking = null,
  nodes = [],
  run = null,
  active = 1,
  dirty = false,
  verified = null;
const ids = new Map();
const fmt = (s) =>
  s
    .replace("T", " ")
    .replace(/\.000000Z$/, "")
    .replace("+00:00", "");
const opt = (v, t, current) =>
  `<option value="${esc(v)}" ${v === current ? "selected" : ""}>${esc(t)}</option>`;
const options = (obj, v) =>
  Object.entries(obj)
    .map(([k, t]) => opt(k, t, v))
    .join("");
const source = (e) =>
  e.source_name +
  " · " +
  (/\.xml$/i.test(e.source_name) ? "事件序號 " : "行 ") +
  e.line;
const notes = (e) => data.notes.filter((n) => n.eid === e.id);
const events = () =>
  scope ? data.events.filter((e) => scope.ids.has(e.id)) : data.events;
function message(text = "") {
  $("#status").textContent = text;
  $("#status").hidden = !text;
}
window.onunhandledrejection = (e) => {
  message(e.reason.message);
  e.preventDefault();
};
async function api(route, payload) {
  const opts =
    payload === undefined
      ? {}
      : {
          method: "POST",
          headers: { "X-TraceCase": "1" },
          body: payload instanceof File ? payload : JSON.stringify(payload),
        };
  const res = await fetch(
    "/api/" + route + (route.includes("?") ? "&" : "?") + "case=" + (cid || 0),
    opts,
  );
  const result = await res.json();
  if (!res.ok) throw Error(result.error);
  return result;
}
async function load(id) {
  const cases = await api("cases");
  cid = id || cases[0].id;
  $("#cases").innerHTML = cases.map((c) => opt(c.id, c.title, cid)).join("");
  data = await api("case");
  $("#caseTitle").textContent =
    "TC-" + String(cid).padStart(3, "0") + "　/　" + data.case.title;
  ids.clear();
  for (const e of data.events) ids.set(e.id, e);
  scope = null;
  verified = null;
  dirty = false;
  selected = null;
  focus = null;
  reset();
  if (data.runs.length) await readRun(data.runs[0].id);
  else {
    nodes = structuredClone(data.template);
    run = null;
    active = 1;
  }
  show(data.events.length ? "timeline" : "sources");
}
function reset() {
  page = 0;
  keyword = "";
  kind = "";
  onlyNotes = false;
}
function show(key) {
  tab = key;
  message();
  $("h1").textContent = tabs[key];
  document
    .querySelectorAll("nav button")
    .forEach((b) => b.setAttribute("aria-pressed", b.value === key));
  const bar = $("#scope");
  bar.hidden = !scope || !["timeline", "map"].includes(key);
  if (!bar.hidden) {
    bar.innerHTML =
      "<b>" +
      esc(scope.label) +
      "　·　" +
      events().length +
      " 筆</b><button>清除範圍 ×</button>";
    bar.querySelector("button").onclick = () => {
      scope = null;
      focus = null;
      reset();
      show(key);
    };
  }
  ({ timeline, map: mapView, flow: workflow, sources, notes: notebook })[key]();
}
function narrow(label, list, to) {
  scope = { label, ids: new Set(list) };
  selected = null;
  focus = null;
  reset();
  show(to);
}
function stats() {
  return [
    ["來源檔案", data.sources.length],
    ["事件總數", data.events.length],
    ["涉及主機", new Set(data.events.map((e) => e.host)).size],
    ["調查筆記", data.notes.length],
  ]
    .map(
      ([label, n]) =>
        "<article>" + label + "<strong>" + n + "</strong></article>",
    )
    .join("");
}
function timeline() {
  body.innerHTML =
    '<div class="cards">' +
    stats() +
    '</div><div class="split"><div class="panel"><div class="flex tools"><input id="find" placeholder="搜尋路徑、程序、帳號、主機…" aria-label="搜尋事件"><select id="kind"><option value="">所有類型</option>' +
    options(kinds, kind) +
    '</select><button id="pinned" aria-pressed="' +
    onlyNotes +
    '">有筆記</button><button id="plot">繪製關聯圖</button></div><div id="list"></div><div class="flex pages"><button id="prev">上一頁</button><output></output><button id="next">下一頁</button></div></div><div class="panel" id="info"></div></div>';
  $("#find").value = keyword;
  $("#find").oninput = (e) => {
    keyword = e.target.value;
    page = 0;
    rows();
  };
  $("#kind").onchange = (e) => {
    kind = e.target.value;
    page = 0;
    rows();
  };
  $("#pinned").onclick = () => {
    onlyNotes = !onlyNotes;
    page = 0;
    timeline();
  };
  $("#prev").onclick = () => {
    page--;
    rows();
  };
  $("#next").onclick = () => {
    page++;
    rows();
  };
  rows();
}
function matchesTimeline() {
  return events().filter(
    (e) =>
      (!kind || kind === e.kind) &&
      (!onlyNotes || notes(e).length) &&
      Object.values(e).some((v) =>
        String(v).toLowerCase().includes(keyword.trim().toLowerCase()),
      ),
  );
}
function rows() {
  const matches = matchesTimeline();
  const slice = matches.slice(page * 10, page * 10 + 10);
  const current =
    slice.find((e) => e.id === selected) ||
    slice.find((e) => e.kind === "modify" && e.path.includes("Payroll")) ||
    slice[0];
  $("#plot").onclick = () =>
    narrow(
      "時間軸篩選",
      matches.map((e) => e.id),
      "map",
    );
  $("#plot").disabled = !matches.length;
  $("#prev").disabled = !page;
  $("#next").disabled = (page + 1) * 10 >= matches.length;
  $("output").textContent =
    matches.length +
    " 筆　" +
    (matches.length ? page + 1 : 0) +
    " / " +
    Math.ceil(matches.length / 10);
  $("#list").innerHTML =
    slice
      .map(
        (
          e,
        ) => `<button class="row" data-id="${e.id}" aria-pressed="${current === e}">
    <time>${esc(fmt(e.at).slice(11, 19))}<small>${esc(e.at.slice(0, 10))}</small></time>
    <span class="tag ${e.kind}">${kinds[e.kind]}</span><span><b>${esc(e.path || e.process || e.user || e.host)}</b>
    <small>${esc(e.host)}　·　${esc(e.user || "帳號未知")}　·　${esc(e.source_name)}${notes(e).length ? "　●" : ""}</small></span></button>`,
      )
      .join("") || "<p>無符合條件的事件</p>";
  document.querySelectorAll(".row").forEach(
    (b) =>
      (b.onclick = () => {
        selected = +b.dataset.id;
        rows();
      }),
  );
  if (current) {
    selected = current.id;
    inspect(current);
  } else $("#info").textContent = "請匯入證據或調整篩選條件。";
}
function inspect(e) {
  const fields = {
    at: "時間 UTC",
    host: "主機",
    user: "帳號",
    process: "程序",
    parent: "父程序",
    pid: "PID",
    path: "物件",
    code: "事件代碼",
    bytes: "位元組",
    reason: "原因",
    record: "紀錄編號",
  };
  $("#info").innerHTML =
    `<h2>事件 #${e.id}　·　${kinds[e.kind]}</h2><p>${esc(source(e))}</p><dl>` +
    Object.entries(fields)
      .filter(([key]) => e[key])
      .map(
        ([key, label]) => "<dt>" + label + "</dt><dd>" + esc(e[key]) + "</dd>",
      )
      .join("") +
    '</dl><button id="context">查看同機同帳號前後 2 分鐘</button><h3>調查筆記</h3>' +
    notes(e)
      .map((n) => '<p class="note">' + esc(n.note) + "</p>")
      .join("") +
    '<form id="memo"><textarea placeholder="記錄觀察事實、推論與待確認事項" required maxlength="2000"></textarea><button class="primary">加入筆記</button></form>';
  $("#context").disabled = !e.user;
  $("#context").onclick = () =>
    narrow(
      "事件 #" + e.id + " 前後 2 分鐘",
      data.events
        .filter(
          (r) =>
            e.host.toLowerCase() === r.host.toLowerCase() &&
            e.user.toLowerCase() === r.user.toLowerCase() &&
            Math.abs(Date.parse(e.at) - Date.parse(r.at)) <= 120000,
        )
        .map((r) => r.id),
      "timeline",
    );
  $("#memo").onsubmit = async (ev) => {
    ev.preventDefault();
    await api("note", { eid: e.id, note: $("textarea").value });
    data = await api("case");
    timeline();
    message("已加入案件筆記，匯出報告將附上事件與來源。");
  };
}
function jump(id) {
  scope = null;
  reset();
  selected = id;
  page = Math.floor(data.events.findIndex((e) => e.id === id) / 10);
  show("timeline");
}
function mapView() {
  const g = graph(events());
  body.innerHTML =
    '<div class="panel flex tools"><b>' +
    g.nodes.length +
    " / " +
    g.total +
    " 個實體　·　" +
    g.edges.length +
    ' 條關聯</b><span>同事件欄位共現，線條方向表示欄位順序，不代表因果。每類最多顯示前 10 個。</span></div><div class="split"><div class="board"></div><div class="panel" id="info"></div></div>';
  if (!g.nodes.length) {
    $("#info").textContent = "此範圍無事件";
    return;
  }
  function choose(n) {
    focus = n.id;
    const list = n.ids.map((id) => ids.get(id));
    $("#info").innerHTML =
      "<small>" +
      types[n.type] +
      "　/　" +
      list.length +
      " 筆</small><h2>" +
      esc(n.label) +
      "</h2><p>" +
      esc(n.host) +
      '</p><button id="trace" class="primary">查看關聯時間軸</button><h3>來源事件 · 最早 20 筆</h3>' +
      list
        .slice(0, 20)
        .map(
          (e) =>
            '<button class="link" data-id="' +
            e.id +
            '">#' +
            e.id +
            "　" +
            fmt(e.at).slice(11, 19) +
            "　" +
            kinds[e.kind] +
            "<small>" +
            esc(source(e)) +
            "</small></button>",
        )
        .join("");
    $("#trace").onclick = () => narrow(n.label, n.ids, "timeline");
    document
      .querySelectorAll(".link")
      .forEach((b) => (b.onclick = () => jump(+b.dataset.id)));
  }
  const first =
    g.nodes.find((n) => n.id === focus) ||
    g.nodes.find((n) => n.type === "path") ||
    g.nodes[0];
  board($(".board"), g.nodes, g.edges, false, first.id, choose);
  choose(first);
}
async function readRun(id) {
  run = await api("run?id=" + id);
  nodes = structuredClone(run.graph);
  active = nodes.at(-1).id;
  dirty = false;
}
function workflow() {
  linking = null;
  body.innerHTML = `<div class="panel flex tools"><select id="history" aria-label="歷史執行"><option value="">${dirty ? "尚未執行" : "歷史紀錄"}</option>${data.runs.map((r) => opt(r.id, "#" + r.id + " · " + fmt(r.created), null)).join("")}</select>
    <button id="template">載入範例</button><button id="importFlow">載入流程</button><input id="flowFile" type="file" accept=".json" hidden><button id="exportFlow">匯出流程</button><select id="op" aria-label="新增節點類型">${options(ops, "user")}</select><button id="append">＋ 加入節點</button>
    <button class="primary" id="execute">▶ 執行流程</button></div>
    <p id="runState"></p><div class="split"><div class="board"></div><div class="panel" id="info"></div></div>
    <p>拖曳節點移動位置，點選節點編輯輸入連線。新增節點預設串接目前節點。執行成功才會保存流程與各步結果。</p>`;
  $("#runState").textContent = run
    ? "執行 #" +
      run.id +
      "　·　" +
      run.sources.length +
      " 份來源" +
      (run.sources.length !== data.sources.length
        ? "　案件已有新來源，請重新執行以納入。"
        : "")
    : "草稿　·　執行後可從任一步驟開啟時間軸與圖譜。";
  $("#history").onchange = async (e) => {
    if (e.target.value) {
      await readRun(e.target.value);
      workflow();
    }
  };
  $("#exportFlow").onclick = () =>
    download(
      "tracecase-flow.json",
      JSON.stringify({ version: 1, nodes }, null, 2),
      "application/json",
    );
  $("#importFlow").onclick = () => $("#flowFile").click();
  $("#flowFile").onchange = async (e) => {
    const file = e.target.files[0];
    if (!file) return;
    const before = cid;
    e.target.value = "";
    if (file.size > 65536) throw Error("流程檔案上限 64 KiB");
    const config = JSON.parse(await file.text());
    if (
      config?.version !== 1 ||
      !Array.isArray(config.nodes) ||
      !config.nodes.length ||
      config.nodes.length > 20
    )
      throw Error("不支援的流程格式");
    const keys = new Set();
    const next = config.nodes.map((item) => {
      const { id, op, value, x, y, parents } = item;
      if (
        !Number.isInteger(id) ||
        id < 1 ||
        id > 99999 ||
        keys.has(id) ||
        typeof op !== "string" ||
        !Object.hasOwn(ops, op) ||
        typeof value !== "string" ||
        value.length > 512 ||
        !Array.isArray(parents) ||
        parents.length > 20 ||
        !parents.every(Number.isInteger) ||
        ![x, y].every((v) => Number.isInteger(v) && v >= 0 && v <= 5000)
      )
        throw Error("節點格式錯誤");
      keys.add(id);
      return { id, op, value, x, y, parents };
    });
    if (next.some((n) => n.parents.some((p) => !keys.has(p))))
      throw Error("流程包含不存在的節點");
    if (before !== cid || tab !== "flow") return;
    nodes = next;
    active = nodes.at(-1).id;
    changed();
  };
  $("#template").onclick = () => {
    nodes = structuredClone(data.template);
    active = 5;
    changed();
  };
  $("#append").onclick = () => {
    if (nodes.length >= 20) return message("最多 20 個節點");
    const op = $("#op").value,
      id = Math.max(0, ...nodes.map((n) => n.id)) + 1;
    const parent = nodes.find((n) => n.id === active);
    nodes.push({
      id,
      op,
      value: op === "context" ? "120" : op === "kind" ? "modify" : "",
      parents: op === "source" || !parent ? [] : [active],
      x: Math.min(4800, (parent?.x ?? 0) + 220),
      y: Math.min(4800, (parent?.y ?? 0) + 40),
    });
    active = id;
    changed();
  };
  $("#execute").onclick = async () => {
    const result = await api("run", { graph: nodes });
    data = await api("case");
    await readRun(result.id);
    workflow();
    message("已保存執行 #" + result.id);
  };
  const edges = nodes.flatMap((n) =>
    n.parents.map((p) => ({ from: p, to: n.id })),
  );
  const visual = nodes.map((n) => ({ ...n, count: run?.result[n.id]?.length }));
  board(
    $(".board"),
    visual,
    edges,
    true,
    active,
    (n) => {
      if (linking !== null) {
        const dest = nodes.find((o) => o.id === n.id);
        const from = linking;
        linking = null;
        if (dest.id === from || dest.op === "source") {
          edit(n.id);
          return message("連線已取消。請選擇另一個非來源節點。");
        }
        dest.parents = ["union", "intersect"].includes(dest.op)
          ? [...new Set([...dest.parents, from])]
          : [from];
        active = dest.id;
        changed();
      } else edit(n.id);
    },
    (n) => {
      const original = nodes.find((item) => item.id === n.id);
      original.x = n.x;
      original.y = n.y;
      dirty = true;
      $("#runState").textContent = "位置已變更，重新執行可保存配置。";
    },
  );
  edit(active);
}
function changed() {
  run = null;
  dirty = true;
  message();
  workflow();
}
function edit(id) {
  active = id;
  const n = nodes.find((n) => n.id === id),
    result = run?.result[id];
  if (!n) {
    $("#info").textContent = "請新增全部事件節點";
    return;
  }
  const multi = ["union", "intersect"].includes(n.op);
  const input =
    n.op === "kind"
      ? '<select id="value">' + options(kinds, n.value) + "</select>"
      : '<input id="value" value="' +
        esc(n.value) +
        '" placeholder="' +
        (n.op === "context" ? "秒數" : "輸入比對文字") +
        '">';
  $("#info").innerHTML =
    "<h2>#" +
    id +
    "　" +
    ops[n.op] +
    "</h2>" +
    (n.op === "source"
      ? ""
      : (multi
          ? ""
          : "<label>條件" +
            (n.op === "context" ? "（前後秒數）" : "") +
            input +
            "</label>") +
        "<h3>輸入連線 · " +
        (multi ? "至少兩個" : "單選") +
        '</h3><div id="inputs">' +
        nodes
          .filter((o) => o.id !== id)
          .map(
            (o) =>
              '<label><input name="parent" type="' +
              (multi ? "checkbox" : "radio") +
              '" value="' +
              o.id +
              '" ' +
              (n.parents.includes(o.id) ? "checked" : "") +
              "> #" +
              o.id +
              "　" +
              ops[o.op] +
              "</label>",
          )
          .join("") +
        "</div>") +
    '<div class="flex"><button id="wire">從此節點連線</button><button id="remove">移除節點</button></div><div id="result"></div>';
  function invalidate() {
    dirty = true;
    run = null;
    $("#result").replaceChildren();
    $("#runState").textContent = "條件已修改，請重新執行。";
    document
      .querySelectorAll(".node small")
      .forEach((el) => (el.textContent = "—"));
  }
  if ($("#value")) {
    $("#value").oninput = (e) => {
      n.value = e.target.value;
      invalidate();
    };
    $("#value").onchange = () => {
      const label = $('.node[data-id="' + id + '"] span');
      label.textContent = "#" + id + " " + (kinds[n.value] || n.value);
    };
  }
  document.querySelectorAll("[name=parent]").forEach(
    (el) =>
      (el.onchange = () => {
        n.parents = [...document.querySelectorAll("[name=parent]:checked")].map(
          (b) => Number(b.value),
        );
        changed();
      }),
  );
  $("#wire").onclick = () => {
    linking = linking === null ? id : null;
    message(
      linking === null
        ? ""
        : "已選 #" +
            id +
            "，請點選目標節點。單一輸入會替換原連線，再按一次可取消。",
    );
  };
  $("#remove").disabled = nodes.length === 1;
  $("#remove").onclick = () => {
    nodes = nodes.filter((o) => o.id !== id);
    nodes.forEach((o) => (o.parents = o.parents.filter((p) => p !== id)));
    active = nodes[0].id;
    changed();
  };
  if (result) {
    $("#result").innerHTML =
      "<h3>輸出 " +
      result.length +
      ' 筆事件</h3><div class="flex"><button id="open" class="primary">時間軸</button><button id="draw">關聯圖</button></div>';
    const label = "執行 #" + run.id + " / 節點 #" + id;
    $("#open").onclick = () => narrow(label, result, "timeline");
    $("#draw").onclick = () => narrow(label, result, "map");
  }
}
function sources() {
  body.innerHTML =
    '<div class="panel"><div class="flex"><h2>來源檔案</h2><button id="verify">重新核對 SHA-256</button></div><p>每個檔案最多 5 MiB、5,000 筆，每案最多 10,000 筆。原始內容保存在本機 SQLite。</p>' +
    data.sources
      .map(
        (
          s,
        ) => `<article class="source"><div class="flex"><b>${esc(s.name)}</b><span>${s.count} 筆　·　略過 ${s.skipped} 筆　·　${s.bytes} bytes</span>
    <button data-id="${s.id}">查看事件</button></div><code>${s.digest}</code><small>匯入 ${fmt(s.created)} UTC　${verified ? (verified.find((r) => r.id === s.id)?.ok ? "✓ 雜湊相符" : "⚠ 雜湊異常") : ""}</small></article>`,
      )
      .join("") +
    '</div><div class="panel"><h2>匯入格式</h2><p>Windows 安全性稽核 XML 支援 4624、4688、4663。請使用匯出 XML，其他事件會統計為略過。CSV 與 JSONL 使用下列欄位。</p><code>at,host,user,kind,process,path,pid</code><p>時間須含時區。事件類型支援 ' +
    Object.keys(kinds).join("、") +
    '。</p><button id="sample">下載 CSV 範例</button></div>';
  $("#verify").onclick = async () => {
    verified = await api("verify");
    sources();
  };
  $("#sample").onclick = () =>
    download(
      "example.csv",
      "at,host,user,kind,process,path,pid\n2026-12-01T09:00:00+08:00,FIN-09,Chen,modify,Editor,Payroll.xlsx,21\n",
      "text/csv",
    );
  document.querySelectorAll(".source button").forEach(
    (b) =>
      (b.onclick = () =>
        narrow(
          "來源 #" + b.dataset.id,
          data.events.filter((e) => e.sid === +b.dataset.id).map((e) => e.id),
          "timeline",
        )),
  );
}
function notebook() {
  body.innerHTML =
    '<div class="panel"><h2>事件註記　' +
    data.notes.length +
    "</h2><p>從時間軸點選事件並新增筆記，原始事件不會變更。</p>" +
    data.notes
      .map(
        (n) =>
          '<button class="link" data-id="' +
          n.eid +
          '"><small>' +
          fmt(n.created) +
          "　·　#" +
          n.eid +
          "　" +
          esc(source(ids.get(n.eid))) +
          '</small><p class="note">' +
          esc(n.note) +
          "</p></button>",
      )
      .join("") +
    "</div>";
  document
    .querySelectorAll(".link")
    .forEach((b) => (b.onclick = () => jump(+b.dataset.id)));
}
function download(name, text, mime) {
  const link = document.createElement("a");
  link.href = URL.createObjectURL(
    new Blob([text], { type: mime + ";charset=utf-8" }),
  );
  link.download = name;
  link.click();
  setTimeout(() => URL.revokeObjectURL(link.href), 1000);
}
async function report() {
  const reportCase = cid;
  const checks = await api("verify");
  if (cid !== reportCase) return;
  const filtered = ["timeline", "map"].includes(tab);
  const list =
    tab === "timeline" ? matchesTimeline() : filtered ? events() : data.events;
  const scopeText = [
    filtered && scope ? scope.label : "全案",
    ...(tab === "timeline"
      ? [keyword, kinds[kind], onlyNotes ? "有筆記" : ""]
      : []),
  ]
    .filter(Boolean)
    .join(" · ");
  const html = `<!doctype html><html lang="zh-Hant"><meta charset="utf-8"><title>TraceCase 案件 #${cid}</title>
  <style>body{font:14px/1.6 system-ui;color:#192f43;max-width:1150px;margin:3em auto;overflow-wrap:anywhere}table{border-collapse:collapse;width:100%}td,th{border:1px solid #ccc;padding:7px;text-align:left}tr{break-inside:avoid}p{white-space:pre-wrap}</style>
  <h1>TC-${cid}　${esc(data.case.title)}</h1><p>匯出時間 ${new Date().toISOString()}　·　時間均為 UTC</p>
  <h2>來源與完整性</h2>${data.sources.map((s) => "<p>" + esc(s.name) + "　" + s.count + " 筆，略過 " + s.skipped + " 筆　匯入 " + fmt(s.created) + "　" + (checks.find((c) => c.id === s.id)?.ok ? "相符" : "待查") + "<br>SHA-256 " + s.digest + "</p>").join("")}
  <h2>調查筆記（全案）</h2>${data.notes.map((n) => "<p>#" + n.eid + "　" + esc(source(ids.get(n.eid))) + "　" + fmt(n.created) + "<br>" + esc(n.note) + "</p>").join("") || "尚未註記"}
  <h2>已保存的流程${run ? " #" + run.id : ""}</h2>${run ? "<p>" + fmt(run.created) + "　" + run.sources.length + " 份來源</p>" + run.graph.map((n) => "<p>#" + n.id + " " + ops[n.op] + " " + esc(n.value) + "　輸入 " + n.parents.join(",") + "　輸出 " + run.result[n.id].length + " 筆</p>").join("") : "無"}
  <h2>時間軸　${esc(scopeText)}　·　${list.length} 筆</h2><table><tr><th>事件 / UTC</th><th>類型</th><th>主機 / 帳號</th><th>程序 / 物件</th><th>來源</th></tr>
  ${list.map((e) => `<tr><td>#${e.id}　${fmt(e.at)}</td><td>${kinds[e.kind]} ${esc(e.code)}</td><td>${esc(e.host)}<br>${esc(e.user)}</td><td>${esc(e.process)} ${esc(e.pid)}<br>${esc(e.path)}</td><td>${esc(source(e))} ${esc(e.record)} ${e.bytes ? esc(e.bytes) + " B" : ""} ${esc(e.reason)}</td></tr>`).join("")}</table>
  <p>帳號紀錄無法單獨證實實際操作者。時間接近與欄位共現不證明因果。雜湊只核對保存內容與匯入時的一致性。</p></html>`;
  download("TC-" + cid + ".html", html, "text/html");
}
for (const [key, title] of Object.entries(tabs)) {
  const button = document.createElement("button");
  button.textContent = title;
  button.value = key;
  button.onclick = () => show(key);
  $("nav").append(button);
}
$("#cases").onchange = (e) => load(+e.target.value);
$("#create").onclick = () => $("dialog").showModal();
$("#cancel").onclick = () => $("dialog").close();
$("#new").onsubmit = async (e) => {
  e.preventDefault();
  const result = await api("cases", {
    title: new FormData(e.target).get("title"),
  });
  $("dialog").close();
  $("#new").reset();
  await load(result.id);
};
$("#report").title = "匯出目前事件範圍及全案註記、來源與已選流程";
$("#report").onclick = report;
$("#add").onclick = () => $("#file").click();
$("#file").onchange = async (e) => {
  const file = e.target.files[0];
  if (!file) return;
  e.target.value = "";
  if (!file.size || file.size > 5 * 1024 ** 2)
    return message("請選擇非空且不超過 5 MiB 的檔案");
  const importedCase = cid;
  const result = await api(
    "import?name=" + encodeURIComponent(file.name),
    file,
  );
  if (cid !== importedCase) return;
  await load(cid);
  show("sources");
  message("已匯入 " + result.count + " 筆，略過 " + result.skipped + " 筆。");
};
load();
