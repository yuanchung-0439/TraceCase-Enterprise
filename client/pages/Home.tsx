import { useEffect, useState } from "react";
import { Check, Lock, PenLine, Plus, SquarePen, TriangleAlert, Upload } from "lucide-react";
import { request, type S } from "../api";
import { DueReviews, Leavers } from "../Governance";
import { announce, useChanges } from "../live";
import { inOrder, NewProject } from "../Side";
import { isLate } from "../Trail";
import { Dialog, dueOn, elsewhere, Field, FileButton, FileMark, Icon, isOverdue, LevelMark, Link, Loading, navigate, Problem, Rings, SafetyMark, SPACES, longToday, useAction, useData, when } from "../ui";
import { add, useUploadProgress } from "../uploads";

type Doc = S<"DocumentItem">;
type Space = S<"SpaceView">;

export const canEdit = (role?: S<"SpaceRole"> | null) => role === "Editor" || role === "Manager";
const greeting = (hour = new Date().getHours()) => (hour >= 5 && hour < 12 ? "早安" : hour >= 12 && hour < 18 ? "午安" : "晚安");

export function Home({ me, waiting = [], spaces, reloadSpaces }: { me: S<"MeView">; waiting?: S<"InboxItem">[]; spaces?: Space[]; reloadSpaces: () => void }) {
  const { data, error, reload } = useData<S<"PageOfDocumentItem">>("/api/documents", (d) => d.items.some((i) => i.pending === "Checking"));
  const progress = useUploadProgress();
  useEffect(reload, [progress, reload]);
  const tasks = useData<S<"TasksView">>("/api/tasks");
  useChanges(tasks.reload);
  const working = useData<S<"WorkView">[]>("/api/working");
  useChanges(working.reload);
  const reviewing = useData<S<"DueReview">[]>("/api/reviews/due").data ?? [];
  const leavers = useData<S<"HandoverView">[]>("/api/handovers");
  useChanges(leavers.reload);
  const [dialog, setDialog] = useState<"upload" | "project">();
  const blocked = data?.items.filter((d) => d.pending === "Blocked") ?? [];
  const reviews = waiting.filter((i) => i.kind === "Inspection").length;
  const cases = waiting.filter((i) => i.kind !== "Inspection");
  const late = cases.filter((i) => i.dueAt && isLate(i.dueAt)).length;
  const own = inOrder(spaces);
  const editable = own.filter((s) => canEdit(s.role));
  const given = tasks.data?.mine ?? [];
  const held = working.data?.filter((w) => w.kind === "Held").length ?? 0;
  const files = blocked.length + reviews + held;
  const parts = [cases.length && `${cases.length} 件簽核`, given.length && `${given.length} 件交辦`, files && `${files} 份文件`, reviewing.length && `${reviewing.length} 份複審`, leavers.data?.length && `${leavers.data.length} 件交接`].filter(Boolean);
  const todo = parts.length > 1 ? `${parts.slice(0, -1).join("、")}和 ${parts.at(-1)}` : parts[0];
  const away = elsewhere();
  const waits = cases.length + reviews + blocked.length > 0;
  return (
    <main className="home">
      <header className="hero">
        <Rings tones="jajgj" className="jade" />
        <div>
          <h1 tabIndex={-1}>
            {me.name}，{greeting()}
          </h1>
          <p>
            {longToday()}
            {away && `（${away}）`}
            {todo && `，有 ${todo}等你處理`}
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
      {waits && (
        <section>
          <h2>等你處理</h2>
          <ul className="todo">
            {cases.length > 0 && (
              <li className="sign">
                <Icon of={PenLine} />
                <span>
                  <strong>{cases.length} 件簽核</strong>等你決定{late > 0 && `，其中 ${late} 件已超過期限`}。
                </span>
                <Link href="/approvals">前往簽核</Link>
              </li>
            )}
            {reviews > 0 && (
              <li>
                <Icon of={TriangleAlert} />
                <span>有 {reviews} 個檔案等待人工查核。</span>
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
      {(given.length > 0 || !!working.data?.length) && (
        <div className="pair">
          {given.length > 0 && <Tasks tasks={given} />}
          {!!working.data?.length && <Working works={working.data} />}
        </div>
      )}
      {(reviewing.length > 0 || !!leavers.data?.length) && (
        <div className="pair">
          {reviewing.length > 0 && <DueReviews items={reviewing} />}
          {!!leavers.data?.length && <Leavers items={leavers.data} reload={leavers.reload} />}
        </div>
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

function Tasks({ tasks }: { tasks: S<"TaskView">[] }) {
  const { busy, error, run } = useAction();
  return (
    <section aria-label="交辦給你">
      <h2>交辦給你</h2>
      <ul className="panel tasks">
        {tasks.map((t) => (
          <li key={t.id}>
            <Link href={`/documents/${t.documentId}?talk=1`}>
              <strong>{t.body}</strong>
              <small>
                {t.person}交辦，{t.documentName}
              </small>
            </Link>
            <span className={isOverdue(t.dueOn) ? "late" : "quiet"}>{dueOn(t.dueOn)}</span>
            <button type="button" aria-label={`完成「${t.body}」`} disabled={busy} onClick={() => void run(() => request("PUT", `/api/comments/${t.id}/done`, { done: true }).then(announce))}>
              <Icon of={Check} />
              完成
            </button>
          </li>
        ))}
      </ul>
      <Problem error={error} />
    </section>
  );
}

function Working({ works }: { works: S<"WorkView">[] }) {
  return (
    <section aria-label="你正在處理的文件">
      <h2>你正在處理的文件</h2>
      <ul className="panel tasks">
        {works.map((w) => {
          const editing = w.kind === "Editing";
          const act = w.kind === "Held" ? "查看原因" : editing ? "繼續編輯" : "查看";
          return (
            <li key={w.documentId + w.kind}>
              <FileMark name={w.name} />
              <span className="what">
                <strong>{w.name}</strong>
                <small className={w.kind === "Held" ? "late" : undefined}>
                  {w.kind === "Held" ? `沒有成為新版本，保留到 ${when(w.until!, true).split(" ")[0]}` : w.kind === "Editing" ? `線上編輯中${w.with.length ? `，${w.with.join("、")}也在` : ""}` : `已簽出，${when(w.until!)} 自動歸還`}
                </small>
              </span>
              <Link className="button" href={`/documents/${w.documentId}${editing ? "/edit" : ""}`} aria-label={`${act} ${w.name}`}>
                <Icon of={editing ? SquarePen : w.kind === "Held" ? TriangleAlert : Lock} />
                {act}
              </Link>
            </li>
          );
        })}
      </ul>
    </section>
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
