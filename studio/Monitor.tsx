import { useState, useEffect } from "react";
import type { Host, Trace, Run, Definition, Graph } from "./graph";
export function download(name: string, value: unknown) {
  const a = document.createElement("a");
  a.href = URL.createObjectURL(
    new Blob([JSON.stringify(value, null, 2)], { type: "application/json" }),
  );
  a.download = name + ".json";
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 2000);
}
const states: Record<string, string> = {
  done: "完成",
  skipped: "略過",
  waiting: "待簽核",
  requires_review: "需簽核",
  delayed: "延後",
  completed: "已完成",
  queued: "排隊中",
  review: "等待中",
  running: "執行中",
  cancelled: "已取消",
  failed: "失敗",
};
export function Timeline({
  trace,
  defs,
}: {
  trace: Trace[];
  defs: Record<string, Definition>;
}) {
  return (
    <div>
      {trace.map((t) => (
        <details key={t.id} className="point" data-status={t.status}>
          <summary>
            {t.id} · {defs[t.kind]?.label}　{states[t.status]}{" "}
            <small>{t.ms != null && t.ms + " ms"}</small>
          </summary>
          <p>來源 {t.inputs.join(" / ") || "原始版本"}</p>
          <pre>{t.error || JSON.stringify(t.details, null, 2)}</pre>
        </details>
      ))}
    </div>
  );
}
export function Monitor({
  api,
  defs,
  show,
}: {
  api: Host["api"];
  defs: Record<string, Definition>;
  show: (id: number, t: Trace[], spec?: Graph) => void;
}) {
  const [runs, set] = useState<Run[]>([]),
    [error, fail] = useState(""),
    [filter, choose] = useState(""),
    [live, status] = useState("同步中");
  useEffect(() => {
    const c = new AbortController();
    async function watch() {
      while (!c.signal.aborted) {
        try {
          const res: Response = await api("studio/events", undefined, c.signal);
          const reader = res.body!.getReader();
          while (!c.signal.aborted) {
            const { done } = await reader.read();
            if (done) break;
            set(await api("studio/runs", undefined, c.signal));
            status("即時更新");
          }
        } catch (e) {
          if (c.signal.aborted) return;
          status("定時更新");
          try {
            set(await api("studio/runs", undefined, c.signal));
          } catch (e) {
            fail((e as Error).message);
            return;
          }
        }
        await new Promise((r) => setTimeout(r, 1800));
      }
    }
    watch();
    return () => c.abort();
  }, [api]);
  async function action(r: Run, action: string) {
    fail("");
    try {
      if (action === "report") {
        download(
          "workflow-" + r.job,
          await api("studio/runs/" + r.job + "/report"),
        );
        return;
      }
      await api("studio/runs/" + r.job + "/action", {
        action,
        node: r.waiting.node || "",
        fingerprint: r.waiting.fingerprint || "",
      });
      set(await api("studio/runs"));
    } catch (e) {
      fail((e as Error).message);
    }
  }
  return (
    <div className="monitor">
      <div className="cap">
        <b>執行與簽核　{runs.length}</b>
        <span>{live}</span>
      </div>
      <div className="row">
        {["", "review", "queued", "completed", "failed", "cancelled"].map(
          (s) => (
            <button
              key={s}
              aria-pressed={s === filter}
              onClick={() => choose(s)}
            >
              {states[s] || "全部"}{" "}
              {runs.filter((r) => !s || s === r.state).length}
            </button>
          ),
        )}
      </div>
      {error && <p role="alert">{error}</p>}
      {!runs.length && <p>目前沒有工作或待辦簽核。</p>}
      {runs
        .filter((r) => !filter || filter === r.state)
        .map((r) => (
          <div className="job" key={r.job}>
            <div className="cap">
              <b>
                #{r.job}　{r.name}　<span>流程 #{r.flow}</span>
              </b>
              <strong>{r.waiting.paused ? "已暫停" : states[r.state]}</strong>
            </div>
            <p>
              {r.actor}　文件 #{r.doc} · v{r.version}　排程{" "}
              {new Date(r.due * 1000).toLocaleString()}　{r.result}{" "}
              {r.delivery && "外部通知 · " + r.delivery}
            </p>
            {r.waiting.roles && (
              <p>
                等待 {r.waiting.roles.join(" / ")}　關卡 {r.waiting.node}
              </p>
            )}
            {r.votes.map((v, i) => (
              <p key={i}>
                {v.node} · {v.actor} {v.action === "approve" ? "核准" : "退回"}
              </p>
            ))}
            <div className="row">
              <button onClick={() => show(r.flow, r.timeline, r.spec)}>
                檢視流程圖
              </button>
              {r.canReview ? (
                <>
                  <button
                    className="primary"
                    onClick={() => action(r, "approve")}
                  >
                    核准關卡
                  </button>
                  <button onClick={() => action(r, "reject")}>退回</button>
                </>
              ) : ["review", "queued", "running"].includes(r.state) ? (
                <>
                  {r.waiting.paused && (
                    <button onClick={() => action(r, "resume")}>繼續</button>
                  )}
                  {r.state === "queued" && (
                    <button onClick={() => action(r, "pause")}>暫停</button>
                  )}
                  <button onClick={() => action(r, "cancel")}>取消工作</button>
                </>
              ) : (
                <button onClick={() => action(r, "report")}>
                  下載簽章報告
                </button>
              )}
            </div>
            <Timeline trace={r.timeline} defs={defs} />
          </div>
        ))}
    </div>
  );
}
