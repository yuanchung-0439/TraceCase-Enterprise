import { useState } from "react";
import { Archive, Check, LockOpen, Plus, Printer, Scale, ScrollText, Search, Trash2 } from "lucide-react";
import { request, type S } from "../api";
import { Certificate } from "../Governance";
import { day, Dialog, Field, FileMark, Icon, Link, Loading, navigate, Problem, Switch, text, today, useAction, useData, useMore, when } from "../ui";

type Item = S<"RecordItem">;
type Hold = S<"HoldView">;

const VIEWS = [
  { id: "", name: "文件" },
  { id: "holds", name: "保留" },
  { id: "certificates", name: "銷毀證明" },
];
const Views = ({ on }: { on: string }) => <Switch label="文件保存" items={VIEWS.map((v) => ({ name: v.name, href: `/admin/records${v.id && `/${v.id}`}`, current: v.id === on }))} />;

/** Records staff keep and end documents they may not read. */
export function Records({ view = "", id }: { view?: string; id?: string }) {
  if (view === "holds") return id ? <OneHold key={id} id={id} /> : <Holds />;
  if (view === "certificates") return id ? <OneCertificate id={id} /> : <Certificates />;
  return <Documents />;
}

const State = ({ item: d }: { item: Item }) => {
  const [icon, name] = d.held ? [Scale, "保留中"] : d.deletedAt ? [Trash2, "回收桶"] : d.archivedAt ? [Archive, "已封存"] : [Check, "使用中"];
  return (
    <span className={`mark ${d.held ? "gold" : ""}`}>
      <Icon of={icon} />
      {name}
    </span>
  );
};
const NO_DATE: Record<Item["keeping"], string> = { NoRule: "類型未設定期限", InUse: "使用中，尚未起算", NeverInForce: "未曾生效，不需保存", Dated: "" };
const until = (d: Item) => (d.held ? "解除保留前不會到期" : !d.retainUntil ? NO_DATE[d.keeping] : d.retainUntil <= today() ? `${day(d.retainUntil)}，已到期` : day(d.retainUntil));

function Table({ items, picked, toggle }: { items: Item[]; picked?: Set<string>; toggle?: (id: string) => void }) {
  return (
    <div className="panel">
      <table>
        <thead>
          <tr>
            <th>文件</th>
            <th className="wide">類型</th>
            <th className="wide">保存到</th>
            <th>狀態</th>
          </tr>
        </thead>
        <tbody>
          {items.map((d) => {
            const body = (
              <>
                <FileMark name={d.name} />
                <span>
                  <strong>{d.name}</strong>
                  <small>
                    {d.spaceName}，{d.responsibleName}
                  </small>
                </span>
              </>
            );
            return (
              <tr key={d.id}>
                <td>
                  {toggle ? (
                    <label className="pick">
                      <input type="checkbox" checked={picked!.has(d.id)} onChange={() => toggle(d.id)} />
                      {body}
                    </label>
                  ) : (
                    <span className="pick">{body}</span>
                  )}
                </td>
                <td className="wide">{d.type ?? "沒有類型"}</td>
                <td className="wide">{until(d)}</td>
                <td>
                  <State item={d} />
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

const More = ({ list }: { list: { more?: () => void; busy: boolean } }) =>
  list.more ? (
    <button type="button" className="more" disabled={list.busy} onClick={list.more}>
      載入更多
    </button>
  ) : null;
const useRecords = (query: string) => useMore<Item, S<"PageOfRecordItem">>(`/api/records/documents?${query}`, (d) => d.id);

function Documents() {
  const [q, setQ] = useState("");
  const [picked, setPicked] = useState(new Set<string>());
  const [adding, setAdding] = useState(false);
  const list = useRecords(new URLSearchParams({ q }).toString());
  const toggle = (id: string) => {
    const next = new Set(picked);
    if (!next.delete(id)) next.add(id);
    setPicked(next);
  };
  return (
    <main>
      <h1 tabIndex={-1}>文件保存</h1>
      <Views on="" />
      <p className="quiet">平台會依文件類型保存到期限。你看得到文件資料，但不會因此看得到內容。</p>
      <form
        className="tools"
        role="search"
        aria-label="找文件"
        onSubmit={(e) => {
          e.preventDefault();
          setQ(text(new FormData(e.currentTarget), "q"));
        }}
      >
        <input name="q" type="search" aria-label="找文件" placeholder="搜尋檔名" />
        <button>
          <Icon of={Search} />
          尋找
        </button>
      </form>
      {picked.size > 0 && (
        <div className="picked">
          <strong role="status">已選取 {picked.size} 份文件</strong>
          <button type="button" className="primary" onClick={() => setAdding(true)}>
            <Icon of={Scale} />
            加入保留
          </button>
          <button type="button" onClick={() => setPicked(new Set())}>
            取消選取
          </button>
        </div>
      )}
      {!list.items ? <Loading error={list.error} /> : list.items.length ? <Table items={list.items} picked={picked} toggle={toggle} /> : <p className="quiet">{q ? "沒有符合的文件。" : "還沒有文件。"}</p>}
      {list.items && <Problem error={list.error} />}
      <More list={list} />
      {adding && <Freeze ids={[...picked]} onClose={() => setAdding(false)} />}
    </main>
  );
}

function Freeze({ ids, onClose }: { ids: string[]; onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const holds = useData<Hold[]>("/api/records/holds");
  const open = holds.data?.filter((h) => !h.releasedAt);
  const from = new URLSearchParams(location.search).get("hold") ?? undefined;
  return (
    <Dialog title="加入保留" onClose={onClose}>
      {!open ? (
        <Loading error={holds.error} />
      ) : !open.length ? (
        <div className="stack">
          <p>目前沒有進行中的保留。先說明為什麼要保留，再回來選取文件。</p>
          <Link className="button primary" href="/admin/records/holds">
            前往建立保留
          </Link>
        </div>
      ) : (
        <form
          className="stack"
          onSubmit={onSubmit(async (form) => {
            const id = text(form, "hold");
            await request("POST", `/api/records/holds/${id}/documents`, { documentIds: ids });
            navigate(`/admin/records/holds/${id}`);
          })}
        >
          <p>選取的 {ids.length} 份文件會立即凍結。使用中的文件仍然可以閱讀和上傳新版，但舊版本都會留著。</p>
          <Field label="保留">
            <select name="hold" defaultValue={from}>
              {open.map((h) => (
                <option key={h.id} value={h.id}>
                  {h.name}
                </option>
              ))}
            </select>
          </Field>
          <Problem error={error} />
          <div className="line">
            <button className="primary" disabled={busy}>
              <Icon of={Scale} />
              凍結 {ids.length} 份文件
            </button>
            <button type="button" onClick={onClose}>
              取消
            </button>
          </div>
        </form>
      )}
    </Dialog>
  );
}

function Holds() {
  const { data, error } = useData<Hold[]>("/api/records/holds");
  const [making, setMaking] = useState(false);
  return (
    <main>
      <header className="place">
        <h1 tabIndex={-1}>文件保存</h1>
        <button type="button" className="primary" onClick={() => setMaking(true)}>
          <Icon of={Plus} />
          建立保留
        </button>
      </header>
      <Views on="holds" />
      <p className="quiet">遇到爭議、訴訟或主管機關調查時，用「保留」凍結相關文件。保留期間任何人都不能刪除、銷毀或蓋掉它們。</p>
      {!data ? (
        <Loading error={error} />
      ) : data.length ? (
        <ul className="holds">
          {data.map((h) => (
            <li key={h.id} className={h.releasedAt ? "over-now" : undefined}>
              <span className="tile">
                <Icon of={h.releasedAt ? LockOpen : Scale} />
              </span>
              <span>
                <Link href={`/admin/records/holds/${h.id}`}>{h.name}</Link>
                <span>{h.reason}</span>
                <small>
                  {h.createdBy}，{when(h.at, true)} 建立{h.releasedAt && `；${h.releasedBy}，${when(h.releasedAt, true)} 解除`}
                </small>
              </span>
              <span>
                <strong>{h.documents}</strong> 份文件
              </span>
            </li>
          ))}
        </ul>
      ) : (
        <p className="quiet">目前沒有保留。</p>
      )}
      {making && <NewHold onClose={() => setMaking(false)} />}
    </main>
  );
}

function NewHold({ onClose }: { onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title="建立保留" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          const made = await request<Hold>("POST", "/api/records/holds", { name: text(form, "name"), reason: text(form, "reason") });
          navigate(`/admin/records/holds/${made.id}`);
        })}
      >
        <Field label="名稱" hint="只有文管人員看得到名稱和原因。">
          <input name="name" required maxLength={100} />
        </Field>
        <Field label="原因">
          <textarea name="reason" required maxLength={500} rows={3} />
        </Field>
        <p className="quiet">建立後，再選取要保留的文件。</p>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy}>
            建立保留
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

function OneHold({ id }: { id: string }) {
  const { data, error, reload } = useData<Hold[]>("/api/records/holds");
  const list = useRecords(`holdId=${id}`);
  const [releasing, setReleasing] = useState(false);
  const hold = data?.find((h) => h.id === id);
  if (!hold)
    return (
      <main>
        <Crumb href="/admin/records/holds" name="保留" />
        {data ? <h1 tabIndex={-1}>找不到這項保留</h1> : <Loading error={error} />}
      </main>
    );
  return (
    <main>
      <Crumb href="/admin/records/holds" name="保留" />
      <header className="place">
        <h1 tabIndex={-1}>{hold.name}</h1>
        {!hold.releasedAt && (
          <>
            <Link className="button" href={`/admin/records?hold=${id}`}>
              <Icon of={Plus} />
              加入文件
            </Link>
            <button type="button" className="danger" onClick={() => setReleasing(true)}>
              <Icon of={LockOpen} />
              解除保留
            </button>
          </>
        )}
      </header>
      <section className="facts">
        <dl>
          <dt>原因</dt>
          <dd className="said">{hold.reason}</dd>
          <dt>建立</dt>
          <dd>
            {hold.createdBy}，{when(hold.at)}
          </dd>
          <dt>狀態</dt>
          <dd>{hold.releasedAt ? `${hold.releasedBy}，${when(hold.releasedAt)} 解除` : "保留中"}</dd>
          {hold.releaseNote && (
            <>
              <dt>解除原因</dt>
              <dd className="said">{hold.releaseNote}</dd>
            </>
          )}
        </dl>
      </section>
      <section>
        <h2>{hold.releasedAt ? `曾經凍結的 ${hold.documents} 份文件` : `凍結的 ${hold.documents} 份文件`}</h2>
        {!list.items ? <Loading error={list.error} /> : list.items.length ? <Table items={list.items} /> : <p className="quiet">{hold.documents ? "這些文件在解除保留後已經銷毀。" : "還沒有文件。用「加入文件」選取要保留的文件。"}</p>}
        <More list={list} />
      </section>
      {releasing && (
        <Release
          hold={hold}
          onClose={() => setReleasing(false)}
          onDone={() => {
            reload();
            list.reload();
          }}
        />
      )}
    </main>
  );
}

function Release({ hold, onClose, onDone }: { hold: Hold; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title={`解除「${hold.name}」`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", `/api/records/holds/${hold.id}/release`, { note: text(form, "note") });
          onDone();
          onClose();
        })}
      >
        <p>解除後，這 {hold.documents} 份文件會回到一般的保存規則。屬於其他保留的文件仍然凍結。解除後不能恢復，需要時得重新建立。</p>
        <Field label="解除原因">
          <textarea name="note" required maxLength={500} rows={3} />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className="danger" disabled={busy}>
            <Icon of={LockOpen} />
            解除保留
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

export const Crumb = ({ href, name }: { href: string; name: string }) => (
  <nav className="crumb" aria-label="位置">
    <Link href={href}>{name}</Link>
  </nav>
);

function Certificates() {
  const { data, error } = useData<S<"CertificateView">[]>("/api/records/certificates");
  return (
    <main>
      <h1 tabIndex={-1}>文件保存</h1>
      <Views on="certificates" />
      <p className="quiet">銷毀後內容無法救回，這裡留下銷毀了什麼、由誰核准，以及每個版本的摘要。</p>
      {!data ? (
        <Loading error={error} />
      ) : data.length ? (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>文件</th>
                <th className="wide">類型</th>
                <th className="wide">申請與核准</th>
                <th className="wide">銷毀時間</th>
                <th>動作</th>
              </tr>
            </thead>
            <tbody>
              {data.map((c) => (
                <tr key={c.approvalId}>
                  <td className="name">
                    <strong>{c.name}</strong>
                    <small>{c.spaceName}</small>
                  </td>
                  <td className="wide">{c.type ?? "沒有類型"}</td>
                  <td className="wide">
                    {c.requestedBy}
                    <small>核准：{c.approvedBy.join("、")}</small>
                  </td>
                  <td className="wide">{when(c.at)}</td>
                  <td>
                    <Link className="button" href={`/admin/records/certificates/${c.approvalId}`}>
                      <Icon of={ScrollText} />
                      查看證明
                    </Link>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="quiet">還沒有銷毀過文件。</p>
      )}
    </main>
  );
}

function OneCertificate({ id }: { id: string }) {
  const { data, error } = useData<S<"CertificateView">[]>("/api/records/certificates");
  const one = data?.find((c) => c.approvalId === id);
  return (
    <main className="sheet-page">
      <Crumb href="/admin/records/certificates" name="銷毀證明" />
      <header className="place">
        <h1 tabIndex={-1}>銷毀證明</h1>
        {one && (
          <button type="button" onClick={() => print()}>
            <Icon of={Printer} />
            列印
          </button>
        )}
      </header>
      {one ? <Certificate of={one} /> : data ? <p>找不到這份證明。</p> : <Loading error={error} />}
    </main>
  );
}
