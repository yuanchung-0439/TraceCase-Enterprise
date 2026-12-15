import { reading } from "./preview.mjs";
import { collaborate } from "./organization.mjs";
import { protection, shell, formatSize, levelTag, icon } from "./drive.mjs";
import { studio as quickEditor } from "./flows.mjs";
import { toolbox } from "./toolbox.mjs";
import { catalog, editor, resetCatalog } from "./catalog.mjs";
import { operations, classification } from "./operations.mjs";
const $ = (id) => document.querySelector(id);
const esc = (s) =>
  String(s ?? "").replace(
    /[&<>"']/g,
    (c) =>
      ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[
        c
      ],
  );
const states = {
  pending: "待簽核",
  approved: "已核准",
  denied: "已駁回",
  expired: "已過期",
  invalidated: "版本失效",
  streaming: "傳輸中",
  completed: "主機回應完成",
  interrupted: "中斷",
  unknown: "結尾未知",
};
const labels = {
  "security.held": "已隔離",
  "security.released": "已解除隔離",
  "tags.changed": "更新標籤",
  "protection.requested": "申請調級",
  "protection.changed": "防禦等級已調整",
  "peer.assigned": "交辦審閱",
  "peer.approved": "審閱同意",
  "peer.returned": "審閱退回",
  "grant.added": "分享版本",
  "grant.revoked": "撤回申請權限",
  "preview.masked": "遮罩預覽",
  "version.published": "發布文件",
  "download.requested": "申請下載",
  "approval.approved": "核准單次下載",
  "approval.denied": "駁回申請",
  "approval.invalidated": "升版失效",
  "access.denied": "拒絕存取",
  "transfer.started": "開始傳輸",
  "transfer.completed": "主機回應完成",
  "transfer.interrupted": "傳輸中斷",
  "transfer.unknown": "缺少結尾",
};
const mode = {
  rules: "規則判讀",
  verified: "模型選擇已核對",
  offline: "模型未回應，使用規則",
  rejected: "引用或建議不符，使用規則",
};
const button = (id, title, primary = false) =>
  `<button id="${id}" class="${primary ? "primary" : ""}">${title}</button>`;
let token = "",
  config,
  workspace,
  selection,
  versionTarget,
  epoch = 0;
function message(s = "") {
  $("#message").textContent = s;
  $("#message").hidden = !s;
}
window.onunhandledrejection = (e) => {
  if (e.reason.name !== "AbortError") message(e.reason.message);
  e.preventDefault();
};
async function api(route, body, signal) {
  const start = epoch;
  const options = {
    headers: token
      ? { Authorization: "Bearer " + token }
      : { "X-TraceCase": "1" },
  };
  if (body !== undefined) {
    options.method = "POST";
    if (body instanceof Blob) options.body = body;
    else {
      options.headers["Content-Type"] = "application/json";
      options.body = JSON.stringify(body);
    }
  }
  const response = await fetch("/api/" + route, { ...options, signal });
  if (route === "studio/events" && response.ok) return response;
  const isFile = response.ok && route.endsWith("/transfer");
  const result = isFile ? await response.blob() : await response.json();
  if (start !== epoch) throw new DOMException("身分已變更", "AbortError");
  if (response.status === 401 && config.session) {
    config.session = false;
    clear();
  }
  if (!response.ok) {
    const reference = response.headers.get("X-Request-ID");
    const detail =
      typeof result.detail === "string"
        ? result.detail
        : "請確認輸入格式與權限";
    throw Error(detail + (reference ? "　請求編號 " + reference : ""));
  }
  return result;
}
function save(name, blob) {
  const link = document.createElement("a");
  link.href = URL.createObjectURL(blob);
  link.download = name;
  link.click();
  setTimeout(() => URL.revokeObjectURL(link.href), 2000);
}
const desk = operations({ api, save, labels });
let unmountStudio,
  dutyMode = false;
$("#studio").onclick = async () => {
  const current = workspace;
  const { openStudio } = await import("./workbench/index.js");
  if (!current || workspace !== current || unmountStudio) return;
  unmountStudio = openStudio({
    api,
    workspace,
    quick: (box, convert) =>
      quickEditor(
        box,
        api,
        current.documents.filter(
          (d) => d.owner === current.user && !d.held && d.canRead,
        ),
        selection,
        convert,
      ),
    close: async () => {
      closeStudio();
      await refresh();
    },
  });
};
function closeStudio() {
  unmountStudio?.();
  unmountStudio = undefined;
}
function clear() {
  closeStudio();
  desk.clear();
  dutyMode = false;
  $("#duty").hidden = true;
  $("#duty").onclick = null;
  $("#changePass").hidden = true;
  $("#credentials").close();
  $("#updatePassword").reset();
  $("#toolbox").replaceChildren();
  $("#toolMenu").replaceChildren();
  $("#toolMenu").onclick = null;
  $("#rail").inert = false;
  $("#refresh").disabled = false;
  $("#upload").disabled = false;
  $("#admission").replaceChildren();
  $("#driveNav").replaceChildren();
  $("#grade").value = "auto";
  $("#grade").disabled = false;
  $("#grade").onchange = null;
  $("#gradeHint").hidden = true;
  $("#uploadProgress").hidden = true;
  $("#stats").replaceChildren();
  resetCatalog();
  token = "";
  epoch++;
  selection = versionTarget = workspace = null;
  $("#workspace").hidden = true;
  $("#list").replaceChildren();
  $("#info").replaceChildren();
  $("#login").hidden = config.demo;
  $("#logout").hidden = true;
  message();
}
async function refresh() {
  closeStudio();
  const scope = dutyMode ? "" : "?personal=true";
  const [state, drive] = await Promise.all([
    api("workspace" + scope),
    api("drive" + scope),
  ]);
  workspace = {
    ...state,
    duty: state.role,
    role: state.personal ? "employee" : state.role,
  };
  const duty = $("#duty");
  duty.hidden = ["employee", "admin"].includes(state.role);
  duty.innerHTML =
    icon(dutyMode ? "home" : "policy") +
    (dutyMode
      ? "我的文件"
      : {
          manager: "部門簽核與政策",
          analyst: "資安管理中心",
          reviewer: "稽核與放行",
        }[state.role] || "");
  duty.onclick = async () => {
    const before = dutyMode;
    duty.disabled = true;
    dutyMode = !before;
    selection = versionTarget = null;
    try {
      await refresh();
    } catch (e) {
      dutyMode = before;
      throw e;
    } finally {
      duty.disabled = false;
    }
  };
  const { user, role, documents, requests } = workspace;
  const staff = role === "employee";
  $("#login").hidden = true;
  $("#logout").hidden = config.demo;
  $("#changePass").hidden = !config.password;
  $("#workspace").hidden = false;
  $("#upload").hidden = !staff;
  $("#upload").disabled = false;
  $("#label").textContent = "受限文件　/　" + user;
  $("h1").textContent = {
    employee: "我的文件",
    manager: "下載申請簽核",
    analyst: "交付證據調查",
    reviewer: "案件覆核",
  }[role];
  $("#tip").textContent = {
    employee: "",
    manager: "核對申請用途與文件版本。核准後仍須由申請人完成下載。",
    reviewer:
      "核對封存事件、引用及調查意見。退回需附原因，結案後可下載簽章報告。",
    analyst: "核對申請、簽核與傳輸結果。主機送出回應不能證明文件已被外傳。",
  }[role];
  catalog({
    api,
    role,
    model: config.model,
    embedding: config.embedding,
  });
  toolbox({ api, workspace, refresh, message });
  if (staff) desk.clear();
  else desk.show(role);
  shell({ api, workspace, data: drive, refresh, save, message });
  if (role === "reviewer") return;
  const list = $("#list");
  const items = staff ? documents : requests;
  const count = drive.receipts.filter((x) => x.state === "pending").length;
  $("#stats").innerHTML = staff
    ? "<div><b>" +
      documents.length +
      "</b> 份文件　·　<b>" +
      documents.filter((x) => x.owner !== user).length +
      '</b> 份共用</div><button id="pendingLink">' +
      (count ? count + " 筆待審" : "上傳紀錄") +
      "　›</button>"
    : "<b>" +
      requests.filter((r) => r.status === "pending").length +
      " 筆待簽核</b>";
  if (staff)
    $("#pendingLink").onclick = () => $('[data-place="inbox"]').click();
  list.innerHTML = staff
    ? '<div class="fileHead"><b>文件名稱</b><b>機密等級</b><b>狀態</b></div>'
    : "<h2>申請紀錄</h2>";
  if (!items.length) {
    list.innerHTML += staff
      ? '<div class="empty">' +
        icon("home") +
        '<h2>將文件拖到這裡</h2><p>或選擇上方「上傳文件」，一次新增多份檔案。</p><button id="browse">選擇文件</button></div>'
      : "<p>尚無紀錄。</p>";
    if (staff) $("#browse").onclick = () => $("#upload").click();
    $("#info").innerHTML = staff
      ? "<h2>文件資訊</h2><p>通過檢測的文件會顯示在這裡。需審核的檔案可在「我的上傳」追蹤。</p>"
      : "目前沒有下載申請。";
    if (config.demo && staff) {
      $("#info").innerHTML += button("sample", "建立合成薪資範例", true);
      $("#sample").onclick = () =>
        publish(
          new File(
            ["department,month,salary\nDemo,2026-11,80000\n"],
            "Payroll-demo.csv",
          ),
        );
    }
    return;
  }
  for (const row of items) {
    const d = staff ? row : documents.find((x) => x.id === row.doc);
    const r = staff
      ? requests.find((x) => x.doc === d.id && x.version === d.version)
      : row;
    const el = document.createElement("button");
    el.className = "row";
    el.dataset.key = row.id;
    el.dataset.mine = String(d.owner === user);
    const ext = d.name.split(".").pop().toUpperCase().slice(0, 5);
    el.innerHTML =
      '<div class="fileCell"><i data-ext="' +
      esc(ext) +
      '">' +
      icon("doc") +
      "</i><div><b>" +
      esc(d.name) +
      "</b><small>DOC-" +
      d.id +
      " · v" +
      row.version +
      "　" +
      esc(r?.owner ?? d.owner) +
      (r ? "　/　申請 #" + r.id : "") +
      (staff
        ? "　·　" +
          formatSize(d.size) +
          (d.folder ? "　·　" + esc(d.folder) : "")
        : "") +
      "</small></div></div>" +
      (staff ? levelTag(d.scan?.level) : "") +
      "<span>" +
      (d.held
        ? "資安隔離"
        : d.reviews?.some((x) => x.recipient === user && x.state === "open")
          ? "待我審閱"
          : r
            ? states[r.status]
            : d.locked
              ? "已鎖定"
              : d.owner === user
                ? "已入庫"
                : "共用中") +
      "</span>";
    if (staff && d.canRead && !d.held) el.title = "按兩下放大預覽";
    el.onclick = (event) => {
      if (staff && event.detail === 2 && selection === row.id) {
        $("#info .expandDoc:not([hidden])")?.click();
        return;
      }
      selection = row.id;
      message();
      list
        .querySelectorAll(".row")
        .forEach((b) => b.setAttribute("aria-pressed", b === el));
      if (role === "analyst") investigate(r);
      else details(d, r, staff, drive);
    };
    list.append(el);
  }
  const picked = items.find((x) => x.id === selection) || items[0];
  list.querySelector('[data-key="' + picked.id + '"]').click();
}
function details(d, r, staff, drive) {
  const box = $("#info");
  box.innerHTML =
    "<h2>" +
    esc(d.name) +
    "　v" +
    (r?.version ?? d.version) +
    "</h2>" +
    (staff
      ? "<details class=proof><summary>版本摘要與檢測紀錄</summary><small>" +
        d.size +
        " bytes · SHA-256</small><code>" +
        d.digest +
        "</code>"
      : "<small>申請人 " +
        r.owner +
        "　/　目前版本 v" +
        d.version +
        "</small>") +
    classification(staff ? d.scan : r.scan) +
    (staff ? "</details>" : "") +
    (r
      ? "<h3>申請 #" +
        r.id +
        " · " +
        states[r.status] +
        "</h3><p>用途　" +
        esc(r.purpose) +
        "</p>"
      : "");
  if (d.held) {
    box.innerHTML +=
      '<div class="guard-warning" role="status"><b>資安隔離中</b><p>此版本已暫停預覽、下載、分享與編輯。請聯絡資安人員，提供文件編號與版本。</p></div>';
    return;
  }
  if (staff) {
    if (!r || !["pending", "approved", "streaming"].includes(r.status)) {
      box.innerHTML +=
        '<form id="apply"><h3>申請單次下載</h3><input id="purpose" placeholder="用途，例如月結對帳" required minlength="2" maxlength="160"><button class="primary">送出申請</button></form>';
    }
    if (r?.status === "approved")
      box.innerHTML +=
        "<p>有效至 " +
        new Date(r.expires * 1000).toISOString() +
        "</p>" +
        button("get", "下載一次", true);
    const path = `documents/${d.id}/${d.version}/`;
    box.innerHTML += `<div class="line">${button("preview", "遮罩預覽")}${d.owner === workspace.user ? button("replace", "上傳同名新版本") : ""}</div><div id="masked"></div>`;
    if (d.owner === workspace.user) {
      if (d.canRead && !d.scan?.displayOnly)
        editor(d, api, refresh, message, config.embedding);
      $("#replace").onclick = () => {
        versionTarget = d;
        $("#file").click();
      };
    }
    if (d.canRead) reading(box, path, api, d);
    else {
      $("#preview").hidden = true;
      box
        .querySelector("h2")
        .insertAdjacentHTML(
          "afterend",
          '<div class="note">' +
            (d.scan?.level === "L5"
              ? "極機密文件 · 禁止線上閱讀、分享與模型處理。"
              : "此版本依分級或檔案格式限制線上閱讀。") +
            " 可申請單次下載。</div>",
        );
    }
    if (d.scan?.displayOnly)
      box
        .querySelector("h2")
        .insertAdjacentHTML(
          "afterend",
          "<small>僅供閱讀及共用，已停用內文索引與自動化處理。</small>",
        );
    if (d.owner === workspace.user && d.scan)
      protection(box, d, drive, path, api, refresh, message);
    collaborate(box, d, workspace.user, path, api, refresh, message);
    $("#preview").onclick = async () => {
      const output = $("#masked");
      const data = await api(path + "preview", {});
      output.innerHTML = `<div class="note"><small>前六行結構 · 僅保留白名單欄位名稱</small><pre>${esc(data.lines.join("\n"))}</pre><small>${esc(data.watermark)}</small></div>`;
    };
    if ($("#apply")) {
      const nonce = crypto.randomUUID();
      $("#apply").onsubmit = async (e) => {
        e.preventDefault();
        await api("requests", {
          doc: d.id,
          version: d.version,
          purpose: $("#purpose").value.trim(),
          nonce,
        });
        await refresh();
        message("已送出，請由主管簽核。");
      };
    }
    if ($("#get"))
      $("#get").onclick = async (e) => {
        e.target.disabled = true;
        try {
          save(d.name, await api("requests/" + r.id + "/transfer", {}));
        } finally {
          if (token || config.session) await refresh();
        }
      };
  } else if (
    r.status === "pending" &&
    r.owner !== workspace.user &&
    d.owner !== workspace.user
  ) {
    box.innerHTML +=
      '<div class="line">' +
      button("approve", "核准一次", true) +
      button("deny", "駁回") +
      "</div>";
    for (const id of ["approve", "deny"])
      $("#" + id).onclick = async () => {
        await api("requests/" + r.id + "/decision", {
          approve: id === "approve",
        });
        await refresh();
      };
  }
}
async function investigate(r) {
  const box = $("#info");
  box.innerHTML = "<p>讀取證據…</p>";
  const rows = await api("requests/" + r.id + "/events");
  if (selection !== r.id) return;
  box.innerHTML =
    "<h2>申請 #" +
    r.id +
    " · 證據時間軸</h2>" +
    classification(r.scan) +
    rows
      .map(
        (e) =>
          `<div class="event"><b>E${e.id}　${labels[e.kind]}</b>　${e.bytes === null ? "" : e.bytes + " B"}<small>${e.at.slice(0, 19).replace("T", " ")}　·　${esc(e.actor)}　·　v${e.version}　${esc(e.reason)}</small></div>`,
      )
      .join("") +
    '<div class="line">' +
    button("review", "研判補查方向", true) +
    button("export", "匯出 JSONL") +
    '</div><div id="advice"></div>';
  $("#export").onclick = () => {
    const data = rows
      .map((e) =>
        JSON.stringify({
          at: e.at,
          host: "TraceCase-Gateway",
          user: e.actor,
          kind: "gateway",
          bytes: String(e.bytes ?? ""),
          reason: e.reason ?? "",
          process: "Document API",
          path: "DOC-" + e.doc + "/v" + e.version,
          code: e.kind,
          record: "R" + r.id + "-E" + e.id,
        }),
      )
      .join("\n");
    save(
      "request-" + r.id + ".jsonl",
      new Blob([data + "\n"], { type: "application/x-ndjson" }),
    );
  };
  $("#review").onclick = async (e) => {
    const output = $("#advice");
    output.textContent = "核對證據中…";
    e.target.disabled = true;
    try {
      const a = await api("requests/" + r.id + "/review", {});
      if (!a.citations.every((id) => rows.some((row) => row.id === id)))
        throw Error("證據已更新，請重新整理");
      output.innerHTML =
        '<div class="note"><b>' +
        mode[a.mode] +
        "　" +
        esc(a.model) +
        "</b><p>" +
        esc(a.task) +
        "</p>依據　" +
        a.citations.map((id) => "E" + id).join(", ") +
        " · " +
        labels[a.outcome] +
        (a.question
          ? "<h3>補查問題草稿 · 待人工覆核</h3>" + esc(a.question)
          : "") +
        "</div>";
    } finally {
      e.target.disabled = false;
    }
  };
}
async function publish(file) {
  return uploadMany([file]);
}
async function uploadMany(files) {
  if (!files.length || workspace?.role !== "employee") return;
  const start = epoch,
    progress = $("#uploadProgress"),
    grade = $("#grade").value;
  const failures = [],
    accepted = [],
    pending = [];
  const target = versionTarget;
  versionTarget = null;
  if (target && files.length !== 1) throw Error("升版請選擇單一同名文件");
  if (!progress.hidden) throw Error("已有一批文件正在上傳");
  progress.hidden = false;
  $("#upload").disabled = true;
  $("#grade").disabled = true;
  try {
    for (const [i, file] of files.entries()) {
      if (epoch !== start) return;
      progress.textContent =
        "正在檢查文件　" +
        (i + 1) +
        " / " +
        files.length +
        "　" +
        file.name +
        " · " +
        formatSize(file.size);
      try {
        const extra = target
          ? "&doc=" + target.id + "&base=" + target.version
          : "";
        const result = await api(
          "documents?name=" +
            encodeURIComponent(file.name) +
            "&grade=" +
            grade +
            extra,
          file,
        );
        if (result.state === "released") accepted.push(result.doc);
        else pending.push(result);
      } catch (err) {
        if (epoch !== start) return;
        failures.push(file.name + " · " + err.message);
      }
    }
    if (epoch !== start) return;
    $("#grade").value = "auto";
    selection = accepted.at(-1);
    await refresh();
    if (!accepted.length && pending.length) $("[data-place=inbox]").click();
    message(
      [
        accepted.length + " 份已入庫",
        pending.filter((x) => x.state === "pending").length + " 份隔離待審",
        pending.filter((x) => x.state === "blocked").length + " 份安全攔截",
        ...failures,
      ].join("　"),
    );
  } finally {
    if (epoch === start) {
      progress.hidden = true;
      $("#grade").disabled = false;
      $("#upload").disabled = false;
    }
  }
}
async function init() {
  config = await fetch("/api/config").then((r) => r.json());
  $("#env").textContent = config.demo
    ? "演練庫 · 可切換角色，限合成資料"
    : config.password
      ? "帳號密碼登入"
      : "企業身分服務";
  function loginMode() {
    const first = config.setup;
    $("#login h2").textContent = first ? "建立首位管理員" : "登入文件中心";
    $("#login p").textContent = first
      ? "這是全新的文件庫。請設定管理帳號與至少 12 字的密碼，再到「組織與權限」新增部門與人員。"
      : "請輸入管理員配發的帳號與密碼。";
    $("#login button").textContent = first ? "建立並登入" : "登入";
    const pw = $("#login [name=password]");
    pw.minLength = first ? 12 : 1;
    pw.autocomplete = first ? "new-password" : "current-password";
  }
  if (config.password) loginMode();
  if (!config.password) {
    $("#usernameLabel").hidden = true;
    $("#login [name=username]").disabled = true;
    $("#login p").textContent = "請輸入企業身分服務核發的 API 存取權杖。";
    $("#passwordLabel").textContent = "存取權杖";
    const input = $("#login [name=password]");
    input.removeAttribute("maxlength");
    input.placeholder = "存取權杖";
    input.autocomplete = "off";
  }
  const dialog = $("#credentials"),
    change = $("#updatePassword");
  $("#changePass").onclick = () => {
    change.querySelector("p[role]").textContent = "";
    dialog.showModal();
  };
  dialog.onclose = () => change.reset();
  change.querySelector("button[type=button]").onclick = () => dialog.close();
  change.onsubmit = async (e) => {
    e.preventDefault();
    const { current, password, confirm } = Object.fromEntries(
      new FormData(change),
    );
    const warning = change.querySelector("p[role]");
    if (password !== confirm) {
      warning.textContent = "兩次輸入的新密碼不符";
      return;
    }
    try {
      await api("auth/password", { current, password });
      config.session = false;
      clear();
      message("密碼已更新，請重新登入。");
    } catch (err) {
      if (dialog.open) warning.textContent = err.message;
      else message(err.message);
    }
  };
  $("#refresh").onclick = async () => {
    const start = epoch;
    const place = $("#driveNav [aria-pressed=true]")?.dataset.place;
    const section = $("#toolMenu [aria-pressed=true]")?.dataset.section;
    $("#refresh").disabled = true;
    $("#rail").inert = true;
    try {
      await refresh();
      if (epoch !== start) return;
      if (section) $('#toolMenu [data-section="' + section + '"]')?.click();
      else if (place && place !== "home")
        $('#driveNav [data-place="' + place + '"]')?.click();
    } finally {
      if (epoch === start) {
        $("#rail").inert = false;
        $("#refresh").disabled = false;
      }
    }
  };
  $("#identity").hidden = !config.demo;
  $("#identity").onchange = () => {
    clear();
    token = $("#identity").value;
    refresh();
  };
  if (config.sso) {
    const link = document.createElement("a");
    link.href = "/api/sso/start";
    link.textContent = "使用企業帳號登入";
    link.className = "sso";
    $("#login").prepend(link);
  }
  $("#logout").onclick = async () => {
    if (config.session) {
      await api(config.password ? "auth/logout" : "sso/logout", {});
      config.session = false;
    }
    clear();
  };
  $("#login").onsubmit = async (e) => {
    e.preventDefault();
    const { username, password } = Object.fromEntries(new FormData(e.target));
    const submit = e.target.querySelector("button");
    submit.disabled = true;
    message();
    try {
      if (config.password) {
        if (config.setup) {
          await api("auth/setup", { username: username.trim(), password });
          config.setup = false;
          loginMode();
        }
        await api("auth/login", { username: username.trim(), password });
        config.session = true;
      } else token = password.trim();
      e.target.reset();
      await refresh();
    } finally {
      submit.disabled = false;
    }
  };
  $("#upload").onclick = () => {
    versionTarget = null;
    $("#file").click();
  };
  const drop = $("#fileView");
  drop.ondragover = (e) => {
    if (
      e.dataTransfer.types.includes("Files") &&
      workspace?.role === "employee"
    ) {
      e.preventDefault();
      drop.classList.add("over");
    }
  };
  drop.ondragleave = () => drop.classList.remove("over");
  drop.ondrop = (e) => {
    e.preventDefault();
    drop.classList.remove("over");
    versionTarget = null;
    uploadMany([...e.dataTransfer.files]);
  };
  $("#file").onchange = (e) => {
    const f = [...e.target.files];
    e.target.value = "";
    uploadMany(f);
  };
  clear();
  if (config.demo) $("#identity").onchange();
  else if (config.session) await refresh();
}
init();
