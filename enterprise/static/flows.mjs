import { esc } from "./canvas.mjs";

const stages = {
  review: "待主管覆核",
  queued: "待執行",
  running: "執行中",
  completed: "已發布",
  failed: "失敗",
  cancelled: "已取消",
};
const modules = {
  replace: ["Aa", "文字替換", "逐字比對並替換所有符合處"],
  trim: ["↔", "去除首尾空白", "清除整份文件兩端的空白與換行"],
  append: ["＋", "追加一行", "在文件末尾加上註記"],
  uppercase: ["AB", "轉成大寫", "轉換全文的大小寫字母"],
  lowercase: ["ab", "轉成小寫", "轉換全文的大小寫字母"],
};
const routes = { review: "主管覆核", run: "直接執行", deny: "停止處理" };
const choices = Object.entries(routes)
  .map(([v, t]) => `<option value="${v}">${t}</option>`)
  .join("");
export function summary(steps) {
  return steps
    .map(
      (s, i) =>
        `${i + 1}. ${modules[s.op][1]}${s.op === "replace" ? `「${s.find}」→「${s.value}」` : s.op === "append" ? `「${s.value}」` : ""}`,
    )
    .join("　");
}
function toGraph(spec) {
  const nodes = [],
    edges = [];
  function add(kind, arg = "", value = "") {
    const id = "n" + (nodes.length + 1);
    nodes.push({ id, kind, arg, value, x: 0, y: 0 });
    return id;
  }
  const start = add("manual"),
    level = add("level", spec.level);
  edges.push({ source: start, target: level, port: "next" });
  for (const [branch, route] of [
    ["yes", spec.match],
    ["no", spec.otherwise],
  ]) {
    let source = level,
      port = branch;
    const link = (...fields) => {
      const target = add(...fields);
      edges.push({ source, port, target });
      source = target;
      port = "next";
    };
    if (route === "deny") {
      link("stop");
      continue;
    }
    if (route === "review") link("manager");
    for (const step of spec.steps) {
      if (step.op === "replace") link(step.op, step.find, step.value);
      else if (step.op === "append") {
        if (step.value.length > 100)
          throw Error("進階畫布的追加文字最多 100 字，請縮短或拆成兩步。");
        link(step.op, step.value);
      } else link(step.op);
    }
    link("publish");
  }
  return { name: spec.name, nodes, edges };
}
export async function studio(box, api, own, selection, convert) {
  const saved = await api("flows");
  if (!box.isConnected) return;
  const files = own.filter(
    (d) => !d.locked && /\.(txt|csv)$/i.test(d.name) && d.size <= 262144,
  );
  box.innerHTML = `<form id="design">
    <div class="bar">
      <select id="templates" aria-label="載入已儲存的流程"><option value="">＋ 新建範本</option>${saved.map((f) => `<option value="${f.id}">#${f.id}　${esc(f.spec.name)}</option>`).join("")}</select>
      <input required name="name" aria-label="流程名稱" maxlength="60" placeholder="流程名稱">
      <span id="dirty"></span>
      <button type="button" id="convert">轉到進階畫布 ↗</button><button class="primary">儲存範本</button>
    </div>
    <div class="studio">
      <aside class="shelf"><h3>處理步驟</h3><p>點選加入，或拖到步驟之間。</p>
        <div class="palette">${Object.entries(modules)
          .map(
            ([op, [icon, name, hint]]) =>
              `<button type="button" draggable="true" data-add="${op}" title="${hint}"><b>${icon}</b>${name}<span>＋</span></button>`,
          )
          .join("")}</div>
        <small>最多 8 步。參數會隨範本儲存，請勿填入機密資料。</small>
      </aside>
      <section id="pipeline" aria-label="編輯步驟">
        <details class="flow-card source"><summary><strong>01　文件分級</strong><span id="routing"></span></summary>
          <div class="line"><label>分級 ≥ <select name="level">${["L1", "L2", "L3", "L4", "L5"].map((l) => `<option>${l}</option>`).join("")}</select></label>
          <label>符合 <select name="match">${choices}</select></label>
          <label>其餘 <select name="otherwise">${choices}</select></label></div>
        </details>
        <div id="flowSteps"></div>
        <div class="flow-card output"><strong>重新檢測與發布</strong>
        <small>檢測通過後建立新版。舊版分享與下載核准隨即失效。</small></div>
      </section>
    </div>
  </form>
  <form class="inspector" id="runFlow"><h3>套用至文件</h3>
  <p>${files.length ? "試算會列出變更，不會修改原檔。" : "請先上傳或解鎖自己的 TXT 或 CSV 文件，大小上限為 256 KiB。"}</p>
  <label>文件版本<select required name="doc" aria-label="執行文件">${files.map((d) => `<option value="${d.id}" ${d.id === selection ? "selected" : ""}>${esc(d.name)}　v${d.version}</option>`).join("")}</select></label>
  <label>預定時間（選填）<input type="datetime-local" name="when"></label>
  <div id="frequency">
    <label>重複<select name="repeat"><option value="once">不重複</option><option value="daily">每日</option><option value="weekly">每週</option></select></label>
    <label id="total" hidden>總次數<input name="runs" type="number" required value="2" min="2" max="52"></label>
    <p id="dateHint" hidden>替換文字請加上 {{date}}。系統依台北日期更新唯一的替換位置，每一版都重新判定簽核。</p>
  </div>
  <div class="line"><button type="button" id="simulate">試算</button><button class="primary">立即執行</button></div>
  <p id="flowState" role="status"></p>
  <details id="tasks"><summary>我的排程</summary><div id="jobs"></div></details></form>`;
  const $ = (s) => box.querySelector(s),
    form = $("#design"),
    run = $("#runFlow"),
    area = $("#flowSteps"),
    picker = $("#templates"),
    state = $("#flowState");
  let steps = [],
    drag = null,
    modified = true,
    busy = false;
  const tasks = $("#tasks");
  async function loadJobs() {
    const jobs = await api("edits");
    if (!tasks.isConnected || !tasks.open) return;

    $("#jobs").innerHTML =
      jobs
        .map(
          (j) =>
            `<div class="event"><b>#${j.id}　DOC-${j.doc} v${j.version}　·　${stages[j.state]}</b> ${j.remaining > 1 ? (j.repeat === "daily" ? "每日" : "每週") + " · 剩 " + j.remaining + " 次" : ""}　${j.state === "cancelled" ? "" : esc(j.result)} ${["queued", "review"].includes(j.state) ? `<button type="button" data-cancel="${j.id}">取消</button>` : ""}<small>預定 ${new Date(j.due * 1000).toLocaleString("zh-TW")}${j.finished ? "　結束 " + new Date(j.finished * 1000).toLocaleString("zh-TW") : ""}</small></div>`,
        )
        .join("") || "<p>尚無排程。選擇自己的 TXT 或 CSV 建立編輯任務。</p>";
    $("#jobs")
      .querySelectorAll("button")
      .forEach(
        (b) =>
          (b.onclick = async () => {
            await api("edits/" + b.dataset.cancel + "/cancel", {});
            await loadJobs();
          }),
      );

    if (jobs.some((j) => ["queued", "running"].includes(j.state))) {
      clearTimeout(timer);
      timer = setTimeout(() => {
        if (tasks.isConnected && tasks.open) loadJobs().catch(report);
      }, 3000);
    }
  }
  let timer;
  function report(e) {
    state.textContent = e.message;
  }
  function watch() {
    clearTimeout(timer);
    if (tasks.open && tasks.isConnected) loadJobs().catch(report);
  }
  tasks.ontoggle = watch;
  function updateFrequency() {
    const single = steps.length === 1 && steps[0].op === "replace";
    $("#frequency").hidden = !single;
    if (!single) run.elements.repeat.value = "once";
    const once = run.elements.repeat.value === "once";
    $("#total").hidden = $("#dateHint").hidden = once;
    run.elements.runs.disabled = once;
    run.querySelector(".primary").textContent =
      run.elements.when.value || !once ? "建立排程" : "立即執行";
  }
  function status() {
    updateFrequency();
    const fields = form.elements;
    $("#routing").textContent =
      fields.level.value +
      " 以上" +
      routes[fields.match.value] +
      "，其餘" +
      routes[fields.otherwise.value];
    $("#dirty").textContent = modified
      ? "儲存後即可試算"
      : `已儲存 #${picker.value}`;
    $("#convert").disabled = busy || !steps.length;
    form.querySelector("button.primary").textContent = picker.value
      ? "另存範本"
      : "儲存範本";
    for (const b of run.querySelectorAll("#simulate,.primary"))
      b.disabled = busy || modified || !files.length;
    form.querySelector("button.primary").disabled =
      busy || !steps.length || !modified;
    picker.disabled = busy;
  }
  function dirty() {
    box.dataset.dirty = "yes";
    modified = true;
    state.textContent = "";
    status();
  }
  const gap = (i) =>
    `<div class="flow-gap" data-drop="${i}">${steps.length ? "↓" : "拖入第一個模組"}</div>`;
  function draw() {
    area.innerHTML =
      steps
        .map(
          (s, i) =>
            gap(i) +
            `<div class="flow-card step" data-index="${i}">
      <div class="line"><button type="button" class="grip" draggable="true" data-move="${i}" title="拖曳調整順序">⠿</button>
      <strong>${String(i + 2).padStart(2, "0")}　${modules[s.op][1]}</strong>
      <div class="step-actions"><button type="button" data-shift="-1" aria-label="上移" ${i === 0 ? "disabled" : ""}>↑</button><button type="button" data-shift="1" aria-label="下移" ${i === steps.length - 1 ? "disabled" : ""}>↓</button><button type="button" data-remove aria-label="移除模組">×</button></div></div>
      ${s.op === "replace" ? `<div class="line"><input name="find" required maxlength="100" placeholder="尋找文字" value="${esc(s.find)}"><span>→</span><input name="replacement" maxlength="200" placeholder="替換成，留空為刪除" value="${esc(s.value)}"></div>` : s.op === "append" ? `<input name="value" required maxlength="200" placeholder="輸入追加的文字" value="${esc(s.value)}">` : `<small>${modules[s.op][2]}</small>`}
    </div>`,
        )
        .join("") + gap(steps.length);
    status();
  }
  function insert(item, to) {
    if (item.op && steps.length >= 8) {
      state.textContent = "每個流程最多 8 個模組。";
      return;
    }
    const entry = item.op ? { op: item.op } : steps.splice(item.from, 1)[0];
    steps.splice(to - (item.from < to ? 1 : 0), 0, entry);
    dirty();
    draw();
  }
  form.oninput = (e) => {
    if (e.target === picker) return;
    const row = e.target.closest(".step");
    if (row)
      steps[+row.dataset.index][e.target.name === "find" ? "find" : "value"] =
        e.target.value;
    dirty();
  };
  form.onclick = (e) => {
    const button = e.target.closest("button");
    if (!button) return;
    if (button.dataset.add)
      return insert({ op: button.dataset.add }, steps.length);
    const row = button.closest(".step");
    if (!row) return;
    const i = +row.dataset.index;
    if (button.hasAttribute("data-remove")) steps.splice(i, 1);
    else if (button.dataset.shift)
      steps.splice(i + Number(button.dataset.shift), 0, steps.splice(i, 1)[0]);
    else return;
    dirty();
    draw();
  };
  form.ondragstart = (e) => {
    const btn = e.target.closest("[draggable=true]");
    if (!btn) return;
    drag = btn.dataset.add
      ? { op: btn.dataset.add }
      : { from: +btn.dataset.move };
    e.dataTransfer.setData("text/plain", "tracecase-step");
    e.dataTransfer.effectAllowed = drag.op ? "copy" : "move";
    area.classList.add("dragging");
  };
  function clearDrag() {
    drag = null;
    area.classList.remove("dragging");
    area.querySelector(".target")?.classList.remove("target");
  }
  form.ondragend = clearDrag;
  function target(e) {
    const row = e.target.closest(".step");
    if (row)
      return (
        +row.dataset.index +
        Number(
          e.clientY > row.getBoundingClientRect().top + row.offsetHeight / 2,
        )
      );
    return +(e.target.closest("[data-drop]")?.dataset.drop ?? steps.length);
  }
  area.ondragover = (e) => {
    if (!drag) return;
    e.preventDefault();
    e.dataTransfer.dropEffect = drag.op ? "copy" : "move";
    area.querySelector(".target")?.classList.remove("target");
    area.querySelector(`[data-drop="${target(e)}"]`).classList.add("target");
  };
  area.ondrop = (e) => {
    e.preventDefault();
    if (drag) insert(drag, target(e));
    clearDrag();
  };
  function load() {
    const spec = saved.find((f) => f.id === +picker.value)?.spec;
    const values = spec || {
      name: "文字替換",
      level: "L3",
      match: "review",
      otherwise: "run",
    };
    for (const k of ["name", "level", "match", "otherwise"])
      form.elements[k].value = values[k];
    steps = spec?.steps?.map((s) => ({ ...s })) || [
      { op: "replace", find: spec?.find ?? "", value: spec?.replacement ?? "" },
    ];
    delete box.dataset.dirty;
    modified = !spec;
    picker.dataset.previous = picker.value;
    state.textContent = "";
    draw();
  }
  picker.onchange = () => {
    if (box.dataset.dirty && !confirm("捨棄目前的修改並切換範本？")) {
      picker.value = picker.dataset.previous;
      return;
    }
    run.elements.repeat.value = "once";
    load();
  };
  if (saved.length) picker.value = saved[0].id;
  load();
  async function action(task) {
    if (busy) return;
    busy = true;
    status();
    const controls = [...box.querySelectorAll("input,select,button")].filter(
      (c) => !c.disabled,
    );
    controls.forEach((c) => (c.disabled = true));
    try {
      await task();
    } catch (e) {
      state.textContent = e.message;
    } finally {
      controls.forEach((c) => (c.disabled = false));
      busy = false;
      status();
    }
  }
  function specification() {
    const spec = { steps: structuredClone(steps) };
    for (const k of ["name", "level", "match", "otherwise"])
      spec[k] = form.elements[k].value;
    return spec;
  }
  $("#convert").onclick = () => {
    if (!form.reportValidity()) return;
    if (run.elements.repeat.value !== "once" || run.elements.when.value) {
      if (
        !confirm(
          "轉換只帶入文件、編輯步驟和分級。預定時間與週期不會複製，確定繼續？",
        )
      )
        return;
    }
    action(async () => {
      const doc = Number(run.elements.doc.value);
      await convert(toGraph(specification()), doc);
    });
  };
  form.onsubmit = (e) => {
    e.preventDefault();
    const spec = specification();
    action(async () => {
      const { id } = await api("flows", spec);
      saved.unshift({ id, spec });
      picker.add(new Option("#" + id + "　" + spec.name, id), 1);
      picker.value = id;
      load();
      state.textContent = "已儲存流程 #" + id;
    });
  };
  run.oninput = () => {
    updateFrequency();
    state.textContent = "";
  };
  function execute(preview) {
    if (modified || !files.length) return;
    const doc = files.find((d) => d.id === +run.elements.doc.value);
    const route = `flows/${picker.value}/${doc.id}/${doc.version}`;
    const when = run.elements.when.value;
    const repeat = run.elements.repeat.value;
    const runs = repeat === "once" ? 1 : Number(run.elements.runs.value);
    action(async () => {
      state.textContent = "處理中…";
      if (preview) {
        const result = await api(route + "/preview", {});
        state.textContent = [
          routes[result.route],
          ...result.changes.map(
            (c, i) =>
              `${i + 1}. ${modules[c.op][1]}（${c.changed ? "變更" : "不變"}）`,
          ),
          result.size + " B",
        ].join("　→　");
      } else {
        const result = await api(route, {
          repeat,
          runs,
          due: when ? Math.floor(new Date(when).getTime() / 1000) : null,
        });
        state.textContent = `任務 #${result.id}　${result.state === "review" ? "待主管覆核" : "已加入排程"}。`;
        if (tasks.open) watch();
        else tasks.open = true;
      }
    });
  }
  $("#simulate").onclick = () => execute(true);
  run.onsubmit = (e) => {
    e.preventDefault();
    execute(false);
  };
}
