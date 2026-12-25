import { useEffect, useRef, useState } from "react";
import { Pencil, Plus, Search, TriangleAlert, Users } from "lucide-react";
import { request, type S } from "../api";
import { actionName, facts, resultName } from "../events";
import { Members } from "../Members";
import { type AccountChanges, Accounts, DUTIES, dutyNames } from "./Accounts";
import { Records } from "./Retention";
import { ChainStrip, Security } from "./Security";
import { PersonPicker, type Principal } from "../PersonPicker";
import { announce, useChanges } from "../live";
import { Avatar, Dialog, Field, FileButton, Icon, Link, Loading, Problem, Rings, SPACES, text, today, useAction, useData, when } from "../ui";
import { type ReviewQueue, Reviews } from "./Reviews";
import { Routes, Stuck, type StuckCases, Types } from "./Routes";

type Person = S<"PersonView">;
type Department = S<"DepartmentView">;
type Space = S<"AdminSpaceView">;

/** Someone leaving is never held up, so say which spaces now need a new manager. */
const unmanaged = async () => {
  const names = (await request<Space[]>("GET", "/api/admin/spaces")).filter((s) => !s.managed).map((s) => s.name);
  return names.length ? `這些空間目前沒有管理者：${names.join("、")}。請到「空間」指派。` : "";
};
type Position = Pick<S<"PositionView">, "departmentId" | "kind" | "isManager" | "from" | "to">;

interface Queues {
  me: S<"MeView">;
  view?: string;
  id?: string;
  reviews: ReviewQueue;
  stuck: StuckCases;
  accounts: AccountChanges;
}
const PAGES: { id: string; name: string; duty: S<"Duty">; also?: S<"Duty">[]; page: (queues: Queues) => React.ReactNode }[] = [
  { id: "people", name: "人員", duty: "PlatformAdmin", page: () => <People /> },
  { id: "departments", name: "部門", duty: "PlatformAdmin", page: () => <Departments /> },
  { id: "spaces", name: "空間", duty: "PlatformAdmin", page: () => <Spaces /> },
  { id: "types", name: "文件類型", duty: "Records", page: () => <Types /> },
  { id: "routes", name: "簽核流程", duty: "Records", page: () => <Routes /> },
  { id: "stuck", name: "無法繼續的案件", duty: "Records", also: ["PlatformAdmin"], page: ({ me, stuck }) => <Stuck {...stuck} me={me} /> },
  { id: "reviews", name: "人工查核", duty: "Security", page: ({ reviews }) => <Reviews {...reviews} /> },
  { id: "records", name: "文件保存", duty: "Records", page: ({ view, id }) => <Records view={view} id={id} /> },
  { id: "security", name: "資安", duty: "Security", also: ["Audit"], page: ({ me, view, id }) => <Security me={me} view={view} id={id} /> },
  { id: "audit", name: "稽核", duty: "Audit", page: () => <Audit /> },
  { id: "accounts", name: "帳號核准", duty: "PlatformAdmin", also: ["Security", "Audit"], page: ({ accounts }) => <Accounts {...accounts} /> },
];
const allowed = (me: S<"MeView">) => PAGES.filter((p) => me.duties.includes(p.duty) || p.also?.some((d) => me.duties.includes(d)));
export const administers = (me: S<"MeView">) => allowed(me).length > 0;

export function Admin({ me, page, view, id }: { me: S<"MeView">; page?: string; view?: string; id?: string }) {
  const mine = allowed(me);
  const open = page ? mine.find((p) => p.id === page) : mine[0];
  const reviews = useData<S<"ReviewItem">[]>(me.duties.includes("Security") ? "/api/reviews" : null);
  const stuck = useData<S<"InboxPage">>(mine.some((p) => p.id === "stuck") ? "/api/inbox?view=Stuck&size=100" : null);
  useChanges(stuck.reload);
  const cases = useData<S<"PageOfCaseView">>(mine.some((p) => p.id === "security") ? "/api/security/cases" : null);
  useChanges(cases.reload);
  const accounts = useData<S<"AccountChangeView">[]>(mine.some((p) => p.id === "accounts") ? "/api/admin/account-changes" : null);
  useChanges(accounts.reload);
  const counts: Record<string, number | undefined> = { accounts: accounts.data?.filter((c) => c.canApprove).length, security: cases.data?.items.filter((c) => c.state !== "Closed").length, reviews: reviews.data?.filter((r) => !r.mine).length, stuck: stuck.data?.items.length };
  const tabs = useRef<HTMLElement>(null);
  // On a phone the open one may be beyond the edge.
  useEffect(() => {
    // The braces matter: Chrome returns a promise here, and React would take it for a clean-up.
    tabs.current?.querySelector("[aria-current]")?.scrollIntoView({ block: "nearest", inline: "center" });
  }, [open]);
  return (
    <>
      <nav className="tabs" aria-label="管理項目" ref={tabs}>
        {mine.map((p) => (
          <Link key={p.id} href={`/admin/${p.id}`} current={p === open}>
            {p.name}
            {(counts[p.id] ?? 0) > 0 && <span className="count">{counts[p.id]}</span>}
          </Link>
        ))}
      </nav>
      {open ? (
        <div key={open.id}>{open.page({ me, view, id, reviews, stuck, accounts })}</div>
      ) : (
        <main className="lost">
          <Rings tones="jajgj" className="pale" />
          <h1 tabIndex={-1}>沒有這項管理職責</h1>
          <p>請洽平台管理員調整你的職責。</p>
        </main>
      )}
    </>
  );
}

const KINDS: Record<S<"PositionKind">, string> = { Primary: "主要", Concurrent: "兼任", Acting: "代理" };

function People() {
  const [q, setQ] = useState("");
  const [cursors, setCursors] = useState<string[]>([]);
  const cursor = cursors.at(-1);
  const { data, error, reload } = useData<S<"PageOfPersonView">>(`/api/admin/people?q=${encodeURIComponent(q)}${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ""}`);
  const departments = useData<Department[]>("/api/admin/departments");
  const [open, setOpen] = useState<Person | "new">();
  const close = () => {
    setOpen(undefined);
    reload();
  };
  return (
    <main>
      <header className="place">
        <h1 tabIndex={-1}>人員</h1>
        <button type="button" className="primary" onClick={() => setOpen("new")}>
          <Icon of={Plus} />
          建立帳號
        </button>
      </header>
      <form
        className="tools"
        role="search"
        aria-label="找人員"
        onSubmit={(e) => {
          e.preventDefault();
          setQ(text(new FormData(e.currentTarget), "q"));
          setCursors([]);
        }}
      >
        <input name="q" type="search" aria-label="找人員" placeholder="姓名或帳號" />
        <button>
          <Icon of={Search} />
          尋找
        </button>
      </form>
      {!data ? (
        <Loading error={error} />
      ) : data.items.length ? (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>姓名</th>
                <th className="wide">職務</th>
                <th className="wide">平台職責</th>
                <th>狀態</th>
                <th>動作</th>
              </tr>
            </thead>
            <tbody>
              {data.items.map((p) => (
                <tr key={p.id}>
                  <td className="name">
                    <Avatar name={p.name} />
                    <span>
                      <strong>{p.name}</strong>
                      <small>{p.login}</small>
                    </span>
                  </td>
                  <td className="wide">{p.positions.map((x) => `${x.departmentName}${x.isManager ? "（主管）" : ""}`).join("、") || "尚未設定"}</td>
                  <td className="wide">
                    {dutyNames(p.duties) || "無"}
                    {p.waiting && <small>有變更等候核准</small>}
                  </td>
                  <td className={p.active ? undefined : "quiet"}>{p.active ? "使用中" : "已停用"}</td>
                  <td>
                    <button type="button" aria-label={`編輯 ${p.name}`} onClick={() => setOpen(p)}>
                      <Icon of={Pencil} />
                      編輯
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="quiet">沒有符合的人員。</p>
      )}
      <div className="line">
        {cursors.length > 0 && (
          <button type="button" onClick={() => setCursors(cursors.slice(0, -1))}>
            上一頁
          </button>
        )}
        {data?.next && (
          <button type="button" onClick={() => setCursors([...cursors, data.next!])}>
            下一頁
          </button>
        )}
      </div>
      {open === "new" && <NewPerson departments={departments.data ?? []} onClose={close} />}
      {open && open !== "new" && <EditPerson person={open} departments={departments.data ?? []} onClose={close} />}
    </main>
  );
}

function NewPerson({ departments, onClose }: { departments: Department[]; onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title="建立帳號" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          const person = await request<Person>("POST", "/api/admin/people", { login: text(form, "login"), name: text(form, "name"), password: String(form.get("password")) });
          const departmentId = text(form, "department");
          if (departmentId) await request("PUT", `/api/admin/people/${person.id}/positions`, [{ departmentId, kind: "Primary", from: today(), isManager: form.has("manager") }], person.revision);
          onClose();
        })}
      >
        <Field label="姓名">
          <input name="name" required maxLength={100} />
        </Field>
        <Field label="帳號">
          <input name="login" required autoComplete="off" />
        </Field>
        <Field label="臨時密碼" hint="至少 12 個字。對方第一次登入時必須更換。">
          <input name="password" type="password" required minLength={12} autoComplete="new-password" />
        </Field>
        <Field label="部門">
          <select name="department">
            <option value="">稍後設定</option>
            {departments.map((d) => (
              <option key={d.id} value={d.id}>
                {d.name}
              </option>
            ))}
          </select>
        </Field>
        <label className="check">
          <input type="checkbox" name="manager" />
          部門主管
        </label>
        <Problem error={error} />
        <button className="primary" disabled={busy}>
          建立帳號
        </button>
      </form>
    </Dialog>
  );
}

function EditPerson({ person: given, departments, onClose }: { person: Person; departments: Department[]; onClose: () => void }) {
  const [person, setPerson] = useState(given);
  const [positions, setPositions] = useState<Position[]>(given.positions);
  const account = useAction();
  const seats = useAction();
  const [saved, setSaved] = useState("");
  const [warning, setWarning] = useState("");
  const set = (i: number, patch: Partial<Position>) => setPositions(positions.map((p, n) => (n === i ? { ...p, ...patch } : p)));
  return (
    <Dialog title={`編輯「${person.name}」`} wide onClose={onClose}>
      <form
        className="stack"
        onSubmit={account.onSubmit(async (form) => {
          setSaved("");
          const password = String(form.get("password") ?? "");
          const now = await request<Person>(
            "PATCH",
            `/api/admin/people/${person.id}`,
            { name: text(form, "name"), email: text(form, "email"), password: password || null, active: form.has("active"), duties: form.getAll("duty") },
            person.revision,
          );
          setPerson(now);
          announce(); // Whoever asks gets no notice, and the list of waiting changes is already loaded.
          setSaved(now.waiting && !person.waiting ? "帳號已儲存。新增的職責或登入方式要等另一位人員核准後才生效。" : "帳號已儲存。");
          setWarning(await unmanaged());
        })}
      >
        <Field label="姓名">
          <input name="name" required maxLength={100} defaultValue={person.name} />
        </Field>
        <Field label="電子郵件（可不填）" hint="簽核通知會寄到這裡，內容只有案件編號和連結。">
          <input name="email" type="email" maxLength={200} defaultValue={person.email ?? ""} />
        </Field>
        {!person.external && (
          <Field label="重設臨時密碼（可不填）" hint="至少 12 個字。儲存後，對方需要重新登入並更換密碼。">
            <input key={person.revision} name="password" type="password" minLength={12} autoComplete="new-password" />
          </Field>
        )}
        <label className="check">
          <input type="checkbox" name="active" defaultChecked={person.active} />
          可以登入
        </label>
        {/* Shows what counts now again, after a new duty was sent for approval. */}
        <fieldset key={person.revision}>
          <legend>平台職責</legend>
          {DUTIES.map(([duty, name]) => (
            <label key={duty} className="check">
              <input type="checkbox" name="duty" value={duty} defaultChecked={person.duties.includes(duty)} />
              {name}
            </label>
          ))}
        </fieldset>
        {person.waiting && (
          <p className="notice">
            這個帳號有一項變更還沒生效。<Link href="/admin/accounts">查看帳號核准</Link>
          </p>
        )}
        <Problem error={account.error} />
        <button className="primary" disabled={account.busy}>
          儲存帳號
        </button>
      </form>
      <form
        className="stack"
        onSubmit={seats.onSubmit(async () => {
          setSaved("");
          setPerson(
            await request<Person>(
              "PUT",
              `/api/admin/people/${person.id}/positions`,
              positions.map(({ departmentId, kind, isManager, from, to }) => ({ departmentId, kind, isManager, from, to: to || null })),
              person.revision,
            ),
          );
          setSaved("職務已儲存。");
          setWarning(await unmanaged());
        })}
      >
        <h3>職務</h3>
        {positions.map((p, i) => (
          <fieldset key={i} className="line">
            <legend>第 {i + 1} 項職務</legend>
            <Field label="部門">
              <select value={p.departmentId} onChange={(e) => set(i, { departmentId: e.target.value })}>
                {departments.map((d) => (
                  <option key={d.id} value={d.id}>
                    {d.name}
                  </option>
                ))}
              </select>
            </Field>
            <Field label="類型">
              <select value={p.kind} onChange={(e) => set(i, { kind: e.target.value as Position["kind"] })}>
                {Object.entries(KINDS).map(([kind, name]) => (
                  <option key={kind} value={kind}>
                    {name}
                  </option>
                ))}
              </select>
            </Field>
            <Field label="開始">
              <input type="date" required value={p.from} onChange={(e) => set(i, { from: e.target.value })} />
            </Field>
            <Field label="結束（可不填）">
              <input type="date" value={p.to ?? ""} onChange={(e) => set(i, { to: e.target.value || null })} />
            </Field>
            <label className="check">
              <input type="checkbox" checked={p.isManager} onChange={(e) => set(i, { isManager: e.target.checked })} />
              主管
            </label>
            <button type="button" className="plain" onClick={() => setPositions(positions.filter((_, n) => n !== i))}>
              移除
            </button>
          </fieldset>
        ))}
        <div className="line">
          <button
            type="button"
            disabled={!departments.length}
            onClick={() => setPositions([...positions, { departmentId: departments[0]!.id, kind: positions.length ? "Concurrent" : "Primary", isManager: false, from: today(), to: null }])}
          >
            新增職務
          </button>
          <button className="primary" disabled={seats.busy}>
            儲存職務
          </button>
        </div>
        <Problem error={seats.error} />
        <p role="status">{saved}</p>
        {warning && <p className="notice">{warning}</p>}
      </form>
      <Card person={person} />
    </Dialog>
  );
}

/** The public half of the card that someone signs with. */
function Card({ person }: { person: Person }) {
  const path = `/api/admin/people/${person.id}/certificate`;
  const { data, error, reload } = useData<S<"CardView">>(path);
  const { busy, error: refused, run } = useAction();
  const none = error?.status === 404;
  const card = none ? undefined : data;
  return (
    <section className="stack">
      <h3>個人憑證</h3>
      {error && !none && <Problem error={error} />}
      {card && (
        <dl>
          <dt>持有人</dt>
          <dd>{card.subject}</dd>
          <dt>有效期</dt>
          <dd>有效到 {when(card.notAfter, true)}</dd>
          <dt>識別碼</dt>
          <dd>
            <code>{card.thumbprint}</code>
          </dd>
        </dl>
      )}
      {none && <p className="quiet">還沒有登記。登記後，才能指定{person.name}用自己的憑證簽署文件。</p>}
      <div className="line">
        <FileButton second accept=".cer,.crt,.pem" disabled={busy} onFiles={([file]) => file && void run(() => request("PUT", path, file).then(reload))}>
          {card ? "上傳憑證並更換" : "上傳憑證"}
        </FileButton>
        {card && (
          <button type="button" className="danger" disabled={busy} onClick={() => void run(() => request("DELETE", path).then(reload))}>
            移除
          </button>
        )}
      </div>
      <Problem error={refused} />
      <p className="quiet">上傳憑證的公開部分（.cer 或 .pem），不要上傳含有私鑰的檔案。</p>
    </section>
  );
}

function Departments() {
  const { data, error, reload } = useData<Department[]>("/api/admin/departments");
  const [open, setOpen] = useState<Department | "new">();
  const { busy, error: refused, onSubmit } = useAction();
  const editing = open === "new" ? undefined : open;
  return (
    <main>
      <header className="place">
        <h1 tabIndex={-1}>部門</h1>
        <button type="button" className="primary" onClick={() => setOpen("new")}>
          <Icon of={Plus} />
          建立部門
        </button>
      </header>
      {!data ? (
        <Loading error={error} />
      ) : data.length ? (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>名稱</th>
                <th>代碼</th>
                <th className="wide">上層部門</th>
                <th>動作</th>
              </tr>
            </thead>
            <tbody>
              {data.map((d) => (
                <tr key={d.id}>
                  <td className="name">
                    <strong>{d.name}</strong>
                  </td>
                  <td>{d.code}</td>
                  <td className="wide">{data.find((p) => p.id === d.parentId)?.name ?? "無"}</td>
                  <td>
                    <button type="button" aria-label={`編輯 ${d.name}`} onClick={() => setOpen(d)}>
                      <Icon of={Pencil} />
                      編輯
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p>還沒有部門。先建立部門，再把人員加入。</p>
      )}
      {open && (
        <Dialog title={editing ? "編輯部門" : "建立部門"} onClose={() => setOpen(undefined)}>
          <form
            className="stack"
            onSubmit={onSubmit(async (form) => {
              const input = { code: text(form, "code"), name: text(form, "name"), parentId: text(form, "parent") || null };
              if (editing) await request("PATCH", `/api/admin/departments/${editing.id}`, input, editing.revision);
              else {
                const made = await request<Department>("POST", "/api/admin/departments", input);
                if (form.has("space")) await request("POST", "/api/spaces", { kind: "Department", name: input.name, departmentId: made.id });
              }
              setOpen(undefined);
              reload();
            })}
          >
            <Field label="名稱">
              <input name="name" required maxLength={100} defaultValue={editing?.name} />
            </Field>
            <Field label="代碼" hint="英文或數字，例如 FIN">
              <input name="code" required maxLength={40} defaultValue={editing?.code} />
            </Field>
            <Field label="上層部門">
              <select name="parent" defaultValue={editing?.parentId ?? ""}>
                <option value="">無</option>
                {data
                  ?.filter((d) => d.id !== editing?.id)
                  .map((d) => (
                    <option key={d.id} value={d.id}>
                      {d.name}
                    </option>
                  ))}
              </select>
            </Field>
            {!editing && (
              <label className="check">
                <input type="checkbox" name="space" defaultChecked />
                同時建立部門空間，成員可編輯，主管可管理
              </label>
            )}
            <Problem error={refused} />
            <button className="primary" disabled={busy}>
              {editing ? "儲存" : "建立部門"}
            </button>
          </form>
        </Dialog>
      )}
    </main>
  );
}

function Spaces() {
  const { data, error, reload } = useData<Space[]>("/api/admin/spaces");
  const departments = useData<Department[]>("/api/admin/departments");
  const [open, setOpen] = useState<Space | "new">();
  return (
    <main>
      <header className="place">
        <h1 tabIndex={-1}>空間</h1>
        <button type="button" className="primary" onClick={() => setOpen("new")}>
          <Icon of={Plus} />
          建立空間
        </button>
      </header>
      <p className="quiet">你可以指派管理者，但不能指派自己，也看不到空間裡的文件。</p>
      {!data ? (
        <Loading error={error} />
      ) : data.length ? (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>名稱</th>
                <th className="wide">類型</th>
                <th>管理者</th>
                <th>動作</th>
              </tr>
            </thead>
            <tbody>
              {data.map((s) => (
                <tr key={s.id}>
                  <td className="name">
                    <strong>{s.name}</strong>
                  </td>
                  <td className="wide">{SPACES[s.kind].name}</td>
                  <td>
                    {s.managed ? (
                      "有"
                    ) : (
                      <span className="safety Blocked">
                        <Icon of={TriangleAlert} />
                        沒有管理者
                      </span>
                    )}
                  </td>
                  <td>
                    <button type="button" className={s.managed ? undefined : "primary"} aria-label={`管理者 ${s.name}`} onClick={() => setOpen(s)}>
                      <Icon of={Users} />
                      {s.managed ? "管理者" : "指派"}
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="quiet">還沒有空間。</p>
      )}
      {open === "new" && (
        <NewSpace
          departments={departments.data ?? []}
          onClose={() => {
            setOpen(undefined);
            reload();
          }}
        />
      )}
      {open && open !== "new" && (
        <Dialog title={`「${open.name}」的成員`} onClose={() => setOpen(undefined)}>
          <Members path={`/api/spaces/${open.id}/grants`} label="指派管理者" action="指派" roles={["Manager"]} empty="這個空間沒有成員。" />
        </Dialog>
      )}
    </main>
  );
}

function NewSpace({ departments, onClose }: { departments: Department[]; onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const [kind, setKind] = useState("Department");
  const [manager, setManager] = useState<Principal | null>(null);
  return (
    <Dialog title="建立空間" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", "/api/spaces", {
            kind,
            name: text(form, "name"),
            departmentId: kind === "Department" ? text(form, "department") : null,
            managerId: kind === "Company" ? (manager?.id ?? null) : null,
          });
          onClose();
        })}
      >
        <Field label="類型">
          <select value={kind} onChange={(e) => setKind(e.target.value)}>
            <option value="Department">部門</option>
            <option value="Company">全公司</option>
          </select>
        </Field>
        <Field label="名稱">
          <input name="name" required maxLength={100} />
        </Field>
        {kind === "Department" ? (
          <Field label="部門">
            <select name="department" required>
              {departments.map((d) => (
                <option key={d.id} value={d.id}>
                  {d.name}
                </option>
              ))}
            </select>
          </Field>
        ) : (
          <PersonPicker label="管理者" value={manager} onChange={setManager} peopleOnly />
        )}
        <Problem error={error} />
        <button className="primary" disabled={busy || (kind === "Company" && !manager)}>
          建立空間
        </button>
      </form>
    </Dialog>
  );
}

function Audit() {
  const [filter, setFilter] = useState("");
  const [who, setWho] = useState<Principal | null>(null);
  const path = `/api/audit?${filter}`;
  const { data, error } = useData<S<"PageOfEventView">>(path);
  const [more, setMore] = useState<{ path: string; items: S<"EventView">[]; next: string | null }>();
  const { busy, error: refused, run } = useAction();
  const rest = more?.path === path ? more : undefined;
  const next = rest ? rest.next : data?.next;
  const items = [...(data?.items ?? []), ...(rest?.items ?? [])];
  return (
    <main>
      <h1 tabIndex={-1}>稽核</h1>
      <ChainStrip />
      <form
        className="tools"
        onSubmit={(e) => {
          e.preventDefault();
          const form = new FormData(e.currentTarget);
          const params = new URLSearchParams();
          const from = text(form, "from");
          const to = text(form, "to");
          if (from) params.set("from", new Date(`${from}T00:00:00`).toISOString());
          if (to) params.set("to", new Date(new Date(`${to}T00:00:00`).getTime() + 86_400_000).toISOString());
          if (who) params.set("actor", who.id);
          setFilter(params.toString());
        }}
      >
        <Field label="從">
          <input name="from" type="date" />
        </Field>
        <Field label="到">
          <input name="to" type="date" />
        </Field>
        <PersonPicker label="人員" value={who} onChange={setWho} peopleOnly />
        <button>
          <Icon of={Search} />
          查詢
        </button>
      </form>
      {!data ? (
        <Loading error={error} />
      ) : items.length ? (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>時間</th>
                <th>人員</th>
                <th>動作</th>
                <th className="wide">文件</th>
                <th className="wide">結果</th>
              </tr>
            </thead>
            <tbody>
              {items.map((e) => (
                <tr key={e.id}>
                  <td>{when(e.at)}</td>
                  <td>{e.actorName ?? "系統"}</td>
                  <td>{actionName(e.action)}</td>
                  <td className="wide">
                    {e.documentName}
                    {e.versionNumber && ` v${e.versionNumber}`}
                  </td>
                  <td className={`wide ${e.result === "ok" ? "" : "problem"}`}>
                    {resultName(e.result)}
                    {facts(e) && <small>{facts(e)}</small>}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="quiet">沒有符合的紀錄。</p>
      )}
      <Problem error={refused} />
      {next && (
        <button
          type="button"
          disabled={busy}
          onClick={() =>
            void run(async () => {
              const page = await request<S<"PageOfEventView">>("GET", `${path}&cursor=${next}`);
              setMore({ path, items: [...(rest?.items ?? []), ...page.items], next: page.next });
            })
          }
        >
          載入更多
        </button>
      )}
    </main>
  );
}
