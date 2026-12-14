import { esc } from "./canvas.mjs";

const stages = {
  trial: "策略試算",
  ingest: "入庫檢測",
  input: "輸入防護",
  retrieval: "檢索防護",
  output: "輸出核對",
  containment: "隔離處置",
  runtime: "執行限額",
  access: "存取判定",
  tool: "流程防護",
};
const actions = {
  allow: "通過",
  sanitize: "已清理",
  flag: "需關注",
  block: "已拒絕",
};
const rules = {
  sample: "合成樣本",
  av_offline: "防毒檢測不可用",
  malware: "未通過防毒檢查",
  classification: "敏感等級管制",
  instruction: "疑似提示指令",
  distribution: "異常交付",
  integrity: "完整性疑慮",
  content: "內容風險",
  held: "版本已隔離",
  verified: "已完成核對",
  false_positive: "規則誤判",
  secret: "疑似憑證",
  scan_failed: "無法檢測",
  scanned: "文件檢測完成",
  unsafe_input: "敏感或無效輸入",
  question: "正規化與敏感資料檢查",
  passage: "來源檢查與遮罩",
  unsafe_source: "來源禁止檢索",
  budget: "模型用量",
  denied: "身分或權限不符",
  edit: "編輯參數",
  unsafe_edit: "受限編輯內容",
  indexed: "已建立索引",
  removed: "已移除索引",
  fallback: "模型回應無效，改用規則",
  ollama: "模型引用已核對",
  extract: "規則摘錄",
  rules: "規則查找",
  model: "查找條件已核對",
  offline: "模型離線",
  rejected: "模型條件不符",
};
const text = (map, k) => esc(map[k] ?? k);
const stamp = (at) => esc(at.slice(0, 19).replace("T", " "));
const tag = (action) =>
  `<span class="guard-tag ${esc(action)}">${text(actions, action)}</span>`;
const ref = (r) => `DOC-${r.doc}　v${r.version}`;
function decisions(rows) {
  return (
    rows
      .map(
        (r) => `<details class="guard-event">
    <summary>${tag(r.action)} <b>${esc(r.actor)}</b> <code>${esc(r.route)}</code> <span>HTTP ${r.status}</span> <time>${stamp(r.at)}</time></summary>
    <div class="guard-trace"><small>請求編號　${esc(r.request_id)}　·　${esc(r.policy)}</small>
    <ol>${r.steps.map((s) => `<li><b>${text(stages, s.stage)}</b> ${tag(s.action)} ${text(rules, s.rule)} ${s.doc ? ref(s) : ""}</li>`).join("")}</ol></div>
    </details>`,
      )
      .join("") || "<p>沒有符合條件的判定。</p>"
  );
}
export async function securityPanel(
  box,
  { api, role, documents, refresh, message },
) {
  const analyst = role === "analyst";
  const report = await api("security");
  if (!box.isConnected) return;
  const docs = documents.filter((d) => !d.held && !d.trashed);
  const { pending, resolved, rpm, parallel, policy } = report;
  box.innerHTML += `<div class="guard-head"><div><small>隔離中</small><strong>${pending.length} 份</strong></div>
   <div><small>模型使用上限</small><strong>每人每分鐘 ${rpm} 次</strong></div>
   <div><small>模型並行上限</small><strong>${parallel} 筆</strong></div>
   <div><small>防護規則</small><strong>${esc(policy)}</strong></div></div>
   ${
     analyst
       ? `<form id="hold-doc" class="line"><label>隔離版本 <select required name="doc"><option value="">選取文件</option>${docs.map((d) => `<option value="${d.id}">${ref({ doc: d.id, version: d.version })} · ${esc(d.name)}</option>`).join("")}</select></label>
   <label>原因 <select name="reason"><option value="distribution">異常交付</option><option value="integrity">完整性疑慮</option><option value="content">內容風險</option></select></label>
   <button class="danger">隔離並撤權</button></form>`
       : ""
   }
   <h3>隔離清單</h3>
   ${
     pending
       .map(
         (
           h,
         ) => `<article class="guard-warning"><div class="line"><b>${ref(h)}</b> <span>${text(rules, h.reason)}</span><small>隔離單 #${h.id}　${stamp(h.at)}　·　${esc(h.actor)}</small></div>
   <small>擁有者 ${esc(h.owner)}　·　${esc(h.scan?.level)}　·　${h.size} B</small><code>SHA-256　${esc(h.digest)}</code>
   ${
     analyst
       ? ""
       : `<form class="line" data-release="${h.id}"><label>核對結論 <select name="resolution" required><option value="">選擇結論</option><option value="verified">已完成核對</option><option value="false_positive">規則誤判</option></select></label>
   <button>核對原檔並解除隔離</button></form>`
   }</article>`,
       )
       .join("") || "<p>目前沒有隔離中的文件。</p>"
   }
   <small>解除隔離不會恢復分享、下載授權、索引或編輯任務。請另行核對來源，原檔雜湊只能證明內容一致。</small>
   <details id="resolved"><summary>近期解除紀錄 · ${resolved.length}</summary>${resolved.map((h) => `<div class="fileline">#${h.id}　${ref(h)}　${text(rules, h.reason)}　→　${text(rules, h.resolution)}<small>${esc(h.reviewer)}　${stamp(h.released)}</small></div>`).join("")}</details>
   ${
     analyst
       ? `<h3>防護判定</h3><form id="trace-filter" class="line"><select aria-label="判定結果" name="action"><option value="">全部判定</option>${Object.entries(
           actions,
         )
           .map(([k, v]) => `<option value="${k}">${v}</option>`)
           .join(
             "",
           )}</select><input name="request_id" placeholder="完整請求編號" maxlength="32" aria-label="請求編號"><button>查詢紀錄</button></form>
   <small>最多顯示最近 100 筆。展開查看每個檢查步驟，時間均為 UTC。</small><div id="decisions">${decisions(report.decisions)}</div>`
       : ""
   }`;
  async function submit(form, route, payload, warning) {
    if (!confirm(warning)) return;
    const button = form.querySelector("button");
    button.disabled = true;
    try {
      await api(route, payload);
      if (!box.isConnected) return;
      await refresh();
      document.querySelector('[data-section="security"]')?.click();
      message("已更新隔離狀態。");
    } finally {
      button.disabled = false;
    }
  }
  const hold = box.querySelector("#hold-doc");
  if (hold)
    hold.onsubmit = (e) => {
      e.preventDefault();
      const doc = docs.find((d) => d.id === Number(hold.elements.doc.value));
      return submit(
        hold,
        "security/holds",
        {
          doc: doc.id,
          version: doc.version,
          reason: hold.elements.reason.value,
        },
        `確定隔離 DOC-${doc.id} v${doc.version}？將撤銷分享、未使用的授權、索引及編輯任務，已開始的傳輸無法收回。`,
      );
    };
  for (const form of box.querySelectorAll("[data-release]"))
    form.onsubmit = (e) => {
      e.preventDefault();
      return submit(
        form,
        `security/holds/${form.dataset.release}/release`,
        { resolution: form.elements.resolution.value },
        `確定解除隔離單 #${form.dataset.release}？文件將開放重新申請。`,
      );
    };
  const filter = box.querySelector("#trace-filter");
  if (filter)
    filter.onsubmit = async (e) => {
      e.preventDefault();
      const params = new URLSearchParams();
      for (const [k, v] of new FormData(filter))
        if (v.trim()) params.set(k, v.trim());
      const result = await api("security?" + params);
      if (box.isConnected)
        box.querySelector("#decisions").innerHTML = decisions(result.decisions);
    };
}
