import { useState } from "react";
import { Check, DatabaseBackup, Download, Hand, KeyRound, Link2, type LucideIcon, Moon, Pencil, Plus, Send, ShieldAlert, TriangleAlert, Undo2, UserCheck } from "lucide-react";
import { request, type S } from "../api";
import { actionName, resultName } from "../events";
import { useChanges } from "../live";
import { type Step, Strip, Trail } from "../Trail";
import { Dialog, Field, Icon, LevelMark, levelName, Link, Loading, Problem, Switch, text, useAction, useData, useMore, when } from "../ui";
import { Crumb } from "./Retention";

type One = S<"CaseView">;
type Terms = S<"PolicyTerms">;
type Policy = S<"PolicyView">;

const Views = ({ on }: { on: "cases" | "policies" }) => (
  <Switch
    label="資安"
    items={[
      { name: "案件", href: "/admin/security", current: on === "cases" },
      { name: "分級規則", href: "/admin/security/policies", current: on === "policies" },
    ]}
  />
);

export function Security({ me, view, id }: { me: S<"MeView">; view?: string; id?: string }) {
  if (view === "policies") return <Policies me={me} />;
  if (view === "cases" && id) return <OneCase key={id} id={id} me={me} />;
  return <Cases />;
}

const KINDS: Record<S<"CaseKind">, { name: string; icon: LucideIcon; count: string }> = {
  BulkDownloads: { name: "短時間大量取得文件", icon: Download, count: "份" },
  NightDownloads: { name: "深夜取得機密文件", icon: Moon, count: "份" },
  SignInGuessing: { name: "反覆猜測密碼", icon: KeyRound, count: "次" },
  AuditChain: { name: "稽核紀錄和校驗鏈不符", icon: Link2, count: "處" },
  BackupLate: { name: "超過一小時沒有成功備份", icon: DatabaseBackup, count: "次" },
};
const STATES: Record<S<"CaseState">, { name: string; icon: LucideIcon; tone: string }> = {
  Open: { name: "開啟", icon: ShieldAlert, tone: "red" },
  Review: { name: "等候複核", icon: UserCheck, tone: "gold" },
  Closed: { name: "已結案", icon: Check, tone: "" },
};
const State = ({ of }: { of: S<"CaseState"> }) => (
  <span className={`mark ${STATES[of].tone}`}>
    <Icon of={STATES[of].icon} />
    {STATES[of].name}
  </span>
);
const count = (c: One) => `${c.count} ${KINDS[c.kind].count}`;

function Cases() {
  const list = useMore<One, S<"PageOfCaseView">>("/api/security/cases", (c) => c.id);
  useChanges(list.reload);
  return (
    <main>
      <h1 tabIndex={-1}>資安</h1>
      <Views on="cases" />
      <p className="quiet">平台發現異常時會自動立案。結案要兩個人：一人寫結論，另一人複核。</p>
      {!list.items ? (
        <Loading error={list.error} />
      ) : list.items.length ? (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>發生什麼事</th>
                <th className="wide">次數</th>
                <th className="wide">最近一次</th>
                <th className="wide">處理人</th>
                <th>狀態</th>
              </tr>
            </thead>
            <tbody>
              {list.items.map((c) => (
                <tr key={c.id}>
                  <td className="name">
                    <span className="pick">
                      <span className="tile">
                        <Icon of={KINDS[c.kind].icon} />
                      </span>
                      <span>
                        <Link href={`/admin/security/cases/${c.id}`}>{KINDS[c.kind].name}</Link>
                        <small>
                          案件 {c.number}
                          {c.subject && `，${c.subject.name}`}
                        </small>
                      </span>
                    </span>
                  </td>
                  <td className="wide">{count(c)}</td>
                  <td className="wide">{when(c.lastAt)}</td>
                  <td className={`wide ${c.owner ? "" : "quiet"}`}>{c.owner?.name ?? "還沒有人接手"}</td>
                  <td>
                    <State of={c.state} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="quiet">目前沒有案件。平台每分鐘檢查一次大量取得文件、深夜取得機密文件和密碼猜測。</p>
      )}
      {list.items && <Problem error={list.error} />}
      {list.more && (
        <button type="button" className="more" disabled={list.busy} onClick={list.more}>
          載入更多
        </button>
      )}
    </main>
  );
}

const STEPS: Record<S<"CaseStep">, string> = { Note: "處理紀錄", Taken: "接手", Concluded: "結論", Returned: "退回調查", Closed: "同意結案" };

function progress({ case: c, notes, canReview }: S<"CaseDetail">): Step[] {
  const past = notes.map((n): Step => ({ state: n.step === "Returned" ? "back" : "done", name: STEPS[n.step], lines: [{ who: n.person, note: when(n.at), comment: n.step === "Taken" ? undefined : n.text }] }));
  const next: Step[] = [];
  if (c.state === "Open") {
    if (!c.owner) next.push({ state: "now", name: "接手", lines: [{ who: "還沒有人接手", note: "接手後由你負責調查" }] });
    next.push({ state: c.owner ? "now" : "wait", name: "結論", lines: [{ who: c.owner?.name ?? "處理人", note: "說明原因與處置" }] });
  }
  if (c.state !== "Closed")
    next.push({
      state: c.state === "Review" ? "now" : "wait",
      name: "複核",
      lines: [c.state === "Review" ? { who: canReview ? "輪到你" : "等另一位資安或稽核人員複核" } : { who: "另一位資安或稽核人員", note: "同意後結案" }],
    });
  return [{ state: "done", name: "平台立案", lines: [{ who: when(c.openedAt) }] }, ...past, ...next];
}

function OneCase({ id, me }: { id: string; me: S<"MeView"> }) {
  const path = `/api/security/cases/${id}`;
  const { data, error, reload } = useData<S<"CaseDetail">>(path);
  useChanges(reload);
  const act = useAction();
  const [note, setNote] = useState("");
  const send = (step: string, body: object) => void act.run(() => request("POST", `${path}/${step}`, body).then(() => (setNote(""), reload())));
  if (!data)
    return (
      <main>
        <Crumb href="/admin/security" name="資安案件" />
        {error?.status === 404 ? <h1 tabIndex={-1}>找不到這個案件</h1> : <Loading error={error} />}
      </main>
    );
  const c = data.case;
  const writes = c.state === "Open" && !!c.owner;
  return (
    <main>
      <Crumb href="/admin/security" name="資安案件" />
      <header className="place">
        <h1 tabIndex={-1}>
          {c.subject?.name}
          {KINDS[c.kind].name}
        </h1>
        {c.state === "Open" && c.owner?.id !== me.id && (
          <button type="button" className={c.owner ? undefined : "primary"} disabled={act.busy} onClick={() => void act.run(() => request("POST", `${path}/take`).then(reload))}>
            <Icon of={Hand} />
            {c.owner ? "改由我處理" : "接手處理"}
          </button>
        )}
      </header>
      <div className="open">
        <section className="related">
          {c.kind === "AuditChain" || c.kind === "BackupLate" ? (
            <>
              <h2>{c.kind === "AuditChain" ? "核對時發現的問題" : "備份狀況"}</h2>
              <ul className="panel found">
                {c.detail?.split("\n").map((line) => (
                  <li key={line}>{line}</li>
                ))}
              </ul>
              {c.kind === "AuditChain" && c.count > (c.detail?.split("\n").length ?? 0) && <p className="quiet">這裡只列出其中一部分。伺服器的 verify-audit 指令會列出全部。</p>}
            </>
          ) : (
            <>
              <h2>相關紀錄</h2>
              {data.events.length ? (
                <div className="panel">
                  <table>
                    <thead>
                      <tr>
                        <th>時間</th>
                        <th>動作</th>
                        <th className="wide">文件</th>
                        <th>結果</th>
                      </tr>
                    </thead>
                    <tbody>
                      {data.events.map((e) => (
                        <tr key={e.id}>
                          <td>{when(e.at)}</td>
                          <td>{actionName(e.action)}</td>
                          <td className="wide">
                            {e.documentName}
                            {e.versionNumber && ` v${e.versionNumber}`}
                          </td>
                          <td>{resultName(e.result)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              ) : (
                <p className="quiet">沒有相關紀錄。</p>
              )}
              {data.events.length === 100 && <p className="quiet">只顯示最近 100 筆。完整紀錄請到「稽核」查詢。</p>}
            </>
          )}
        </section>
        <aside aria-label="案件資訊">
          <dl>
            <dt>案件</dt>
            <dd>{c.number}</dd>
            <dt>狀態</dt>
            <dd>
              <State of={c.state} />
            </dd>
            <dt>次數</dt>
            <dd>{count(c)}</dd>
            <dt>期間</dt>
            <dd>
              {when(c.openedAt)} 立案，最近一次 {when(c.lastAt)}
            </dd>
            <dt>處理人</dt>
            <dd>{c.owner?.name ?? "還沒有人接手"}</dd>
          </dl>
          <hr />
          <Trail steps={progress(data)} label="處理進度" />
          {(writes || data.canReview) && (
            <div className="stack">
              <Field label={writes ? "處理紀錄" : "複核意見"}>
                <textarea rows={3} maxLength={1000} value={note} onChange={(e) => setNote(e.target.value)} />
              </Field>
              <div className="line">
                {writes ? (
                  <>
                    <button type="button" disabled={act.busy || !note.trim()} onClick={() => send("notes", { note })}>
                      <Icon of={Plus} />
                      加入紀錄
                    </button>
                    <button type="button" className="primary" disabled={act.busy || !note.trim()} onClick={() => send("conclude", { note })}>
                      <Icon of={Send} />
                      寫結論送複核
                    </button>
                  </>
                ) : (
                  <>
                    <button type="button" className="danger" disabled={act.busy || !note.trim()} onClick={() => send("review", { approve: false, note })}>
                      <Icon of={Undo2} />
                      退回調查
                    </button>
                    <button type="button" className="primary" disabled={act.busy || !note.trim()} onClick={() => send("review", { approve: true, note })}>
                      <Icon of={Check} />
                      同意結案
                    </button>
                  </>
                )}
              </div>
            </div>
          )}
          <Problem error={act.error} />
        </aside>
      </div>
    </main>
  );
}

const RULES: Record<S<"DownloadRule">, string> = { Direct: "直接下載", Purpose: "填寫用途後下載", Approval: "簽核後下載", None: "不能下載" } as Record<S<"DownloadRule">, string>;
const hour = (h: number) => `${h}:00`;
const night = (t: Terms) => `${hour(t.nightFrom)} 至 ${hour(t.nightTo)}`;
/** Each rule as a sentence, so that a change can be shown as before and after. */
const LINES: [string, (t: Terms) => string][] = [
  [levelName("L1"), (t) => RULES[t.l1]],
  [levelName("L2"), (t) => RULES[t.l2]],
  [levelName("L3"), (t) => RULES[t.l3]],
  ["核准後可下載", (t) => `${t.downloadMinutes} 分鐘`],
  ["大量下載", (t) => `1 小時超過 ${t.bulkDownloads} 份`],
  ["深夜", night],
];
const changes = (before: Terms, after: Terms) => LINES.map(([name, say]) => ({ name, before: say(before), after: say(after) })).filter((l) => l.before !== l.after);

function Policies({ me }: { me: S<"MeView"> }) {
  const { data, error, reload } = useData<S<"PoliciesView">>("/api/security/policies");
  useChanges(reload);
  const [dialog, setDialog] = useState<"new" | "approve" | "reject">();
  const close = () => setDialog(undefined);
  const pending = data?.history.find((p) => p.state === "Proposed");
  const decided = data?.history.filter((p) => p.state !== "Proposed") ?? [];
  /** What counted when this one was proposed. */
  const base = (p: Policy) => decided.find((x) => x.revision < p.revision && (x.state === "Active" || x.state === "Superseded"))?.terms ?? data!.initial;
  return (
    <main>
      <header className="place">
        <h1 tabIndex={-1}>資安</h1>
        {data && !pending && me.duties.includes("Security") && (
          <button type="button" className="primary" onClick={() => setDialog("new")}>
            <Icon of={Pencil} />
            提出修改
          </button>
        )}
      </header>
      <Views on="policies" />
      {!data ? (
        <Loading error={error} />
      ) : (
        <>
          {pending && (
            <section className="proposal" aria-label="等候核准的修改">
              <p>
                <Icon of={UserCheck} />
                <strong>
                  {pending.proposedBy}提出第 {pending.revision} 版，等另一位資安或稽核人員核准
                </strong>
              </p>
              <dl>
                {changes(data.current, pending.terms).map((l) => (
                  <div key={l.name}>
                    <dt>{l.name}</dt>
                    <dd>
                      <del>{l.before}</del> <ins>{l.after}</ins>
                    </dd>
                  </div>
                ))}
                <div>
                  <dt>原因</dt>
                  <dd className="said">{pending.reason}</dd>
                </div>
              </dl>
              {pending.canDecide && (
                <div className="line">
                  <button type="button" className="danger" onClick={() => setDialog("reject")}>
                    <Icon of={Undo2} />
                    退回
                  </button>
                  <button type="button" className="primary" onClick={() => setDialog("approve")}>
                    <Icon of={Check} />
                    核准並立即生效
                  </button>
                </div>
              )}
            </section>
          )}
          <div className="boxes">
            <section>
              <h2>下載</h2>
              <ul className="rules">
                {(["L1", "L2", "L3", "L4", "L5"] as const).map((l, i) => (
                  <li key={l}>
                    <LevelMark level={l} />
                    <strong>{i < 3 ? RULES[data.current[(["l1", "l2", "l3"] as const)[i]!]] : l === "L4" ? "簽核後下載" : "不收件"}</strong>
                    {i > 2 && <small>固定規則</small>}
                  </li>
                ))}
              </ul>
            </section>
            <section>
              <h2>限制與警示</h2>
              <dl>
                <dt>核准後可下載</dt>
                <dd>{data.current.downloadMinutes} 分鐘內，一次</dd>
                <dt>大量下載</dt>
                <dd>1 小時超過 {data.current.bulkDownloads} 份就立案</dd>
                <dt>深夜下載</dt>
                <dd>{night(data.current)} 下載 L3 以上就立案</dd>
              </dl>
            </section>
          </div>
          <section>
            <h2>修改紀錄</h2>
            {decided.length ? (
              <div className="panel">
                <table>
                  <thead>
                    <tr>
                      <th>版次</th>
                      <th>內容</th>
                      <th className="wide">提出</th>
                      <th>決定</th>
                    </tr>
                  </thead>
                  <tbody>
                    {decided.map((p) => (
                      <tr key={p.revision}>
                        <td>第 {p.revision} 版</td>
                        <td>
                          {changes(base(p), p.terms).map((l) => (
                            <span key={l.name} className="change">
                              {l.name}由{l.before}改為{l.after}
                            </span>
                          ))}
                        </td>
                        <td className="wide">
                          {p.proposedBy}
                          <small>
                            {when(p.proposedAt, true)}，{p.reason}
                          </small>
                        </td>
                        <td>
                          {p.decidedBy}
                          {p.state === "Rejected" ? "退回" : "核准"}
                          <small>
                            {p.decidedAt && when(p.decidedAt, true)}
                            {p.note && `，${p.note}`}
                          </small>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            ) : (
              <p className="quiet">還沒有修改過，目前是平台預設的規則。</p>
            )}
          </section>
          {dialog === "new" && <Propose now={data.current} onClose={close} onDone={reload} />}
          {pending && (dialog === "approve" || dialog === "reject") && <Decide of={pending} approve={dialog === "approve"} onClose={close} onDone={reload} />}
        </>
      )}
    </main>
  );
}

function Propose({ now, onClose, onDone }: { now: Terms; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const rule = (name: "l1" | "l2" | "l3", level: "L1" | "L2" | "L3") => (
    <Field label={levelName(level)}>
      <select name={name} defaultValue={now[name]}>
        {(["Direct", "Purpose", "Approval"] as const).map((r) => (
          <option key={r} value={r}>
            {RULES[r]}
          </option>
        ))}
      </select>
    </Field>
  );
  const clock = (name: "nightFrom" | "nightTo", label: string) => (
    <Field label={label}>
      <select name={name} defaultValue={now[name]}>
        {Array.from({ length: 24 }, (_, h) => (
          <option key={h} value={h}>
            {hour(h)}
          </option>
        ))}
      </select>
    </Field>
  );
  return (
    <Dialog title="提出分級規則的修改" wide onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          const number = (name: string) => Number(text(form, name));
          const terms = {
            ...{ l1: text(form, "l1"), l2: text(form, "l2"), l3: text(form, "l3") },
            ...{ downloadMinutes: number("minutes"), bulkDownloads: number("bulk"), nightFrom: number("nightFrom"), nightTo: number("nightTo") },
          };
          await request("POST", "/api/security/policies", { terms, reason: text(form, "reason") });
          onDone();
          onClose();
        })}
      >
        <div className="line">
          {rule("l1", "L1")}
          {rule("l2", "L2")}
          {rule("l3", "L3")}
        </div>
        <div className="line">
          <Field label="核准後幾分鐘內可下載">
            <input name="minutes" type="number" required min={1} max={1440} defaultValue={now.downloadMinutes} />
          </Field>
          <Field label="1 小時下載或線上編輯超過幾份就立案">
            <input name="bulk" type="number" required min={5} max={10000} defaultValue={now.bulkDownloads} />
          </Field>
        </div>
        <div className="line">
          {clock("nightFrom", "深夜從")}
          {clock("nightTo", "到")}
        </div>
        <Field label="原因">
          <textarea name="reason" required maxLength={500} rows={2} />
        </Field>
        <p className="quiet">要由另一位資安或稽核人員核准才會生效。L4 一律要簽核、L5 一律不收，不能修改。</p>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy}>
            <Icon of={Send} />
            送出修改
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

function Decide({ of: p, approve, onClose, onDone }: { of: Policy; approve: boolean; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title={approve ? `核准第 ${p.revision} 版規則` : `退回第 ${p.revision} 版規則`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", `/api/security/policies/${p.revision}/decide`, { approve, note: text(form, "note") });
          onDone();
          onClose();
        })}
      >
        <p>{approve ? "核准後立即對所有人生效。" : "目前的規則不變。"}</p>
        <Field label="說明">
          <textarea name="note" required maxLength={500} rows={2} />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className={approve ? "primary" : "danger"} disabled={busy}>
            <Icon of={approve ? Check : Undo2} />
            {approve ? "核准並立即生效" : "退回"}
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

/** Whether the audit log is still what was written. */
export function ChainStrip() {
  const { data: c, error } = useData<S<"ChainView">>("/api/audit/chain");
  if (!c) return error ? <Problem error={error} /> : null;
  if (c.caseId)
    return (
      <Strip
        icon={TriangleAlert}
        tone="red"
        action={
          <Link className="button danger" href={`/admin/security/cases/${c.caseId}`}>
            <Icon of={ShieldAlert} />
            查看案件
          </Link>
        }
      >
        <strong>有 {c.problems} 處紀錄和校驗鏈不符。</strong>平台已立案，並通知資安和稽核人員。
      </Strip>
    );
  if (!c.at) return <Strip icon={Link2}>平台每天核對一次紀錄是否完整，還沒有完成第一次核對。</Strip>;
  return (
    <Strip icon={Link2}>
      <strong>紀錄完整。</strong>
      {when(c.at)} 核對過 {c.position!.toLocaleString("zh-TW")} 筆，和先前鎖定的摘要一致。摘要{c.signed ? "由公司簽章，" : "沒有公司簽章，"}
      {c.lockDays} 天內無法刪除。
    </Strip>
  );
}
