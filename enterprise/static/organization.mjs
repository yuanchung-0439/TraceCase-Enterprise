import { esc } from "./canvas.mjs";
const roles = {
  employee: "一般成員",
  manager: "部門主管",
  analyst: "資安人員",
  reviewer: "獨立稽核",
  admin: "平台管理員",
};
const duties = {
  employee: "管理自己的文件與同部門共用內容。",
  manager: "簽核部門下載申請、設定部門成員上傳限制。",
  analyst: "跨部門檢查資安事件、審核入庫及管理防護策略。",
  reviewer: "獨立覆核資安案件與極機密放行。",
  admin: "管理全平台部門、帳號與角色，文件仍需個別授權。",
};
const activity = {
  initialize: "初始化管理員",
  "member.add": "建立帳號",
  "member.update": "更新帳號",
  "department.add": "建立部門",
  "department.rename": "重新命名部門",
};
const opt = (key, name) => `<option value="${esc(key)}">${esc(name)}</option>`;
const roleOptions = Object.entries(roles)
  .map(([k, v]) => opt(k, v))
  .join("");
const idField = (key, title, id) =>
  `<label>${title}<input required name="${key}" maxlength="64" pattern="[A-Za-z0-9_\\-]+" title="限英文、數字、連字號和底線" autocomplete="off" value="${esc(id || "")}" ${id ? "readonly" : ""}></label>`;
const labelField = (title, v) =>
  `<label>${title}<input name="label" required maxlength="64" value="${esc(v || "")}"></label>`;

export async function organization(box, api, user) {
  const $ = (sel) => box.querySelector(sel);
  let unit = "",
    data;
  box.id = "organization";
  box.innerHTML = `<div class="line orgTop"><h2>部門與成員</h2><button id="newDept">新增部門</button><button class="primary" id="newMember">＋ 新增成員</button></div>
 <div class="line orgFilters"><select id="orgUnit" aria-label="篩選部門"></select><button id="renameDept" hidden>更名</button><select id="orgRole" aria-label="篩選角色"><option value="">全部角色</option>${roleOptions}</select><input id="orgQuery" type="search" placeholder="搜尋姓名或帳號" aria-label="搜尋姓名或帳號"></div>
 <div id="orgList"></div><details class="orgLog"><summary>管理紀錄</summary><div></div></details>
 <dialog aria-labelledby="orgTitle"></dialog>`;
  async function load() {
    data = await api("admin/directory");
    $("#orgUnit").innerHTML =
      opt("", `所有部門（${data.departments.length}）`) +
      data.departments
        .map((d) =>
          opt(
            d.code,
            `${d.label}（${data.members.filter((m) => m.unit === d.code).length}）`,
          ),
        )
        .join("");
    $("#orgUnit").value = unit;
    $(".orgLog div").innerHTML = data.history
      .map(
        (h) =>
          `<div><small>${new Date(h.at).toLocaleString("zh-TW")}　${esc(h.actor)}</small> ${activity[h.action]} · ${esc(h.target)} ${h.details.role ? esc(h.details.unit) + " / " + roles[h.details.role] + (h.details.active ? "" : " · 停用") + (h.details.password_changed ? " · 設定密碼" : "") : esc(h.details.label || "")}</div>`,
      )
      .join("");
    render();
  }
  function render() {
    unit = $("#orgUnit").value;
    $("#renameDept").hidden = !unit;
    const term = $("#orgQuery").value.trim().toLowerCase(),
      role = $("#orgRole").value;
    const members = data.members.filter(
      (m) =>
        (!unit || m.unit === unit) &&
        (!role || m.role === role) &&
        (m.label + " " + m.name).toLowerCase().includes(term),
    );
    const labels = Object.fromEntries(
      data.departments.map((d) => [d.code, d.label]),
    );
    $("#orgList").innerHTML =
      `<div class="memberRow memberHead"><span>成員 · ${members.length}</span><span>所屬部門</span><span>平台角色</span><span>狀態</span><span></span></div>` +
      (members
        .map(
          (m) =>
            `<div class="memberRow"><span><strong>${esc(m.label)}</strong><small>${esc(m.name)}</small></span><span>${esc(labels[m.unit])}</span><span>${roles[m.role]}</span><span class="memberState" data-active="${m.active}">${m.active ? "啟用" : "停用"}</span>${m.name === user ? "<small>本人</small>" : `<button data-member="${esc(m.name)}">編輯</button>`}</div>`,
        )
        .join("") || "<p>沒有符合的成員。</p>");
    for (const b of box.querySelectorAll("[data-member]"))
      b.onclick = () =>
        editMember(members.find((m) => m.name === b.dataset.member));
  }
  function edit(title, body, save) {
    const dlg = $("dialog");
    dlg.innerHTML = `<form method="post"><h2 id="orgTitle">${title}</h2>${body}<p role="alert"></p><div class="line"><button type="button">取消</button><button class="primary">儲存</button></div></form>`;
    const form = $("dialog form");
    dlg.onclose = () => dlg.replaceChildren();
    $("dialog button[type=button]").onclick = () => dlg.close();
    form.onsubmit = async (e) => {
      e.preventDefault();
      const submit = form.querySelector(".primary");
      submit.disabled = true;
      try {
        await save(Object.fromEntries(new FormData(form)));
        dlg.close();
        $("#orgQuery").value = $("#orgRole").value = "";
        await load();
      } catch (err) {
        if (dlg.open)
          form.querySelector("[role=alert]").textContent = err.message;
        else throw err;
      } finally {
        submit.disabled = false;
      }
    };
    dlg.showModal();
    return form;
  }
  function editDept(d) {
    edit(
      d ? "部門更名" : "新增部門",
      labelField("部門名稱", d?.label) +
        idField("code", "部門代碼", d?.code) +
        "<small>代碼限英數、連字號或底線，建立後固定。</small>",
      async (fields) => {
        await api("admin/departments", { ...fields, previous: d?.label });
        unit = fields.code;
      },
    );
  }
  function editMember(m) {
    const form = edit(
      m ? "編輯成員" : "新增成員",
      labelField("顯示名稱", m?.label) +
        idField("name", "登入帳號", m?.name) +
        `<label>部門<select required name="unit"><option value="">請選擇部門</option>${data.departments.map((d) => opt(d.code, d.label + " · " + d.code)).join("")}</select></label>
   <label>角色<select name="role">${roleOptions}</select></label><small id="dutyHint"></small>
   <label>${m ? "重設密碼（留空沿用）" : "初始密碼"}<input type="password" name="password" autocomplete="new-password" minlength="12" maxlength="128" placeholder="至少 12 字" ${m ? "" : "required"}></label>
   ${m ? `<label class="line"><input type="checkbox" name="active" ${m.active ? "checked" : ""}>啟用帳號</label><small>儲存後需重新登入。調職、變更角色或停用會撤銷既有授權。</small>` : ""}`,
      async (fields) => {
        if (!fields.password) delete fields.password;
        if (m) {
          fields.active = fields.active === "on";
          fields.version = m.version;
        }
        await api("admin/members" + (m ? "/" + m.name : ""), fields);
        unit = fields.unit;
      },
    );
    form.elements.unit.value = m?.unit || unit;
    const role = form.elements.role;
    role.value = m?.role || "employee";
    role.onchange = () => ($("#dutyHint").textContent = duties[role.value]);
    role.onchange();
  }
  $("#newMember").onclick = () => editMember();
  $("#newDept").onclick = () => editDept();
  $("#renameDept").onclick = () =>
    editDept(data.departments.find((d) => d.code === unit));
  for (const el of box.querySelectorAll(".orgFilters select,.orgFilters input"))
    el.oninput = render;
  await load();
}

export async function collaborate(box, d, user, path, api, refresh, message) {
  const panel = document.createElement("div");
  panel.className = "sharing";
  const state = { open: "待審閱", approved: "已同意", returned: "已退回" };
  const reviews = new Map(d.reviews.map((x) => [x.recipient, x.state]));
  async function act(route, body, note) {
    await api(path + route, body);
    await refresh();
    message(note);
  }
  if (d.owner !== user) {
    if (!reviews.has(user)) return;
    panel.innerHTML = `<div class="line"><b>${esc(d.owner)} 交辦 · ${state[reviews.get(user)]}</b>${reviews.get(user) === "open" ? '<button data-feedback="yes" class="primary">同意</button><button data-feedback="no">退回</button>' : ""}</div>`;
    for (const b of panel.querySelectorAll("button"))
      b.onclick = () =>
        act(
          "feedback",
          { approve: b.dataset.feedback === "yes" },
          "已回覆文件擁有者。",
        );
  } else {
    if (!d.canShare && !d.recipients.length) return;
    panel.innerHTML = `${d.canShare ? '<form id="share" class="line"><select name="recipient" required aria-label="分享對象"><option value="">選擇主管或同事</option></select><button value="share" class="primary">分享</button>' + (d.canRead ? '<button value="review">交辦審閱</button>' : "") + "</form>" : ""}
   ${d.recipients.map((id) => `<div class="line sharedPerson"><b>${esc(id)}</b> ${state[reviews.get(id)] || "已分享"}<button data-revoke="${esc(id)}">撤回</button></div>`).join("")}`;
    for (const b of panel.querySelectorAll("[data-revoke]"))
      b.onclick = () =>
        act(
          "grant",
          { recipient: b.dataset.revoke, enable: false },
          "已撤回共用。",
        );
  }
  box.querySelector("h2").after(panel);
  const form = panel.querySelector("#share");
  if (!form) return;
  const peers = await api("people");
  if (!panel.isConnected) return;
  const options = peers.filter((x) => !d.recipients.includes(x.name));
  form.elements.recipient.innerHTML =
    opt(
      "",
      options.length
        ? "選擇主管或同事"
        : peers.length
          ? "已分享給所有同事"
          : "尚無同部門成員",
    ) +
    options
      .map((p) =>
        opt(
          p.name,
          p.label +
            " · " +
            roles[p.role] +
            (p.label === p.name ? "" : " (" + p.name + ")"),
        ),
      )
      .join("");
  for (const b of form.querySelectorAll("button")) b.disabled = !options.length;
  form.onsubmit = (e) => {
    e.preventDefault();
    const review = e.submitter?.value === "review";
    return act(
      "grant",
      { recipient: form.elements.recipient.value, enable: true, review },
      review ? "已分享此版本並交辦審閱。" : "已分享此版本，下載仍需簽核。",
    );
  };
}
