import { esc } from "./canvas.mjs";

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
export async function studio(box, api, own) {
  const saved = await api("flows");
  if (!box.isConnected) return;
  const files = own.filter(
    (d) => !d.locked && /\.(txt|csv)$/i.test(d.name) && d.size <= 262144,
  );
  box.innerHTML = `<div class="line studio-title"><h2>Langflow 流程畫布</h2>
  <select id="templates" aria-label="載入已儲存的流程"><option value="">＋ 新建流程</option>${saved.map((f) => `<option value="${f.id}">#${f.id}　${esc(f.spec.name)}</option>`).join("")}</select></div>
  <form id="design">
    <div class="studio">
      <aside><h3>處理模組</h3><p>拖入畫布或點選新增</p>
        <div class="palette">${Object.entries(modules)
          .map(
            ([op, [icon, name, hint]]) =>
              `<button type="button" draggable="true" data-add="${op}" title="${hint}"><b>${icon}</b>${name}<span>＋</span></button>`,
          )
          .join("")}</div>
        <small>由上而下執行，最多 8 步。流程會儲存參數，請勿輸入機密。</small>
      </aside>
      <section id="pipeline">
        <div class="flow-card source"><strong>01　文件版本與敏感分流</strong>
          <div class="line"><label>分級 ≥ <select name="level">${["L1", "L2", "L3", "L4", "L5"].map((l) => `<option>${l}</option>`).join("")}</select></label>
          <label>符合 <select name="match">${choices}</select></label>
          <label>其餘 <select name="otherwise">${choices}</select></label></div>
        </div>
        <div id="flowSteps"></div>
        <div class="flow-card output"><strong>最後一步　重新檢測與發布</strong>
        <small>核對原版與執行結果，通過後才建立新版。原有分享和未使用的核准隨升版失效。</small></div>
      </section>
    </div>
    <div class="line save-bar"><input required name="name" aria-label="流程名稱" maxlength="60" placeholder="流程名稱，例如差旅規章更新"><span id="dirty"></span><button class="primary">儲存為新流程</button></div>
  </form>
  <form id="runFlow"><h3>執行流程</h3>
  <p>${files.length ? "選擇自己的 TXT 或 CSV。試算只比較變更，實際發布仍須通過安全檢測。" : "請先上傳或解鎖自己的 TXT 或 CSV 文件，大小上限為 256 KiB。"}</p>
  <div class="line"><select required name="doc" aria-label="執行文件">${files.map((d) => `<option value="${d.id}">#${d.id}　${esc(d.name)}　v${d.version}</option>`).join("")}</select>
  <label>預定時間 <input type="datetime-local" name="when"></label>
  <button type="button" id="simulate">試算</button><button class="primary">立即執行</button></div>
  <p id="flowState" role="status"></p></form>`;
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
  function status() {
    $("#dirty").textContent = modified ? "尚未儲存" : `已載入 #${picker.value}`;
    for (const b of run.querySelectorAll("button"))
      b.disabled = busy || modified || !files.length;
    form.querySelector("button.primary").disabled = busy || !steps.length;
    picker.disabled = busy;
  }
  function dirty() {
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
      name: "",
      level: "L3",
      match: "review",
      otherwise: "run",
    };
    for (const k of ["name", "level", "match", "otherwise"])
      form.elements[k].value = values[k];
    steps = spec?.steps?.map((s) => ({ ...s })) || [
      { op: "replace", find: spec?.find ?? "", value: spec?.replacement ?? "" },
    ];
    modified = !spec;
    state.textContent = "";
    draw();
  }
  picker.onchange = load;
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
  form.onsubmit = (e) => {
    e.preventDefault();
    const spec = { steps: structuredClone(steps) };
    for (const k of ["name", "level", "match", "otherwise"])
      spec[k] = form.elements[k].value;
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
    run.querySelector(".primary").textContent = run.elements.when.value
      ? "建立排程"
      : "立即執行";
    state.textContent = "";
  };
  function execute(preview) {
    if (modified || !files.length) return;
    const doc = files.find((d) => d.id === +run.elements.doc.value);
    const route = `flows/${picker.value}/${doc.id}/${doc.version}`;
    const when = run.elements.when.value;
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
          due: when ? Math.floor(new Date(when).getTime() / 1000) : null,
        });
        state.textContent = `任務 #${result.id}　${result.state === "review" ? "待主管覆核" : "已加入排程"}，請在「Langflow 編輯排程」查看進度。`;
      }
    });
  }
  $("#simulate").onclick = () => execute(true);
  run.onsubmit = (e) => {
    e.preventDefault();
    execute(false);
  };
}
