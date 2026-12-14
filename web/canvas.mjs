export const esc = (s) =>
  String(s ?? "").replace(
    /[&<>"']/g,
    (c) =>
      ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[
        c
      ],
  );
export const types = {
  host: "主機",
  user: "帳號",
  process: "程序",
  path: "檔案 / 物件",
};
export const ops = {
  source: "全部事件",
  path: "路徑包含",
  kind: "事件類型",
  user: "帳號包含",
  host: "主機包含",
  process: "程序包含",
  source_name: "來源名稱包含",
  intersect: "交集",
  union: "聯集",
  context: "同機同帳號時間窗",
};
export const kinds = {
  login: "登入",
  process: "啟動程序",
  access: "存取",
  modify: "修改",
  create: "建立",
  delete: "刪除",
  rename: "重新命名",
  restore: "還原",
  gateway: "閘道",
};
export function graph(events) {
  const map = new Map(),
    edges = new Map();
  for (const e of events) {
    let previous;
    for (const type of Object.keys(types)) {
      if (!e[type]) continue;
      const key = JSON.stringify([
        type,
        type === "process" ? e.host : "",
        e[type],
      ]);
      if (!map.has(key))
        map.set(key, {
          id: map.size + 1,
          type,
          label: e[type],
          host: type === "process" ? e.host : "",
          ids: [],
        });
      const n = map.get(key);
      n.ids.push(e.id);
      if (previous) {
        const pair = previous.id + "-" + n.id;
        if (!edges.has(pair))
          edges.set(pair, { from: previous.id, to: n.id, ids: [] });
        edges.get(pair).ids.push(e.id);
      }
      previous = n;
    }
  }
  const nodes = [];
  Object.keys(types).forEach((type, i) => {
    const list = [...map.values()]
      .filter((n) => n.type === type)
      .sort((a, b) => b.ids.length - a.ids.length)
      .slice(0, 10);
    list.forEach((n, j) => {
      n.x = 24 + i * 226;
      n.y = 42 + j * 103 + Math.max(0, (4 - list.length) * 47);
      nodes.push(n);
    });
  });
  const visible = new Set(nodes.map((n) => n.id));
  return {
    nodes,
    edges: [...edges.values()].filter(
      (e) => visible.has(e.from) && visible.has(e.to),
    ),
    total: map.size,
  };
}

// The HTML nodes and the SVG links share one transform and one coordinate system.
export function board(
  container,
  nodes,
  edges,
  workflow,
  selected,
  onSelect,
  onMove,
) {
  container.innerHTML =
    '<div class="viewport"><div class="world"><svg class="links"></svg></div></div><div class="zoom"><button aria-label="縮小">−</button><button>適合視窗</button><button aria-label="放大">＋</button></div>';
  const viewport = container.querySelector(".viewport"),
    world = container.querySelector(".world"),
    svg = container.querySelector(".links");
  const byId = new Map(nodes.map((n) => [n.id, n]));
  let scale = 1,
    x = 0,
    y = 0,
    active = selected,
    drag;
  function transform() {
    world.style.transform =
      "translate(" + x + "px," + y + "px) scale(" + scale + ")";
  }
  function fit() {
    const width = Math.max(400, ...nodes.map((n) => n.x + 205)),
      height = Math.max(300, ...nodes.map((n) => n.y + 114));
    scale = Math.min(
      1.15,
      viewport.clientWidth / width,
      viewport.clientHeight / height,
    );
    x = (viewport.clientWidth - width * scale) / 2;
    y = (viewport.clientHeight - height * scale) / 2;
    transform();
  }
  function paint() {
    svg.innerHTML =
      '<defs><marker id="arrow" markerWidth="7" markerHeight="7" refX="6" refY="3" orient="auto"><path d="M0 0 L6 3 L0 6Z" fill="#7794aa"/></marker></defs>';
    for (const edge of edges) {
      const a = byId.get(edge.from),
        b = byId.get(edge.to);
      if (!a || !b) continue;
      const left = a.x + 176,
        right = b.x,
        top = a.y + 38,
        bottom = b.y + 38;
      const dx = Math.max(35, Math.abs(right - left) / 2);
      const path = document.createElementNS(
        "http://www.w3.org/2000/svg",
        "path",
      );
      path.setAttribute(
        "d",
        `M${left} ${top} C${left + dx} ${top},${right - dx} ${bottom},${right} ${bottom}`,
      );
      path.setAttribute("marker-end", "url(#arrow)");
      path.setAttribute("fill", "none");
      path.setAttribute(
        "stroke",
        active === a.id || active === b.id ? "#078978" : "#a2b4c8",
      );
      path.setAttribute(
        "stroke-width",
        workflow ? 2.5 : Math.min(5, 1.5 + edge.ids.length / 2),
      );
      svg.append(path);
    }
    world.querySelectorAll(".node").forEach((btn) => {
      const n = byId.get(+btn.dataset.id);
      btn.style.transform = "translate(" + n.x + "px," + n.y + "px)";
      btn.setAttribute("aria-pressed", n.id === active);
    });
  }
  for (const n of nodes) {
    const btn = document.createElement("button");
    btn.className = "node " + (n.type || n.op);
    btn.dataset.id = n.id;
    const label = workflow
      ? ops[n.op]
      : n.label.split(/[\\/]/).at(-1) || n.label;
    const sub = workflow
      ? (n.op === "kind" ? kinds[n.value] : n.value) +
        (n.op === "context" ? " 秒" : "")
      : types[n.type];
    btn.title = workflow ? label : n.label;
    btn.innerHTML =
      "<span>" +
      esc(workflow ? "#" + n.id + " " + sub : sub) +
      "</span><small>" +
      esc(workflow ? (n.count ?? "—") : n.ids.length) +
      " 筆</small><b>" +
      esc(label) +
      "</b>";
    btn.onclick = (event) => {
      if (event.detail !== 0) return;
      active = n.id;
      paint();
      onSelect(n);
    };
    world.append(btn);
  }
  viewport.onpointerdown = (e) => {
    if (e.button !== 0) return;
    const node = byId.get(Number(e.target.closest(".node")?.dataset.id));
    drag = {
      node,
      mx: e.clientX,
      my: e.clientY,
      x: node ? node.x : x,
      y: node ? node.y : y,
    };
    viewport.setPointerCapture(e.pointerId);
  };
  viewport.onpointermove = (e) => {
    if (!drag) return;
    const dx = e.clientX - drag.mx,
      dy = e.clientY - drag.my;
    if (Math.abs(dx) + Math.abs(dy) < 4 && !drag.moved) return;
    drag.moved = true;
    if (drag.node) {
      drag.node.x = Math.min(
        5000,
        Math.max(0, Math.round(drag.x + dx / scale)),
      );
      drag.node.y = Math.min(
        5000,
        Math.max(0, Math.round(drag.y + dy / scale)),
      );
      paint();
    } else {
      x = drag.x + dx;
      y = drag.y + dy;
      transform();
    }
  };
  viewport.onpointerup = () => {
    if (drag?.node) {
      active = drag.node.id;
      paint();
      if (drag.moved) onMove?.(drag.node);
      else onSelect(drag.node);
    }
    drag = null;
  };
  viewport.onpointercancel = () => {
    drag = null;
  };
  const zoom = (f) => {
    const next = Math.max(0.1, Math.min(2.4, scale * f));
    x =
      ((x - viewport.clientWidth / 2) * next) / scale +
      viewport.clientWidth / 2;
    y =
      ((y - viewport.clientHeight / 2) * next) / scale +
      viewport.clientHeight / 2;
    scale = next;
    transform();
  };
  const controls = container.querySelectorAll(".zoom button");
  controls[0].onclick = () => zoom(0.8);
  controls[1].onclick = fit;
  controls[2].onclick = () => zoom(1.25);
  paint();
  fit();
}
