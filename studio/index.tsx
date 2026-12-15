import { createRoot } from "react-dom/client";
import { useState, useEffect, useRef } from "react";
import { ReactFlowProvider } from "@xyflow/react";
import {
  ArrowLeft,
  Workflow,
  Undo2,
  Redo2,
  Network,
  Download,
  Upload,
  Save,
  Check,
  Play,
} from "lucide-react";
import "@xyflow/react/dist/style.css";
import "./studio.css";
import { Board } from "./Canvas";
import { Timeline, Monitor, download } from "./Monitor";
import {
  layout,
  examples,
  createEditor,
  defaults,
  type Graph,
  type Catalog,
  type Host,
  type Trace,
  type Step,
} from "./graph";
const labels: Record<string, string> = {
  private: "個人",
  submitted: "待審",
  shared: "部門",
  rejected: "已退回",
};
function Studio({
  api,
  workspace,
  close,
  quick,
  useEditor,
}: Host & { useEditor: ReturnType<typeof createEditor> }) {
  const { graph: g, version, edit, past, future, travel } = useEditor();
  const [catalog, load] = useState<Catalog>({
    registry: {},
    versions: [],
    bindings: [],
  });
  const [selected, select] = useState("n2"),
    [tab, switchTo] = useState(
      workspace.role === "employee" ? "快速編輯" : "執行與簽核",
    ),
    [prompt, ask] = useState(""),
    [msg, note] = useState(""),
    [busy, lock] = useState(false);
  const [trace, track] = useState<Trace[]>([]),
    [excerpt, preview] = useState(""),
    [targets, choose] = useState<number[]>([]),
    [due, schedule] = useState("");
  const importFile = useRef<HTMLInputElement>(null);
  const quickBox = useRef<HTMLDivElement>(null);
  const { registry: defs, versions, bindings } = catalog;
  const v = versions.find((x) => x.id === version);
  const current =
    v && JSON.stringify(v.spec) === JSON.stringify(g) ? v : undefined;
  const url = "studio/versions/" + current?.id;
  const employee = workspace.role === "employee";
  const files = workspace.documents.filter(
    (d) => d.owner === workspace.user && !d.held && !d.locked && d.canRead,
  );
  const chosen = files
    .filter((d) => targets.includes(d.id))
    .map((d) => ({ doc: d.id, version: d.version }));
  const n = g.nodes.find((x) => x.id === selected);
  const info = n && defs[n.kind];
  const refresh = async () => {
    const cat: Catalog = await api("studio/catalog");
    load(cat);
    return cat;
  };
  const task = async (fn: () => Promise<unknown>) => {
    lock(true);
    note("");
    try {
      await fn();
    } catch (e) {
      note((e as Error).message);
    } finally {
      lock(false);
    }
  };
  useEffect(() => {
    task(refresh);
    if (employee && quickBox.current) {
      const box = quickBox.current;
      quick(box, async (graph, doc) => {
        const placed = layout(graph);
        await api("studio/check", placed);
        open(placed);
        choose(doc ? [doc] : []);
        note("已帶入步驟與分級規則，儲存版本後即可試跑。");
      }).catch((e) => {
        box.textContent = e.message;
      });
    }
  }, []);
  function change(graph: Graph, id?: number | null, t: Trace[] = []) {
    edit(graph, id);
    note("");
    track(t);
    preview("");
  }
  function open(graph: Graph, id: number | null = null, t: Trace[] = []) {
    change(graph, id, t);
    select("");
    switchTo("設計");
  }
  function alter(step: Partial<Step>) {
    change({
      ...g,
      nodes: g.nodes.map((x) => (x === n ? { ...x, ...step } : x)),
    });
  }
  function undo(delta: number) {
    travel(delta);
    track([]);
    preview("");
    note("");
  }
  function trial(target: { doc: number; version: number }) {
    return task(async () => {
      track([]);
      preview("");
      const r = await api(url + "/preview", target);
      track(r.timeline);
      preview(r.excerpt);
      note("試跑完成 · " + defs[r.terminal].label + " · " + r.size + " B");
    });
  }
  async function save(share = false) {
    const result = await api("studio/versions", {
      graph: g,
      parent: v?.canReview ? null : version,
      share,
    });
    const cat = await refresh();
    const saved = cat.versions.find((x) => x.id === result.id)!;
    open(saved.spec, result.id);
    note((share ? "已送交審核" : "已儲存版本") + " #" + result.id);
  }
  const source = g.nodes.find((x) => defs[x.kind]?.family === "source");
  const bound = current && bindings.includes(current.id);
  const transform = async (action: string, approve: boolean) => {
    await api(url + "/" + action, { approve });
    await refresh();
    note("設定已更新");
  };
  const exit = () => {
    if (
      (!quickBox.current?.dataset.dirty && (!past.length || current)) ||
      confirm("尚未儲存的編輯將會遺失，確定離開？")
    )
      close();
  };
  return (
    <div className="wf">
      <div className="mast">
        <button onClick={exit}>
          <ArrowLeft size={16} />
          工作區
        </button>
        <b>
          <Workflow size={20} />
          流程設計中心
        </b>
        <div className="tabs">
          {[
            ...(employee ? ["快速編輯"] : []),
            "設計",
            ...(employee ? ["試跑與執行"] : []),
            "執行與簽核",
          ].map((s) => (
            <button
              key={s}
              aria-pressed={s === tab}
              onClick={() => switchTo(s)}
            >
              {s === "設計" ? "進階畫布" : s}
            </button>
          ))}
        </div>
        <span>{workspace.user}</span>
      </div>
      {msg && (
        <div role="status" className="notice" onClick={() => note("")}>
          {msg}　×
        </div>
      )}
      {employee && (
        <div className="quick" ref={quickBox} hidden={tab !== "快速編輯"} />
      )}
      {tab !== "快速編輯" && Object.keys(defs).length > 0 && (
        <>
          {tab === "執行與簽核" ? (
            <Monitor
              api={api}
              defs={defs}
              show={(id, t, spec) => {
                const original = versions.find((x) => x.id === id);
                if (original) open(original.spec, id, t);
                else if (spec) open(spec, null, t);
                else note("此版本已無法檢視");
              }}
            />
          ) : (
            <>
              <div className="bar">
                <input
                  aria-label="流程名稱"
                  value={g.name}
                  maxLength={60}
                  onChange={(e) => change({ ...g, name: e.target.value })}
                />
                <span>
                  {current
                    ? "#" + current.id + " " + labels[current.state]
                    : "草稿"}
                </span>
                <button
                  title="復原"
                  disabled={!past.length}
                  onClick={() => undo(-1)}
                >
                  <Undo2 />
                </button>
                <button
                  title="重做"
                  disabled={!future.length}
                  onClick={() => undo(1)}
                >
                  <Redo2 />
                </button>
                <button title="自動排版" onClick={() => change(layout(g))}>
                  <Network />
                </button>
                <button
                  title="匯出流程 JSON"
                  onClick={() => download("workflow", g)}
                >
                  <Download />
                </button>
                <button
                  title="匯入流程 JSON"
                  onClick={() => importFile.current?.click()}
                >
                  <Upload />
                </button>
                <input
                  hidden
                  ref={importFile}
                  type="file"
                  accept=".json"
                  onChange={(e) => {
                    const f = e.target.files?.[0];
                    e.target.value = "";
                    if (f)
                      task(async () => {
                        if (f.size > 256000) throw Error("檔案過大");
                        const graph = JSON.parse(await f.text());
                        await api("studio/check", graph);
                        open(graph);
                      });
                  }}
                />
                <button
                  onClick={() =>
                    task(async () => {
                      const r = await api("studio/check", g);
                      note(
                        "驗證通過　" +
                          g.nodes.length +
                          " 個節點 · " +
                          r.waves.length +
                          " 個執行階段",
                      );
                    })
                  }
                >
                  <Check />
                  驗證
                </button>
                <button className="primary" onClick={() => task(() => save())}>
                  <Save />
                  儲存版本
                </button>
              </div>
              <div className="work">
                <ReactFlowProvider>
                  <Board
                    graph={g}
                    edit={change}
                    selected={selected}
                    select={select}
                    defs={defs}
                    trace={trace}
                    onFile={(id) => {
                      const file = files.find((d) => d.id === id);
                      if (!file || !current) return;
                      choose([id]);
                      trial({ doc: id, version: file.version });
                      switchTo("試跑與執行");
                    }}
                  />
                </ReactFlowProvider>
                <div className="inspector">
                  {tab === "設計" ? (
                    <>
                      <div className="cap">
                        <b>流程版本</b>
                        <button onClick={() => task(refresh)}>更新</button>
                      </div>
                      <select
                        aria-label="範本與版本"
                        value={current?.id ?? ""}
                        onChange={(e) => {
                          const s = e.target.value;
                          if (s.startsWith("t")) open(examples[+s.slice(1)]);
                          else {
                            const x = versions.find((v) => v.id === +s);
                            if (x) open(x.spec, x.id);
                          }
                        }}
                      >
                        <option value="">載入範本或已存版本</option>
                        <optgroup label="內建範本">
                          {examples.map((e, i) => (
                            <option key={i} value={"t" + i}>
                              {e.name}
                            </option>
                          ))}
                        </optgroup>
                        <optgroup label="歷史版本">
                          {versions.map((v) => (
                            <option key={v.id} value={v.id}>
                              #{v.id} {labels[v.state]} · {v.spec.name} ·{" "}
                              {v.owner}
                            </option>
                          ))}
                        </optgroup>
                      </select>
                      {current && (
                        <p>
                          作者 {current.owner}　
                          {current.parent && "來源 #" + current.parent}　
                          {current.digest.slice(0, 12)}
                        </p>
                      )}
                      <div className="row">
                        {current?.canReview ? (
                          <>
                            <button
                              onClick={() =>
                                task(() => transform("decision", true))
                              }
                            >
                              核准部門共用
                            </button>
                            <button
                              onClick={() =>
                                task(() => transform("decision", false))
                              }
                            >
                              退回
                            </button>
                          </>
                        ) : (
                          <button onClick={() => task(() => save(true))}>
                            另存並送審共用
                          </button>
                        )}
                        {employee && (
                          <button onClick={() => switchTo("試跑與執行")}>
                            <Play />
                            試跑
                          </button>
                        )}
                      </div>
                      <hr />
                      <div className="cap">
                        <b>節點設定</b>
                        <span>{n?.id}</span>
                      </div>
                      {info && n ? (
                        <>
                          <label>
                            功能模組
                            <select
                              aria-label="功能模組"
                              value={n.kind}
                              onChange={(e) =>
                                alter({
                                  kind: e.target.value,
                                  arg: defaults[e.target.value] || "",
                                  value: "",
                                })
                              }
                            >
                              {Object.entries(defs).map(([k, d]) => (
                                <option key={k} value={k}>
                                  {d.label}
                                </option>
                              ))}
                            </select>
                          </label>
                          {info.fields.map((label, i) => (
                            <label key={label}>
                              {label}
                              <input
                                maxLength={i ? 200 : 100}
                                value={i ? n.value : n.arg}
                                onChange={(e) =>
                                  alter(
                                    i
                                      ? { value: e.target.value }
                                      : { arg: e.target.value },
                                  )
                                }
                              />
                            </label>
                          ))}
                          <p>
                            {
                              {
                                branch: "分別連接「是」和「否」兩個出口。",
                                gate: "執行時暫停，由符合資格的另一人審核。",
                                sink: "這是終點。每次執行只能抵達一個終點。",
                                source: "事件須在試跑與執行頁完成綁定。",
                                process: "在上一路徑的結果上處理文件。",
                                control: "可在畫布調整輸入與輸出路徑。",
                              }[info.family]
                            }
                          </p>
                          <div className="row">
                            <button
                              onClick={() => {
                                const copy = {
                                  ...n,
                                  id:
                                    "s" +
                                    Math.random().toString(36).slice(2, 7),
                                  x: n.x + 245,
                                };
                                change({ ...g, nodes: [...g.nodes, copy] });
                                select(copy.id);
                              }}
                            >
                              複製
                            </button>
                            <button
                              onClick={() => {
                                change({
                                  ...g,
                                  nodes: g.nodes.filter((s) => s !== n),
                                  edges: g.edges.filter(
                                    (e) =>
                                      e.source !== n.id && e.target !== n.id,
                                  ),
                                });
                                select("");
                              }}
                            >
                              移除節點
                            </button>
                          </div>
                        </>
                      ) : (
                        <p>
                          點選節點可編輯參數。從下方圓點拉到下一個節點上方，建立連線。
                        </p>
                      )}
                      <hr />
                      <b>以文字建立草稿</b>
                      <input
                        aria-label="描述流程"
                        placeholder="遮罩個資後交由主管覆核"
                        value={prompt}
                        maxLength={160}
                        onChange={(e) => ask(e.target.value)}
                      />
                      <button
                        disabled={!prompt.trim()}
                        onClick={() =>
                          task(async () => {
                            const r = await api("studio/plan", {
                              question: prompt,
                            });
                            open(layout(r.graph));
                            note(
                              r.mode === "rules"
                                ? "已依關鍵字建立草稿"
                                : "已由本機模型建立草稿",
                            );
                          })
                        }
                      >
                        建立草稿
                      </button>
                    </>
                  ) : (
                    <>
                      <div className="cap">
                        <b>試跑與執行</b>
                        <span>{chosen.length} 份文件</span>
                      </div>
                      {!current ? (
                        <p>請先儲存版本，再選擇文件。</p>
                      ) : (
                        <>
                          {source?.kind !== "manual" && (
                            <button
                              onClick={() =>
                                task(() => transform("binding", !bound))
                              }
                            >
                              {bound ? "解除綁定" : "啟用事件觸發"}
                            </button>
                          )}
                          <p>
                            拖一份文件到畫布立即試跑。勾選多份可批次執行，預覽只處理第一份。
                          </p>
                          {!files.length && <p>請先回工作區上傳可編輯文件。</p>}
                          {files.map((d) => (
                            <label
                              className="doc"
                              draggable
                              onDragStart={(e) =>
                                e.dataTransfer.setData(
                                  "application/document",
                                  String(d.id),
                                )
                              }
                              key={d.id}
                            >
                              <input
                                type="checkbox"
                                checked={targets.includes(d.id)}
                                onChange={(e) =>
                                  choose(
                                    e.target.checked
                                      ? [...targets, d.id]
                                      : targets.filter((id) => id !== d.id),
                                  )
                                }
                              />
                              {d.name} · v{d.version}
                            </label>
                          ))}
                          <label>
                            預約時間，留空立即執行
                            <input
                              type="datetime-local"
                              value={due}
                              onChange={(e) => schedule(e.target.value)}
                            />
                          </label>
                          <div className="row">
                            <button
                              disabled={!chosen.length}
                              onClick={() => trial(chosen[0])}
                            >
                              預覽結果
                            </button>
                            <button
                              disabled={!chosen.length}
                              className="primary"
                              onClick={() =>
                                task(async () => {
                                  if (
                                    !confirm(
                                      "以版本 #" +
                                        current.id +
                                        " 執行 " +
                                        chosen.length +
                                        " 份文件？",
                                    )
                                  )
                                    return;
                                  await api(url + "/start", {
                                    targets: chosen,
                                    due: due
                                      ? Math.floor(Date.parse(due) / 1000)
                                      : null,
                                  });
                                  switchTo("執行與簽核");
                                })
                              }
                            >
                              建立工作
                            </button>
                          </div>
                          {excerpt && (
                            <>
                              <b>遮罩結果節錄</b>
                              <pre>{excerpt}</pre>
                            </>
                          )}
                        </>
                      )}
                    </>
                  )}
                  {trace.length > 0 && (
                    <>
                      <hr />
                      <b>節點執行紀錄</b>
                      <Timeline trace={trace} defs={defs} />
                    </>
                  )}
                </div>
              </div>
            </>
          )}
        </>
      )}
      {busy && <div className="blocking">處理中…</div>}
    </div>
  );
}
export function openStudio(host: Host) {
  const container = document.createElement("div");
  document.body.append(container);
  const root = createRoot(container);
  root.render(<Studio {...host} useEditor={createEditor()} />);
  return () => {
    root.unmount();
    container.remove();
  };
}
