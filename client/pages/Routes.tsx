import { useEffect, useState } from "react";
import { CircleX, Pencil, Plus, Repeat, Stamp } from "lucide-react";
import { type Refusal, request, type S } from "../api";
import { announce } from "../live";
import { PersonPicker, type Principal } from "../PersonPicker";
import { type Case, Chain, KindMark, KINDS, OWN, SEAL } from "../Trail";
import { Dialog, Field, Icon, LevelMark, levelName, Link, Loading, Problem, text, useAction, useData } from "../ui";

type DocType = S<"DocumentType">;
type Route = S<"RouteView">;
type Kind = S<"ApprovalKind">;
type Level = S<"Level">;
const LEVELS: Level[] = ["L1", "L2", "L3", "L4", "L5"];

const wait = (route: Route) => route.steps.map((s) => ({ name: s.name, state: "wait" as const }));

export function Types() {
  const { data, error, reload } = useData<DocType[]>("/api/document-types");
  const routes = useData<Route[]>("/api/admin/routes").data;
  const [open, setOpen] = useState<DocType | "new">();
  return (
    <main>
      <header className="place">
        <h1 tabIndex={-1}>文件類型</h1>
        <button type="button" className="primary" onClick={() => setOpen("new")}>
          <Icon of={Plus} />
          建立類型
        </button>
      </header>
      <p className="quiet">設定了類型的文件要經過簽核才會生效。沒有類型的文件上傳後就能使用。</p>
      {!data ? (
        <Loading error={error} />
      ) : (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>名稱</th>
                <th className="wide">核准後</th>
                <th>簽核流程</th>
                <th className="wide">保存與複審</th>
                <th>動作</th>
              </tr>
            </thead>
            <tbody>
              {data.map((t) => {
                const route = routes?.find((r) => r.type?.id === t.id && !r.level) ?? routes?.find((r) => r.kind === "Publish" && !r.type && !r.level);
                return (
                  <tr key={t.id}>
                    <td className="name">
                      <strong>{t.name}</strong>
                      {!t.active && <small>已停用</small>}
                    </td>
                    <td className="wide">{SIGNATURES.find(([s]) => s === t.signature)![1]}</td>
                    <td>{route ? <Chain steps={wait(route)} /> : routes && <Link href="/admin/routes">尚未設定</Link>}</td>
                    <td className="wide">
                      {t.retentionYears ? `${t.retentionFrom === "Effective" ? "生效" : "失效"}後 ${t.retentionYears} 年` : "不設期限"}
                      <small>{t.reviewMonths ? `每 ${t.reviewMonths} 個月複審` : "不用複審"}</small>
                    </td>
                    <td>
                      <button type="button" aria-label={`編輯 ${t.name}`} onClick={() => setOpen(t)}>
                        <Icon of={Pencil} />
                        編輯
                      </button>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      )}
      {open && (
        <TypeForm
          type={open === "new" ? undefined : open}
          onClose={() => {
            setOpen(undefined);
            reload();
          }}
        />
      )}
    </main>
  );
}

const SIGNATURES: [S<"SignatureLevel">, string, string][] = [
  ["S1", "只留平台簽核紀錄", "不產生已簽章的 PDF"],
  ["S2", "蓋上公司數位簽章", "平台自動蓋章並加上時間"],
  ["S3", "由指定的人用個人憑證簽署", "送審時選擇 1 到 5 人，依順序簽"],
];

function TypeForm({ type, onClose }: { type?: DocType; onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title={type ? `編輯「${type.name}」` : "建立類型"} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          const number = (name: string) => Number(text(form, name)) || null;
          const input = { name: text(form, "name"), signature: text(form, "signature"), active: !type || form.has("active"), retentionYears: number("years"), retentionFrom: text(form, "from"), reviewMonths: number("months") };
          await request(type ? "PATCH" : "POST", `/api/admin/document-types${type ? `/${type.id}` : ""}`, input);
          onClose();
        })}
      >
        <Field label="名稱">
          <input name="name" required maxLength={40} defaultValue={type?.name} placeholder="例如：會議紀錄" />
        </Field>
        <fieldset className="choices">
          <legend>核准後怎麼簽章</legend>
          {SIGNATURES.map(([value, name, note]) => (
            <label key={value}>
              <input type="radio" name="signature" value={value} defaultChecked={value === (type?.signature ?? "S1")} />
              <span>
                <strong>{name}</strong>
                <small>{note}</small>
              </span>
            </label>
          ))}
        </fieldset>
        <small>後兩種只接受能轉成 PDF 的檔案。改動只影響之後送審的版本。</small>
        <div className="line">
          <Field label="保存幾年" hint="空白表示不設期限。有文件生效過以後，只能延長。">
            <input name="years" type="number" min={1} max={100} defaultValue={type?.retentionYears ?? ""} />
          </Field>
          <Field label="從什麼時候開始算" hint="保存幾年從這天起算。">
            <select name="from" defaultValue={type?.retentionFrom ?? "Retired"}>
              <option value="Retired">失效後</option>
              <option value="Effective">生效後</option>
            </select>
          </Field>
          <Field label="每幾個月複審一次" hint="空白表示不用複審。">
            <input name="months" type="number" min={1} max={120} defaultValue={type?.reviewMonths ?? ""} />
          </Field>
        </div>
        <p className="quiet">保存期限內不能銷毀。改變年限會立即套用到這個類型的所有文件。</p>
        {type && (
          <label className="check">
            <input type="checkbox" name="active" defaultChecked={type.active} />
            可以選用。停用後，已設定的文件不受影響
          </label>
        )}
        {!type && <p className="quiet">建立後，請到「簽核流程」為它設定關卡，否則無法送審。</p>}
        <Problem error={error} />
        <button className="primary" disabled={busy}>
          {type ? "儲存" : "建立類型"}
        </button>
      </form>
    </Dialog>
  );
}

export function Routes() {
  const { data, error, reload } = useData<Route[]>("/api/admin/routes");
  const types = useData<DocType[]>("/api/document-types").data ?? [];
  const [open, setOpen] = useState<Route | "new">();
  return (
    <main>
      <header className="place">
        <h1 tabIndex={-1}>簽核流程</h1>
        <button type="button" onClick={() => setOpen("new")}>
          <Icon of={Plus} />
          新增流程
        </button>
      </header>
      <p className="quiet">改動只影響之後送出的案件。進行中的案件照原本的流程走完。</p>
      {!data ? (
        <Loading error={error} />
      ) : (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>用途</th>
                <th>適用</th>
                <th className="wide">關卡</th>
                <th>動作</th>
              </tr>
            </thead>
            <tbody>
              {data.map((r) => (
                <tr key={[r.kind, r.type?.id, r.level].join()}>
                  <td>
                    <KindMark kind={r.kind} />
                  </td>
                  <td>
                    {r.type?.name} {r.level ? <LevelMark level={r.level} /> : r.kind === "Download" ? <LevelMark level="L4" /> : !r.type && (r.kind === "Publish" ? "其他類型" : "所有分級")}
                  </td>
                  <td className="wide">
                    <Chain steps={[...wait(r), ...ending(r.type?.signature)]} />
                  </td>
                  <td>
                    <button type="button" aria-label={`編輯 ${nameOf(r)}`} onClick={() => setOpen(r)}>
                      <Icon of={Pencil} />
                      編輯
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {open && (
        <RouteForm
          route={open === "new" ? undefined : open}
          types={types}
          onClose={() => setOpen(undefined)}
          onSaved={() => {
            setOpen(undefined);
            reload();
          }}
        />
      )}
    </main>
  );
}
const ending = (signature?: string) => (signature === "S2" ? [{ name: SEAL, state: "gold" as const }] : signature === "S3" ? [{ name: OWN, state: "wait" as const }] : []);
const nameOf = (r: Route) => `${KINDS[r.kind].name}${r.type?.name ?? ""}${r.level ? ` ${r.level}` : ""}`;

/** When a step is needed: always, from a level on, from an amount on, or as soon as either is reached. */
type When = "always" | "level" | "amount" | "either";
interface Draft {
  key: number;
  name: string;
  who: string;
  person: Principal | null;
  mode: S<"StepMode">;
  dueDays: number;
  when: When;
  level: Level;
  amount: string;
}
let keys = 0;
const blank = (): Draft => ({ key: ++keys, name: "", who: "RequesterManager", person: null, mode: "Any", dueDays: 2, when: "always", level: "L3", amount: "" });
const read = (s: S<"RouteStepView">): Draft => ({
  key: ++keys,
  name: s.name,
  who: s.who === "Duty" ? `Duty:${s.duty}` : s.who,
  person: s.person && { kind: "Person", ...s.person },
  mode: s.mode,
  dueDays: s.dueDays,
  when: s.fromLevel && s.fromAmount !== null ? "either" : s.fromLevel ? "level" : s.fromAmount !== null ? "amount" : "always",
  level: s.fromLevel ?? "L3",
  amount: s.fromAmount === null ? "" : String(s.fromAmount),
});
const write = (d: Draft) => {
  const [who, duty = null] = d.who.split(":");
  return {
    name: d.name,
    mode: d.mode,
    who,
    duty,
    personId: who === "Person" ? (d.person?.id ?? null) : null,
    dueDays: d.dueDays,
    fromLevel: d.when === "level" || d.when === "either" ? d.level : null,
    fromAmount: d.when === "amount" || d.when === "either" ? Number(d.amount) : null,
  };
};

function RouteForm({ route, types, onClose, onSaved }: { route?: Route; types: DocType[]; onClose: () => void; onSaved: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const [kind, setKind] = useState<Kind>(route?.kind ?? "Publish");
  const [typeId, setTypeId] = useState(route?.type?.id ?? "");
  const [level, setLevel] = useState<Level | "">(route?.level ?? "");
  const [steps, setSteps] = useState<Draft[]>(() => route?.steps.map(read) ?? [blank()]);
  const set = (key: number, patch: Partial<Draft>) => setSteps(steps.map((s) => (s.key === key ? { ...s, ...patch } : s)));
  const move = (i: number, by: number) => {
    const next = [...steps];
    next.splice(i + by, 0, ...next.splice(i, 1));
    setSteps(next);
  };
  const seals = kind === "Publish" && types.find((t) => t.id === typeId)?.signature === "S2";
  return (
    <Dialog title={route ? `「${nameOf(route)}」的簽核流程` : "新增簽核流程"} wide onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async () => {
          await request("PUT", "/api/admin/routes", { kind, typeId: kind === "Publish" ? typeId || null : null, level: level || null, revision: route?.revision ?? null, steps: steps.map(write) });
          onSaved();
        })}
      >
        {!route && (
          <div className="line">
            <Field label="用途">
              <select value={kind} onChange={(e) => setKind(e.target.value as Kind)}>
                {(["Publish", "Download", "LowerLevel", "External", "Destroy"] as const).map((k) => (
                  <option key={k} value={k}>
                    {KINDS[k].name}
                  </option>
                ))}
              </select>
            </Field>
            {kind === "Publish" && (
              <Field label="文件類型">
                <select value={typeId} onChange={(e) => setTypeId(e.target.value)}>
                  <option value="">沒有另外設定的類型</option>
                  {types.map((t) => (
                    <option key={t.id} value={t.id}>
                      {t.name}
                    </option>
                  ))}
                </select>
              </Field>
            )}
            <Field label="分級">
              <select value={level} onChange={(e) => setLevel(e.target.value as Level | "")}>
                <option value="">所有分級</option>
                {LEVELS.map((l) => (
                  <option key={l} value={l}>
                    只用於 {levelName(l)}
                  </option>
                ))}
              </select>
            </Field>
          </div>
        )}
        <ol className="stages">
          {steps.map((s, i) => (
            <li key={s.key}>
              <header>
                <strong>第 {i + 1} 關</strong>
                {i > 0 && (
                  <button type="button" className="plain" aria-label={`上移第 ${i + 1} 關`} onClick={() => move(i, -1)}>
                    上移
                  </button>
                )}
                {i < steps.length - 1 && (
                  <button type="button" className="plain" aria-label={`下移第 ${i + 1} 關`} onClick={() => move(i, 1)}>
                    下移
                  </button>
                )}
                {steps.length > 1 && (
                  <button type="button" className="plain" aria-label={`移除第 ${i + 1} 關`} onClick={() => setSteps(steps.filter((x) => x !== s))}>
                    移除
                  </button>
                )}
              </header>
              <div className="line">
                <Field label="關卡名稱">
                  <input required maxLength={40} value={s.name} onChange={(e) => set(s.key, { name: e.target.value })} />
                </Field>
                <Field label="由誰核准">
                  <select value={s.who} onChange={(e) => set(s.key, { who: e.target.value })}>
                    <option value="RequesterManager">送件人的直屬主管</option>
                    <option value="DepartmentManager">文件所屬部門的主管</option>
                    <option value="Duty:Audit">有「稽核」職責的人</option>
                    <option value="Duty:Security">有「資安」職責的人</option>
                    <option value="Duty:Records">有「文件管理」職責的人</option>
                    <option value="Duty:PlatformAdmin">有「平台管理」職責的人</option>
                    <option value="Person">指定人員</option>
                  </select>
                </Field>
                {!s.who.startsWith("Duty") && s.who !== "Person" && (
                  <Field label="有多位時">
                    <select value={s.mode} onChange={(e) => set(s.key, { mode: e.target.value as Draft["mode"] })}>
                      <option value="Any">任一人核准</option>
                      <option value="All">所有人都核准</option>
                    </select>
                  </Field>
                )}
                <Field label="期限（工作日）">
                  <input type="number" required min={1} max={30} value={s.dueDays} onChange={(e) => set(s.key, { dueDays: Number(e.target.value) })} />
                </Field>
              </div>
              {s.who === "Person" && <PersonPicker label="人員" value={s.person} onChange={(person) => set(s.key, { person })} peopleOnly />}
              <div className="line">
                <Field label="什麼時候需要這一關">
                  <select value={s.when} onChange={(e) => set(s.key, { when: e.target.value as When })}>
                    <option value="always">每次都需要</option>
                    <option value="level">分級達到</option>
                    {kind === "Publish" && <option value="amount">金額達到</option>}
                    {kind === "Publish" && <option value="either">分級或金額達到</option>}
                  </select>
                </Field>
                {(s.when === "level" || s.when === "either") && (
                  <Field label="從哪個分級起">
                    <select value={s.level} onChange={(e) => set(s.key, { level: e.target.value as Level })}>
                      {LEVELS.slice(1).map((l) => (
                        <option key={l} value={l}>
                          {levelName(l)}
                        </option>
                      ))}
                    </select>
                  </Field>
                )}
                {(s.when === "amount" || s.when === "either") && (
                  <Field label="金額（新臺幣）">
                    <input type="number" required min={0} step="any" value={s.amount} onChange={(e) => set(s.key, { amount: e.target.value })} />
                  </Field>
                )}
              </div>
            </li>
          ))}
        </ol>
        <div className="line">
          <button type="button" disabled={steps.length >= 10} onClick={() => setSteps([...steps, blank()])}>
            <Icon of={Plus} />
            新增關卡
          </button>
          {seals && <small>最後由平台蓋上公司簽章，因為這個類型設定為需要簽章。</small>}
        </div>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy || steps.some((s) => s.who === "Person" && !s.person)}>
            儲存流程
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

export interface StuckCases {
  data?: S<"InboxPage">;
  error?: Refusal;
  reload: () => void;
}

export function Stuck({ data, error, reload, me }: StuckCases & { me: S<"MeView"> }) {
  // The count in the tabs may be older than this visit.
  useEffect(reload, [reload]);
  const [open, setOpen] = useState<string>();
  const [ending, setEnding] = useState<{ id: string; name: string }>();
  const { busy, error: refused, run } = useAction();
  const retry = (id: string) => run(() => request("POST", `/api/admin/approvals/${id}/retry`).then(announce));
  return (
    <main>
      <h1 tabIndex={-1}>無法繼續的案件</h1>
      <p className="quiet">改派後，新的簽核人會收到通知。你只看得到案件資料，看不到文件內容。</p>
      <Problem error={refused} />
      {!data ? (
        <Loading error={error} />
      ) : data.items.length ? (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>案件</th>
                <th className="wide">用途</th>
                <th className="wide">原因</th>
                <th className="wide">停在</th>
                <th>動作</th>
              </tr>
            </thead>
            <tbody>
              {data.items.map((i) => {
                const failed = i.state === "Failed";
                return (
                  <tr key={i.id}>
                    <td className="name">
                      <strong>{i.documentName}</strong>
                      <small>{i.number}</small>
                    </td>
                    <td className="wide">
                      <KindMark kind={i.kind} />
                    </td>
                    <td className="wide">{failed ? i.problem : "這一關的簽核人帳號已停用，沒有其他人可以決定"}</td>
                    <td className="wide">{failed ? (i.companySignature ? SEAL : "平台處理") : i.stepName}</td>
                    <td>
                      {!failed ? (
                        <button type="button" className="primary" aria-label={`改派 ${i.documentName}`} onClick={() => setOpen(i.id)}>
                          <Icon of={Repeat} />
                          改派
                        </button>
                      ) : me.duties.includes("PlatformAdmin") ? (
                        <span className="line">
                          <button type="button" className="primary" aria-label={`重試 ${i.documentName}`} disabled={busy} onClick={() => void retry(i.id)}>
                            <Icon of={Stamp} />
                            重試
                          </button>
                          <button type="button" aria-label={`結束 ${i.documentName}`} disabled={busy} onClick={() => setEnding({ id: i.id, name: i.documentName })}>
                            <Icon of={CircleX} />
                            結束
                          </button>
                        </span>
                      ) : (
                        <span className="quiet">由平台管理員處理</span>
                      )}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="quiet">目前沒有無法繼續的案件。</p>
      )}
      {open && <Reassign id={open} onClose={() => setOpen(undefined)} />}
      {ending && <End {...ending} onClose={() => setEnding(undefined)} />}
    </main>
  );
}

function End({ id, name, onClose }: { id: string; name: string; onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title={`結束「${name}」的案件`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", `/api/admin/approvals/${id}/close`, { note: text(form, "note") });
          announce();
          onClose();
        })}
      >
        <p>重試也無法完成時使用。案件會退回，已有的核准不再算數，文件可以重新修改和送審。</p>
        <Field label="結束原因" hint="會寫入稽核紀錄。">
          <textarea name="note" required maxLength={1000} rows={2} />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className="danger" disabled={busy}>
            <Icon of={CircleX} />
            結束案件
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

function Reassign({ id, onClose }: { id: string; onClose: () => void }) {
  const { data } = useData<Case>(`/api/approvals/${id}`);
  const { busy, error, onSubmit } = useAction();
  const [who, setWho] = useState<Principal | null>(null);
  const step = data?.steps.find((s) => s.order === data.currentStep);
  const seats = step?.seats.filter((x) => x.canReassign) ?? [];
  if (!data) return null;
  return (
    <Dialog title={`改派「${data.documentName}」`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          if (!who) return;
          await request("POST", `/api/admin/seats/${text(form, "seat")}/reassign`, { personId: who.id, note: text(form, "note") });
          announce();
          onClose();
        })}
      >
        <Field label="原簽核人">
          <select name="seat">
            {seats.map((x) => (
              <option key={x.id} value={x.id}>
                {x.person.name}，{step!.name}
              </option>
            ))}
          </select>
        </Field>
        <PersonPicker label="改派給" value={who} onChange={setWho} peopleOnly />
        <Field label="原因" hint="會寫入稽核紀錄。">
          <textarea name="note" required maxLength={1000} rows={2} />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy || !who || !seats.length}>
            <Icon of={Repeat} />
            改派
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}
