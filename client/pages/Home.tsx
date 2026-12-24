import { useEffect, useState } from "react";
import { Plus, TriangleAlert, Upload } from "lucide-react";
import type { S } from "../api";
import { inOrder, NewProject } from "../Side";
import { Dialog, Field, FileButton, FileMark, Icon, LevelMark, Link, Loading, navigate, Rings, SafetyMark, SPACES, today, useData, when } from "../ui";
import { add, useUploadProgress } from "../uploads";

type Doc = S<"DocumentItem">;
type Space = S<"SpaceView">;

export const canEdit = (role?: S<"SpaceRole"> | null) => role === "Editor" || role === "Manager";
const greeting = (hour = new Date().getHours()) => (hour >= 5 && hour < 12 ? "早安" : hour >= 12 && hour < 18 ? "午安" : "晚安");

export function Home({ me, spaces, reloadSpaces }: { me: S<"MeView">; spaces?: Space[]; reloadSpaces: () => void }) {
  const { data, error, reload } = useData<S<"PageOfDocumentItem">>("/api/documents", (d) => d.items.some((i) => i.pending === "Checking"));
  const security = me.duties.includes("Security");
  const reviews = useData<S<"ReviewItem">[]>(security ? "/api/reviews" : null);
  const progress = useUploadProgress();
  useEffect(reload, [progress, reload]);
  const [dialog, setDialog] = useState<"upload" | "project">();
  const blocked = data?.items.filter((d) => d.pending === "Blocked") ?? [];
  const waiting = reviews.data?.filter((r) => !r.mine).length ?? 0;
  const own = inOrder(spaces);
  const editable = own.filter((s) => canEdit(s.role));
  const count = blocked.length + waiting;
  return (
    <main className="home">
      <header className="hero">
        <Rings tones="jajgj" className="jade" />
        <div>
          <h1 tabIndex={-1}>
            {me.name}，{greeting()}
          </h1>
          <p>
            {today()}
            {count > 0 && `，有 ${count} 份文件等你處理`}
          </p>
        </div>
        {editable.length > 0 && (
          <button type="button" className="primary" onClick={() => setDialog("upload")}>
            <Icon of={Upload} />
            上傳檔案
          </button>
        )}
      </header>
      <nav className="cards" aria-label="我的空間">
        {own.map((s) => (
          <Link key={s.id} href={`/files/${s.id}`} className={`card ${s.kind}`} title={s.name}>
            <Rings tones="jjj" />
            <span className="tile">
              <Icon of={SPACES[s.kind].icon} />
            </span>
            <span>
              <strong>{s.name}</strong>
              <small>{SPACES[s.kind].name}</small>
            </span>
          </Link>
        ))}
        <button type="button" className="new" onClick={() => setDialog("project")}>
          <Icon of={Plus} />
          <span>
            建立
            <br />
            專案空間
          </span>
        </button>
      </nav>
      {count > 0 && (
        <section>
          <h2>等你處理</h2>
          <ul className="todo">
            {waiting > 0 && (
              <li>
                <Icon of={TriangleAlert} />
                <span>有 {waiting} 個檔案等待人工查核。</span>
                <Link href="/admin/reviews">開始查核</Link>
              </li>
            )}
            {blocked.map((d) => (
              <li key={d.id}>
                <Icon of={TriangleAlert} />
                <span>
                  <strong>{d.name}</strong> 沒有通過安全檢測，{d.currentVersion ? "新版沒有開放。" : "沒有開放。"}
                </span>
                <Link href={`/documents/${d.id}`} aria-label={`查看 ${d.name} 沒有開放的原因`}>
                  查看原因
                </Link>
              </li>
            ))}
          </ul>
        </section>
      )}
      <section>
        <h2>最近文件</h2>
        {!data ? (
          <Loading error={error} />
        ) : data.items.length ? (
          <DocumentTable items={data.items.slice(0, 12)} show={["status", "place", "time"]} />
        ) : (
          <p className="quiet">還沒有文件。選擇一個空間，上傳第一份檔案。</p>
        )}
      </section>
      {dialog === "upload" && <UploadTo spaces={editable} onClose={() => setDialog(undefined)} />}
      {dialog === "project" && <NewProject onClose={() => setDialog(undefined)} reload={reloadSpaces} />}
    </main>
  );
}

function UploadTo({ spaces, onClose }: { spaces: Space[]; onClose: () => void }) {
  const [to, setTo] = useState(spaces[0]!.id);
  return (
    <Dialog title="上傳檔案" onClose={onClose}>
      <div className="stack">
        <p>{spaces.find((s) => s.id === to)?.kind === "Personal" ? "只有你看得到，需要時可以分享個別文件。" : "檔案通過安全檢測後，這個空間的成員就能看到。"}</p>
        <Field label="空間">
          <select value={to} onChange={(e) => setTo(e.target.value)}>
            {spaces.map((s) => (
              <option key={s.id} value={s.id}>
                {s.name}
              </option>
            ))}
          </select>
        </Field>
        <div className="line">
          <FileButton
            multiple
            onFiles={(files) => {
              if (!files.length) return;
              add(files, { spaceId: to, folderId: null });
              onClose();
              navigate(`/files/${to}`);
            }}
          >
            選擇檔案
          </FileButton>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </div>
    </Dialog>
  );
}

const COLUMNS = {
  status: { name: "狀態", cell: (d: Doc) => <SafetyMark safety={d.pending ?? "Available"} newer={d.currentVersion !== null} /> },
  place: { name: "空間", cell: (d: Doc) => d.spaceName },
  person: { name: "責任人", cell: (d: Doc) => d.responsibleName },
  time: {
    name: "更新",
    cell: (d: Doc) => (
      <time dateTime={d.updatedAt} title={when(d.updatedAt)}>
        {when(d.updatedAt, true)}
      </time>
    ),
  },
};
export type Column = keyof typeof COLUMNS;

/** On a phone the same cells fold into two lines, so nothing is left out of reach. */
export function DocumentTable({ items, show, actions }: { items: Doc[]; show: Column[]; actions?: (d: Doc) => React.ReactNode }) {
  return (
    <div className="panel">
      <table className="documents">
        <thead>
          <tr>
            <th>名稱</th>
            <th>分級</th>
            {show.map((c) => (
              <th key={c}>{COLUMNS[c].name}</th>
            ))}
            {actions && <th>動作</th>}
          </tr>
        </thead>
        <tbody>
          {items.map((d) => (
            <tr
              key={d.id}
              className={d.deletedAt ? undefined : "opens"}
              // The link inside stays the way in for the keyboard and for new tabs.
              onClick={(e) => {
                if (d.deletedAt || (e.target as Element).closest("a, button") || getSelection()?.toString()) return;
                navigate(`/documents/${d.id}`);
              }}
            >
              <td className="name">
                <FileMark name={d.name} />
                <span>
                  {d.deletedAt ? <strong>{d.name}</strong> : <Link href={`/documents/${d.id}`}>{d.name}</Link>}
                  {d.currentVersion && <small>v{d.currentVersion}</small>}
                </span>
              </td>
              <td className="grade">{d.currentVersion ? <LevelMark level={d.level} /> : <span className="quiet">未定</span>}</td>
              {show.map((c) => (
                <td key={c} className={c}>
                  {COLUMNS[c].cell(d)}
                </td>
              ))}
              {actions && <td className="act">{actions(d)}</td>}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
