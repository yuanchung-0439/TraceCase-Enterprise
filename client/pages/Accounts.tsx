import { useState } from "react";
import { Check, Undo2, UserCheck } from "lucide-react";
import { request, type S } from "../api";
import { Dialog, Field, Icon, Loading, Problem, text, type useData, useAction, when } from "../ui";

type Change = S<"AccountChangeView">;
export type AccountChanges = ReturnType<typeof useData<Change[]>>;

export const DUTIES: [S<"Duty">, string][] = [
  ["PlatformAdmin", "平台管理：人員、部門與空間"],
  ["Security", "資安：人工查核、資安案件與分級規則"],
  ["Audit", "稽核：查詢全部紀錄、複核資安案件"],
  ["Records", "文件管理：文件類型、簽核流程、保存與銷毀"],
];
export const dutyNames = (duties: string[]) =>
  DUTIES.filter(([duty]) => duties.includes(duty))
    .map(([, name]) => name.split("：")[0])
    .join("、");

/** What would be different, in words. */
const lines = (c: Change) =>
  [
    { name: "新增職責", value: dutyNames(c.grants) },
    { name: "密碼", value: c.resetsPassword ? "換成管理員設定的臨時密碼" : "" },
    { name: "公司帳號", value: c.issuer || c.subject ? `改為 ${[c.subject, c.issuer].filter(Boolean).join("，")}` : "" },
  ].filter((l) => l.value);

/** Someone who manages accounts cannot give authority alone. */
export function Accounts({ data, error, reload }: AccountChanges) {
  const [asked, setAsked] = useState<{ of: Change; approve: boolean }>();
  const waiting = data?.filter((c) => c.state === "Waiting") ?? [];
  const decided = data?.filter((c) => c.state !== "Waiting") ?? [];
  return (
    <main>
      <h1 tabIndex={-1}>帳號核准</h1>
      <p className="quiet">新增職責，或替有職責的帳號重設密碼、更換登入方式時，要由另一位平台管理員、資安或稽核人員核准才生效。</p>
      {!data ? (
        <Loading error={error} />
      ) : (
        <>
          {!waiting.length && <p>目前沒有等候核准的變更。</p>}
          {waiting.map((c) => (
            <section key={c.id} className="proposal" aria-label={`${c.name}的變更`}>
              <p>
                <Icon of={UserCheck} />
                <strong>
                  {c.proposedBy}要變更 {c.name}（{c.login}）的帳號{!c.canApprove && "，等另一位人員核准"}
                </strong>
              </p>
              <dl>
                {lines(c).map((l) => (
                  <div key={l.name}>
                    <dt>{l.name}</dt>
                    <dd className="said">{l.value}</dd>
                  </div>
                ))}
                <div>
                  <dt>提出時間</dt>
                  <dd>{when(c.proposedAt)}</dd>
                </div>
              </dl>
              <div className="line">
                <button type="button" className="danger" onClick={() => setAsked({ of: c, approve: false })}>
                  <Icon of={Undo2} />
                  退回
                </button>
                {c.canApprove && (
                  <button type="button" className="primary" onClick={() => setAsked({ of: c, approve: true })}>
                    <Icon of={Check} />
                    核准並立即生效
                  </button>
                )}
              </div>
            </section>
          ))}
          {decided.length > 0 && (
            <section>
              <h2>最近的決定</h2>
              <div className="panel">
                <table>
                  <thead>
                    <tr>
                      <th>人員</th>
                      <th>內容</th>
                      <th className="wide">提出</th>
                      <th>決定</th>
                    </tr>
                  </thead>
                  <tbody>
                    {decided.map((c) => (
                      <tr key={c.id}>
                        <td>
                          {c.name}
                          <small>{c.login}</small>
                        </td>
                        <td>
                          {lines(c).map((l) => (
                            <span key={l.name} className="change">
                              {l.name}：{l.value}
                            </span>
                          ))}
                        </td>
                        <td className="wide">
                          {c.proposedBy}
                          <small>{when(c.proposedAt, true)}</small>
                        </td>
                        <td>
                          {c.decidedBy}
                          {c.state === "Refused" ? "退回" : "核准"}
                          <small>
                            {c.decidedAt && when(c.decidedAt, true)}
                            {c.note && `，${c.note}`}
                          </small>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </section>
          )}
          {asked && <Decide {...asked} onClose={() => setAsked(undefined)} onDone={reload} />}
        </>
      )}
    </main>
  );
}

function Decide({ of: c, approve, onClose, onDone }: { of: Change; approve: boolean; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title={approve ? `核准「${c.name}」的變更` : `退回「${c.name}」的變更`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", `/api/admin/account-changes/${c.id}/decide`, { approve, note: text(form, "note") });
          onDone();
          onClose();
        })}
      >
        <p>{approve ? "核准前，請先當面或打電話向本人確認。核准後立即生效。" : "這個帳號維持現在的職責和登入方式。"}</p>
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
