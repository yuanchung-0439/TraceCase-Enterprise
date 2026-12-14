import { esc } from "./canvas.mjs";
const state = { approved: "已核准", pending: "待覆核", rejected: "已駁回" };
const split = (s) =>
  s
    .split(/[\n,，]/)
    .map((v) => v.trim())
    .filter(Boolean);
const text = (values) => values.map(esc).join("、") || "無";
function summary(spec) {
  return `<div class="rule-description">隔離 ≥ ${esc(spec.hold)}　分類門檻 ${spec.threshold}　10 分鐘交付 ${spec.burst} 次告警<br>機密詞　${text(spec.terms)}<br>限制下載單位　${text(spec.restricted_units)}<br>公開檔名前綴　${esc(spec.public_prefix) || "未設定"}</div>`;
}

export async function governance(
  box,
  { api, role, documents, message, refresh },
) {
  const data = await api("security/policies");
  if (!box.isConnected) return;
  const admin = role === "analyst";
  const services = data.services;
  const pending = data.history.find((r) => r.state === "pending");
  const options = documents.filter((d) => !d.held && !d.trashed);
  const engines = {
    presidio: "Presidio",
    zh: "中文分類器",
    deberta: "DeBERTa",
    prompt_guard: "Prompt Guard 2",
    judge: "Judge",
    clamd: "ClamAV",
  };
  box.innerHTML += `<div class="line"><b>生效版本 v${data.revision}</b><span>${services.production ? "企業模式" : "本機模式"}</span>${Object.entries(
    engines,
  )
    .map(
      ([k, v]) =>
        `<span class="guard-tag ${services[k] ? "" : "flag"}">${v} · ${services[k] ? (k === "clamd" ? "已配置" : "已載入") : services.offline && k !== "clamd" ? "連線異常" : "未配置"}</span>`,
    )
    .join("")}</div>
 ${summary(data.spec)}
 ${pending ? `<article class="guard-warning"><b>待覆核 #${pending.id} · ${esc(pending.author)}　基於 v${pending.base}</b>${summary(pending.spec)}${admin ? "" : '<button class="primary" data-vote="yes">核准生效</button> <button data-vote="no">駁回</button>'}</article>` : ""}
 <p>策略核准後會清除全庫內文索引，撤銷待審及未兌換的下載申請。既有文件須由分析師複檢，才能重新交付。</p>
 <div class="policy-grid">
 <form id="rules"><h3>${admin ? "編輯策略" : "生效策略"}</h3>
 <fieldset ${admin ? "" : "disabled"}>
 <label>機密詞，每行一詞<textarea rows="3" name="terms" placeholder="例　專案代號"></textarea></label>
 <label>禁止下載的單位代碼，以逗號分隔<input name="restricted_units"></label>
 <label>公開檔名前綴，只適用於未命中規則的文件<input maxlength="25" name="public_prefix"></label>
 <div class="line"><label>自動隔離<select name="hold"><option>L5</option><option>L4</option><option>L3</option></select></label>
 <label>注入門檻<input name="threshold" type="number" min=".5" max=".99" step=".01" required></label>
 <label>交付告警次數<input name="burst" type="number" min="2" max="50" required></label></div></fieldset>
 ${admin && !pending ? '<button class="primary">送交獨立覆核</button>' : ""}</form>
 <section><h3>文字防護試算</h3><small>依目前表單檢查合成文字。試算不會發布策略，也不會建立文件。</small>
 <form id="trial"><textarea rows="4" maxlength="500" required aria-label="合成樣本" placeholder="輸入合成樣本"></textarea><button>執行試算</button><output></output></form>
 ${admin ? `<h3>版本複檢</h3><form id="rescan" class="line"><select required aria-label="重新檢測文件"><option value="">選取未隔離文件</option>${options.map((d) => `<option value="${d.id}/${d.version}">DOC-${d.id} v${d.version} · ${esc(d.name)} · ${d.scan?.revision === data.revision ? "已檢測" : "待複檢"}</option>`).join("")}</select><button>重新檢測</button></form>` : ""}</section></div>
 <h3>單位下載例外</h3><small>主管核准後仍需獨立覆核。僅限原申請人、原版本與核准效期。</small>
 ${data.exceptions.map((r) => `<article class="fileline">#${r.ticket}　DOC-${r.doc} v${r.version}　${esc(r.unit)} · ${esc(r.owner)}　主管 ${esc(r.approver)}　${state[r.state]}　${new Date(r.expires * 1000).toLocaleTimeString()} 截止 ${!admin && r.state === "pending" ? `<button data-exception="${r.ticket}" value="yes">同意例外</button><button data-exception="${r.ticket}" value="no">駁回例外</button>` : ""}</article>`).join("") || "<p>目前沒有有效的例外申請。</p>"}
 <h3>異動歷程</h3>${data.history.map((r) => `<details class="guard-event"><summary>#${r.id}　${state[r.state]}　${esc(r.author)} → ${esc(r.reviewer || "待覆核")}　${esc(r.created.slice(0, 19))} UTC</summary>${summary(r.spec)}${admin && r.state === "approved" ? `<button data-load="${r.id}">將 v${r.id} 載入草稿</button>` : ""}</details>`).join("") || "尚無異動。"}
 ${admin ? '<button data-load="0">載入初始設定</button>' : ""}`;
  const form = box.querySelector("#rules");
  function load(spec) {
    for (const [key, value] of Object.entries(spec))
      form.elements[key].value = Array.isArray(value)
        ? value.join(key === "terms" ? "\n" : ",")
        : value;
  }
  load(data.spec);
  const spec = () => ({
    terms: split(form.elements.terms.value),
    restricted_units: split(form.elements.restricted_units.value),
    public_prefix: form.elements.public_prefix.value,
    threshold: +form.elements.threshold.value,
    burst: +form.elements.burst.value,
    hold: form.elements.hold.value,
  });
  async function save(path, body, warning) {
    if (!confirm(warning)) return;
    const result = await api(path, body);
    if (!box.isConnected) return;
    await refresh();
    document.querySelector('[data-section="governance"]')?.click();
    message(
      result.level
        ? `複檢完成 · ${result.level} · ${result.held ? "已隔離" : "可重新申請"}`
        : state[result.state],
    );
  }
  form.onsubmit = (e) => {
    e.preventDefault();
    if (admin)
      return save(
        "security/policies",
        { base: data.revision, spec: spec() },
        "確認將策略送交覆核？",
      );
  };
  for (const b of box.querySelectorAll("[data-exception]"))
    b.onclick = () =>
      save(
        "security/exceptions/" + b.dataset.exception + "/decision",
        { approve: b.value === "yes" },
        "確認提交此筆單次下載例外決定？",
      );
  for (const b of box.querySelectorAll("[data-vote]"))
    b.onclick = () =>
      save(
        "security/policies/" + pending.id + "/decision",
        { approve: b.dataset.vote === "yes" },
        b.dataset.vote === "yes"
          ? "確認核准？所有索引、待審及未兌換授權將失效。"
          : "確認駁回提案？",
      );
  for (const b of box.querySelectorAll("[data-load]"))
    b.onclick = () => {
      load(
        data.history.find((r) => r.id === +b.dataset.load)?.spec || {
          hold: "L5",
          threshold: 0.9,
          burst: 3,
          public_prefix: "",
          terms: [],
          restricted_units: [],
        },
      );
      form.scrollIntoView({ block: "center" });
    };
  if (admin)
    box.querySelector("#rescan").onsubmit = (e) => {
      e.preventDefault();
      return save(
        "security/rescan/" + e.target.querySelector("select").value,
        {},
        "複檢會清除該文件索引，命中隔離條件時將撤權。確認執行？",
      );
    };
  box.querySelector("#trial").onsubmit = async (e) => {
    e.preventDefault();
    if (!form.reportValidity()) return;
    const output = e.target.querySelector("output");
    output.textContent = "檢測中…";
    try {
      const r = await api("security/trial", {
        sample: e.target.querySelector("textarea").value,
        spec: spec(),
      });
      output.textContent = [
        { allow: "通過", sanitize: "遮罩", block: "拒絕" }[r.action],
        ...Object.keys(r.fields),
        ...Object.entries(r.classifier.scores || {}).map(
          ([k, v]) => k + " " + v.toFixed(3),
        ),
        r.classifier.reviewed ? "灰區覆核" : "",
      ]
        .filter(Boolean)
        .join(" · ");
    } catch (err) {
      output.textContent = "檢測未完成";
      throw err;
    }
  };
}

export async function evidence(box, { api, documents }) {
  box.innerHTML += `<form id="map-form" class="line"><select name="doc" aria-label="調查文件" required><option value="">選取調查文件</option>${documents.map((d) => `<option value="${d.id}">DOC-${d.id} · ${esc(d.name)}</option>`).join("")}</select><label>版本 <input type="number" min="1" name="version" value="1" required></label><button class="primary">載入關聯圖</button></form><section id="map-view"></section>`;
  const form = box.querySelector("#map-form"),
    view = box.querySelector("#map-view");
  form.elements.doc.onchange = () => {
    form.elements.version.value =
      documents.find((d) => d.id === +form.elements.doc.value)?.version || 1;
  };
  form.onsubmit = async (e) => {
    e.preventDefault();
    view.replaceChildren();
    const data = await api(
      "security/graph/" +
        form.elements.doc.value +
        "/" +
        form.elements.version.value,
    );
    const byId = new Map(data.nodes.map((n) => [n.id, n]));
    const out = (id) =>
      data.edges
        .filter((edge) => edge.source === id)
        .map((edge) => byId.get(edge.target));
    const events = data.nodes.filter((n) => n.kind === "event");
    view.innerHTML = `<p><b>${esc(byId.get(data.root).label)}　${esc(out(data.root).find((n) => n.kind === "level").label)}</b>　持有人 ${esc(out(data.root).find((n) => n.kind === "actor").label)}　${data.truncated ? "最近 200 筆" : events.length + " 筆事件"}</p><code>SHA-256　${esc(data.digest)}</code><div class="line"><label>關聯節點 <select><option value="">所有事件</option>${data.nodes
      .filter((n) => ["actor", "ticket", "alert", "hold"].includes(n.kind))
      .map((n) => `<option value="${esc(n.id)}">${esc(n.label)}</option>`)
      .join(
        "",
      )}</select></label><small>點選節點篩選事件，展開事件查看時間與交付量。</small></div><div class="link-map"></div>`;
    const filter = view.querySelector("select"),
      map = view.querySelector(".link-map");
    function render() {
      map.innerHTML =
        events
          .filter(
            (n) =>
              !filter.value || out(n.id).some((t) => t.id === filter.value),
          )
          .map(
            (n) =>
              `<div class="link-row"><b>${esc(byId.get(data.root).label)}</b><details><summary>${esc(n.label)}</summary><small>${esc(n.at.slice(0, 19))} UTC · ${n.bytes ?? "—"} B</small></details><div>${out(
                n.id,
              )
                .map(
                  (t) =>
                    `<button class="${t.kind}" data-node="${esc(t.id)}">${esc(t.label)}</button>`,
                )
                .join("")}</div></div>`,
          )
          .join("") || "沒有相符事件";
      for (const b of map.querySelectorAll("button"))
        b.onclick = () => {
          filter.value = b.dataset.node;
          render();
        };
    }
    filter.onchange = render;
    render();
  };
}
