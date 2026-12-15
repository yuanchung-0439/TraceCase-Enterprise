import { icon } from "./drive.mjs";
import { esc } from "./canvas.mjs";

const control = (key, label) =>
  `<button type="button" data-action="${key}" title="${label}" aria-label="${label}">${icon(key)}</button>`;

function table(rows) {
  const grid = document.createElement("table");
  grid.setAttribute("aria-label", "文件表格");
  for (const [i, cells] of rows.entries()) {
    const row = grid.insertRow();
    const number = document.createElement("th");
    number.scope = "row";
    number.textContent = i + 1;
    row.append(number);
    for (const value of cells) row.insertCell().textContent = value;
  }
  return grid;
}

function discussion(root, entries, post) {
  root.innerHTML =
    '<form><input name="body" required maxlength="1000" placeholder="新增版本留言" aria-label="新增版本留言"><button>留言</button></form>' +
    entries
      .map(
        (x) =>
          `<div class="post"><small>${esc(x.actor)} · ${new Date(x.created).toLocaleString()}</small>${esc(x.body)}</div>`,
      )
      .join("");
  root.querySelector("form").onsubmit = (e) => {
    e.preventDefault();
    post(new FormData(e.target).get("body"));
  };
}

export function reading(box, path, api, doc) {
  const panel = document.createElement("div");
  panel.className = "reader";
  panel.innerHTML = `
    <div class="line">
      <button id="readDoc" aria-pressed="true">文件預覽</button>
      <button id="discuss" aria-pressed="false">版本討論</button>
      <button class="expandDoc" title="放大預覽">${icon("expand")}放大預覽</button>
    </div>
    <section class="sheet">
      <div class="previewNotice" role="status" hidden></div>
      <div class="previewStage" tabindex="0" aria-label="文件內容"></div>
      <div class="previewTools">
        <div class="pageTools">
          ${control("previous", "上一頁")}
          <span class="pageCount" aria-live="polite"></span>
          ${control("next", "下一頁")}
        </div>
        <div class="zoomTools">
          ${control("minus", "縮小")}
          <button type="button" class="resetZoom" title="符合視窗">符合視窗</button>
          ${control("plus", "放大")}
        </div>
        <button type="button" class="switchMode" hidden>文字模式</button>
      </div>
      <small class="watermark"></small>
    </section>
    <dialog class="previewDialog" aria-label="放大文件預覽">
      <div class="previewTitle">
        ${icon("doc")}<strong></strong><span>v${doc.version}</span>
        ${control("close", "關閉預覽")}
      </div>
    </dialog>`;
  box.querySelector("h2").after(panel);
  const find = (s) => panel.querySelector(s);
  const sheet = find(".sheet"),
    dialog = find("dialog"),
    stage = find(".previewStage"),
    tools = find(".previewTools"),
    notice = find(".previewNotice"),
    watermark = find(".watermark"),
    expand = find(".expandDoc"),
    toggle = find(".switchMode"),
    action = (key) => find(`[data-action="${key}"]`);
  find(".previewTitle strong").textContent = doc.name;
  let current,
    request,
    zoom = 100,
    alternate;
  function scale(next) {
    zoom = Math.max(50, Math.min(300, next));
    const image = stage.querySelector("img");
    if (image && dialog.open && image.naturalWidth) {
      const width = Math.min(
        stage.clientWidth - 32,
        ((stage.clientHeight - 32) * image.naturalWidth) / image.naturalHeight,
      );
      image.style.width = Math.round((width * zoom) / 100) + "px";
    }
    stage.style.setProperty("--text-size", (16 * zoom) / 100 + "px");
    find(".resetZoom").textContent = zoom === 100 ? "符合視窗" : zoom + "%";
    action("minus").disabled = zoom <= 50;
    action("plus").disabled = zoom >= 300;
  }

  const resize = new ResizeObserver(() => scale(zoom));
  function open() {
    if (dialog.open) return;
    dialog.append(sheet);
    dialog.showModal();
    resize.observe(stage);
    if (!stage.hasAttribute("aria-busy"))
      show(false, current?.page || 1, current?.mode !== "text");
  }
  dialog.onclose = () => {
    resize.disconnect();
    dialog.before(sheet);
    stage.querySelector("img")?.style.removeProperty("width");
    scale(100);
    expand.focus();
  };
  expand.onclick = open;
  action("close").onclick = () => dialog.close();
  action("minus").onclick = () => scale(zoom - 25);
  action("plus").onclick = () => scale(zoom + 25);
  find(".resetZoom").onclick = () => scale(100);
  const turn = (delta) => {
    if (
      current &&
      current.page + delta > 0 &&
      current.page + delta <= current.pages
    )
      show(false, current.page + delta, current.mode !== "text");
  };
  action("previous").onclick = () => turn(-1);
  action("next").onclick = () => turn(1);
  dialog.onkeydown = (e) => {
    if (e.altKey || e.metaKey || e.ctrlKey) return;
    if (e.key === "ArrowRight" || e.key === "ArrowLeft") {
      e.preventDefault();
      turn(e.key === "ArrowRight" ? 1 : -1);
    }
  };
  toggle.onclick = () => {
    scale(100);
    show(false, 1, current?.mode === "text");
  };
  function draw(data) {
    current = data;
    stage.replaceChildren();
    stage.scrollTo(0, 0);
    if (data.image?.startsWith("data:image/webp;base64,")) {
      const img = new Image();
      img.alt = `${doc.name}，第 ${data.page} 頁`;
      img.onload = () => scale(zoom);
      img.onclick = open;
      img.src = data.image;
      stage.append(img);
    } else if (data.mode === "table") {
      stage.append(table(data.rows));
    } else {
      const pre = document.createElement("pre");
      pre.textContent = data.text;
      stage.append(pre);
    }
    if (["page", "masked", "table"].includes(data.mode)) alternate = data.mode;
    notice.textContent = data.notice || "";
    notice.hidden = !data.notice;
    tools.hidden = false;
    toggle.hidden = !alternate;
    toggle.textContent =
      data.mode !== "text"
        ? "文字模式"
        : alternate === "table"
          ? "表格模式"
          : "版面模式";
    find(".pageCount").textContent = `${data.page} / ${data.pages}`;
    action("previous").disabled = data.page === 1;
    action("next").disabled = data.page === data.pages;
    watermark.textContent = data.watermark;
    scale(zoom);
  }

  async function show(discuss = false, page = 1, layout = true) {
    request?.abort();
    const controller = new AbortController();
    request = controller;
    const active = () => panel.isConnected && request === controller;
    current = null;
    find("#readDoc").setAttribute("aria-pressed", !discuss);
    find("#discuss").setAttribute("aria-pressed", discuss);
    expand.hidden = discuss;
    sheet.classList.toggle("conversation", discuss);
    stage.textContent = discuss ? "載入討論中…" : "載入預覽中…";
    stage.setAttribute("aria-busy", "true");
    notice.hidden = tools.hidden = true;
    watermark.textContent = "";
    try {
      const data = await api(
        path + (discuss ? "comments" : `reader?page=${page}&layout=${layout}`),
        undefined,
        controller.signal,
      );
      if (!active()) return;
      if (discuss) {
        discussion(stage, data, async (body) => {
          await api(path + "comments", { body });
          if (active()) show(true);
        });
      } else draw(data);
    } catch (e) {
      if (active()) stage.textContent = e.message;
    } finally {
      if (active()) stage.removeAttribute("aria-busy");
    }
  }
  find("#readDoc").onclick = () => show();
  find("#discuss").onclick = () => show(true);
  show();
}
