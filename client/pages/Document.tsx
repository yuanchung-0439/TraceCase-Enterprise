import { type KeyboardEvent, type ReactNode, useEffect, useRef, useState } from "react";
import { ChevronLeft, ChevronRight, Download, Pencil, Trash2 } from "lucide-react";
import { request, type S } from "../api";
import { actionName, facts, resultName } from "../events";
import { Members } from "../Members";
import { PersonPicker, type Principal } from "../PersonPicker";
import type { Place } from "../Side";
import {
  Dialog,
  download,
  Field,
  FileButton,
  FileMark,
  Icon,
  LevelMark,
  levelName,
  Link,
  Loading,
  navigate,
  Problem,
  reasonText,
  Rings,
  SafetyIcon,
  SafetyMark,
  size,
  text,
  useAction,
  useData,
  when,
} from "../ui";
import { add, useUploadProgress } from "../uploads";
import { FolderOptions } from "./Files";

type Doc = S<"DocumentView">;
type Version = S<"VersionView">;

export function DocumentPage({ id, me, spaces, onPlace }: { id: string; me: string; spaces?: S<"SpaceView">[]; onPlace: (place?: Place) => void }) {
  const { data: doc, error, reload } = useData<Doc>(`/api/documents/${id}`, (d) => d.versions.some((v) => v.safety === "Checking" || v.preview === "Rendering"));
  const progress = useUploadProgress();
  useEffect(reload, [progress, reload]);
  const { spaceId, folderId } = doc ?? {};
  useEffect(() => {
    onPlace({ spaceId, folderId });
    return () => onPlace(undefined);
  }, [spaceId, folderId, onPlace]);
  if (error?.status === 404)
    return (
      <main className="lost">
        <Rings tones="jajgj" className="pale" />
        <h1 tabIndex={-1}>找不到文件</h1>
        <p>這份文件可能已移除，或你沒有檢視權限。如果有人給你這個網址，請對方分享文件給你。</p>
        <Link className="button primary" href="/files">
          回到文件
        </Link>
      </main>
    );
  if (!doc)
    return (
      <main>
        <Loading error={error} />
      </main>
    );
  return <Opened doc={doc} mine={me === doc.responsible.id} reload={reload} inSpace={spaces?.some((s) => s.id === doc.spaceId) ?? false} />;
}

function Opened({ doc, mine, reload, inSpace }: { doc: Doc; mine: boolean; reload: () => void; inSpace: boolean }) {
  const can = (action: string) => doc.actions.includes(action);
  const [chosen, setChosen] = useState<string>();
  const [dialog, setDialog] = useState<"edit" | "delete">();
  const [purposeFor, setPurposeFor] = useState<Version>();
  const { error, run } = useAction();
  const current = doc.versions.find((v) => v.number === doc.currentVersion);
  const version = doc.versions.find((v) => v.id === chosen) ?? current ?? doc.versions[0]!;
  const newest = doc.versions[0]!;
  const ending = doc.name.includes(".") ? doc.name.slice(doc.name.lastIndexOf(".")) : undefined;
  const approval = doc.downloadRule === "Approval";
  const save = (v: Version) => (doc.downloadRule === "Purpose" ? setPurposeFor(v) : void run(() => download(v.id)));

  const stopped = !current && newest.safety === "Blocked";
  const upload = can("edit") && (
    <FileButton
      accept={ending}
      onFiles={(files) => {
        add(files, { spaceId: doc.spaceId, folderId: doc.folderId, documentId: doc.id, baseVersion: doc.currentVersion });
        setChosen(undefined);
      }}
    >
      上傳新版
    </FileButton>
  );

  return (
    <main className="document">
      <header className="place">
        <p>{inSpace ? <Link href={`/files/${doc.spaceId}${doc.folderId ? `/${doc.folderId}` : ""}`}>{doc.spaceName}</Link> : doc.spaceName}</p>
        <div>
          <FileMark name={doc.name} />
          <h1 tabIndex={-1}>{doc.name}</h1>
        </div>
        {can("download") && !approval && (
          <button type="button" className={can("edit") ? undefined : "primary"} onClick={() => save(current!)}>
            <Icon of={Download} />
            下載
          </button>
        )}
        {can("edit") && (
          <>
            <button type="button" onClick={() => setDialog("edit")}>
              <Icon of={Pencil} />
              文件資料
            </button>
            <button type="button" onClick={() => setDialog("delete")}>
              <Icon of={Trash2} />
              刪除
            </button>
          </>
        )}
        {!stopped && upload}
      </header>
      <Problem error={error} />
      {approval && can("download") && <p className="notice">{levelName(doc.level)}文件需要主管核准才能下載，這項功能尚未開放。你可以在線上閱讀。</p>}
      {version !== newest && newest.safety !== "Available" && (
        <p className="notice">
          v{newest.number} <SafetyMark safety={newest.safety} /> {newest.safety !== "Checking" && reasonText(newest.reason)}
          {newest.reviewNote && ` 查核說明：${newest.reviewNote}`}
        </p>
      )}
      <div className="open">
        <section className="preview" aria-label="文件預覽">
          <header className={version.level ?? undefined}>
            <span>{version.level ? levelName(version.level) : "分級未定"}</span>
            <span>{doc.spaceName}</span>
          </header>
          <Preview key={version.id + version.preview + version.safety} version={version}>
            {stopped && upload}
          </Preview>
        </section>
        <Side doc={doc} version={version} choose={setChosen} save={approval ? undefined : save} mine={mine} />
      </div>
      {dialog === "edit" && <EditDialog doc={doc} onClose={() => setDialog(undefined)} reload={reload} />}
      {dialog === "delete" && (
        <Dialog title="刪除文件" onClose={() => setDialog(undefined)}>
          <p>「{doc.name}」與所有版本會移到回收桶，已分享的人也不能再開啟。有編輯權限的成員可以還原。</p>
          <div className="line">
            <button type="button" className="danger" onClick={() => void run(() => request("DELETE", `/api/documents/${doc.id}`).then(() => navigate(inSpace ? `/files/${doc.spaceId}` : "/")))}>
              移到回收桶
            </button>
            <button type="button" onClick={() => setDialog(undefined)}>
              取消
            </button>
          </div>
          <Problem error={error} />
        </Dialog>
      )}
      {purposeFor && <PurposeDialog version={purposeFor} onClose={() => setPurposeFor(undefined)} />}
    </main>
  );
}

function PurposeDialog({ version, onClose }: { version: Version; onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title="下載敏感文件" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await download(version.id, text(form, "purpose"));
          onClose();
        })}
      >
        <p>{version.level && <LevelMark level={version.level} />} 文件的用途會寫入稽核紀錄。下載後請妥善保管，不再需要時刪除。</p>
        <Field label="下載用途">
          <input name="purpose" required maxLength={200} placeholder="例如：十二月份結帳核對" />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy}>
            <Icon of={Download} />
            下載
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

function EditDialog({ doc, onClose, reload }: { doc: Doc; onClose: () => void; reload: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const folders = useData<S<"FolderView">[]>(`/api/spaces/${doc.spaceId}/folders`);
  const [responsible, setResponsible] = useState<Principal | null>({ kind: "Person", ...doc.responsible });
  if (!folders.data && !folders.error) return null;
  return (
    <Dialog title="文件資料" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          if (!responsible) return;
          await request(
            "PATCH",
            `/api/documents/${doc.id}`,
            // Someone who only received a share cannot see the folders, so the place stays as it is.
            { name: text(form, "name"), folderId: folders.data ? text(form, "folder") || null : doc.folderId, responsibleId: responsible.id, typeId: doc.type?.id ?? null },
            doc.revision,
          );
          reload();
          onClose();
        })}
      >
        <Field label="名稱">
          <input name="name" required maxLength={180} defaultValue={doc.name} />
        </Field>
        {folders.data && (
          <Field label="位置">
            <select name="folder" defaultValue={doc.folderId ?? ""}>
              <FolderOptions folders={folders.data} current={doc.folderId} />
            </select>
          </Field>
        )}
        <PersonPicker label="責任人" value={responsible} onChange={setResponsible} peopleOnly />
        <Problem error={error} />
        <button className="primary" disabled={busy || !responsible}>
          儲存
        </button>
      </form>
    </Dialog>
  );
}

/** What the page says while there is nothing to read. */
function Blank({ version, children }: { version: Version; children: ReactNode }) {
  const [title, note] = {
    Checking: ["正在檢測這個檔案", "通過後會自動開放。你可以離開這一頁，不影響檢測。"],
    NeedsReview: ["等待人工查核", reasonText(version.reason)],
    Blocked: ["這個檔案沒有開放", reasonText(version.reason)],
    Available: version.preview === "Rendering" ? ["正在產生預覽", "完成後會自動顯示。"] : ["這個版本沒有預覽", version.previewNotice ?? ""],
  }[version.safety] as [string, string];
  return (
    <div className="blank">
      <Rings tones="jajg" className="pale" />
      <span className={`seal ${version.safety}`}>
        <SafetyIcon safety={version.preview === "Rendering" ? "Checking" : version.safety} />
      </span>
      <h2>{title}</h2>
      <p>{note}</p>
      {version.reviewNote && version.safety === "Blocked" && <p>查核說明：{version.reviewNote}</p>}
      {children}
    </div>
  );
}

function Preview({ version, children }: { version: Version; children: ReactNode }) {
  const [number, setNumber] = useState(1);
  const ready = version.safety === "Available" && version.previewPages > 0;
  const { data: page, error } = useData<S<"PageView">>(ready ? `/api/versions/${version.id}/pages/${number}` : null);
  const stage = useRef<HTMLDivElement>(null);
  const turn = (by: number) => {
    setNumber(number + by);
    stage.current?.scrollTo(0, 0);
  };
  if (!ready) return <Blank version={version}>{children}</Blank>;
  return (
    <>
      <div className="stage" ref={stage} tabIndex={0} role="region" aria-label={`第 ${number} 頁內容`}>
        {page ? (
          <div className={`paper ${page.rows ? "grid" : ""}`}>
            {page.notice && <p className="notice">{page.notice}</p>}
            {page.image ? <img src={page.image} alt={page.text || `第 ${number} 頁`} /> : page.rows ? <Sheet rows={page.rows} /> : <pre>{page.text}</pre>}
            <Watermark text={page.watermark} />
          </div>
        ) : (
          <Loading error={error} />
        )}
      </div>
      {version.previewNotice && <p className="quiet">{version.previewNotice}</p>}
      <div className="pager">
        <button type="button" aria-label="上一頁" disabled={number <= 1} onClick={() => turn(-1)}>
          <Icon of={ChevronLeft} />
          <span>上一頁</span>
        </button>
        <span role="status">
          第 {number} 頁，共 {version.previewPages} 頁
        </span>
        <button type="button" aria-label="下一頁" disabled={number >= version.previewPages} onClick={() => turn(1)}>
          <span>下一頁</span>
          <Icon of={ChevronRight} />
        </button>
      </div>
    </>
  );
}

function Sheet({ rows }: { rows: string[][] }) {
  return (
    <table className="sheet">
      <tbody>
        {rows.map((row, i) => (
          <tr key={i}>
            {row.map((cell, j) => (
              <td key={j}>{cell}</td>
            ))}
          </tr>
        ))}
      </tbody>
    </table>
  );
}

const Watermark = ({ text }: { text: string }) => (
  <div className="watermark" aria-hidden="true">
    {Array.from({ length: 90 }, (_, i) => (
      <span key={i}>{text}</span>
    ))}
  </div>
);

function Side({ doc, version, choose, save, mine }: { doc: Doc; version: Version; choose: (id: string) => void; save?: (v: Version) => void; mine: boolean }) {
  const tabs = ["版本", "分享", "紀錄"] as const;
  const [tab, setTab] = useState<(typeof tabs)[number]>("版本");
  const move = (e: KeyboardEvent<HTMLDivElement>) => {
    const step = { ArrowRight: 1, ArrowLeft: -1 }[e.key];
    if (!step) return;
    const next = (tabs.indexOf(tab) + step + tabs.length) % tabs.length;
    setTab(tabs[next]!);
    (e.currentTarget.children[next] as HTMLElement).focus();
  };
  return (
    <aside aria-label="文件資訊">
      <dl>
        <dt>分級</dt>
        <dd>{version.level ? <LevelMark level={version.level} /> : version.safety === "Checking" ? "檢測後決定" : "未定"}</dd>
        <dt>責任人</dt>
        <dd>{doc.responsible.name}</dd>
        <dt>更新</dt>
        <dd>{when(doc.updatedAt)}</dd>
      </dl>
      <div role="tablist" aria-label="文件資訊分頁" onKeyDown={move}>
        {tabs.map((t) => (
          <button key={t} type="button" role="tab" id={`tab-${t}`} aria-selected={t === tab} aria-controls="side-panel" tabIndex={t === tab ? 0 : -1} onClick={() => setTab(t)}>
            {t}
          </button>
        ))}
      </div>
      <div role="tabpanel" id="side-panel" aria-labelledby={`tab-${tab}`}>
        {tab === "版本" ? (
          <ol className="versions">
            {doc.versions.map((v) => (
              <li key={v.id} className={v === version ? "shown" : undefined}>
                <div>
                  <strong>v{v.number}</strong> <LevelMark level={v.level} /> {v.safety !== "Available" && <SafetyMark safety={v.safety} />}
                  {v.number === doc.currentVersion && <span className="now">目前版本</span>}
                </div>
                <small>
                  {v.uploadedBy}，{when(v.createdAt)}，{size(v.size)}
                </small>
                {v !== version && v.safety !== "Available" && v.safety !== "Checking" && <p>{reasonText(v.reason)}</p>}
                {v.reviewNote && (v !== version || v.safety !== "Blocked") && <p>查核說明：{v.reviewNote}</p>}
                <div className="line">
                  {v !== version && (
                    <button type="button" className="plain" aria-label={`查看 v${v.number}`} onClick={() => choose(v.id)}>
                      查看
                    </button>
                  )}
                  {v.safety === "Available" && v.number !== doc.currentVersion && save && (
                    <button type="button" className="plain" aria-label={`下載 v${v.number}`} onClick={() => save(v)}>
                      下載
                    </button>
                  )}
                </div>
              </li>
            ))}
          </ol>
        ) : tab === "分享" ? (
          <>
            <p className="quiet">「{doc.spaceName}」的成員依空間權限存取。這裡列出另外分享的對象，上傳新版後會自動沿用。</p>
            {doc.actions.includes("share") ? (
              <>
                {!doc.actions.includes("shareOutside") && <p className="quiet">你可以分享給看得到這個位置的人，例如讓對方也能編輯；對方離開空間後，分享會自動失效。要給其他部門，請洽空間管理者。</p>}
                <Members path={`/api/documents/${doc.id}/shares`} label="分享給" action="分享" roles={["Viewer", "Editor"]} empty="尚未另外分享。" responsible={mine} />
              </>
            ) : (
              <p>{doc.currentVersion ? "只有可編輯的成員能查看與調整分享。" : "文件通過安全檢測後才能分享。"}</p>
            )}
          </>
        ) : doc.actions.includes("edit") ? (
          <Events id={doc.id} />
        ) : (
          <p>只有可編輯的成員能查看紀錄。</p>
        )}
      </div>
    </aside>
  );
}

function Events({ id }: { id: string }) {
  const { data, error } = useData<S<"EventView">[]>(`/api/documents/${id}/events`);
  if (!data) return <Loading error={error} />;
  return (
    <ol className="events">
      {data.map((e) => (
        <li key={e.id}>
          <strong>{actionName(e.action)}</strong>
          {e.result !== "ok" && `：${resultName(e.result)}`}
          {e.versionNumber && ` v${e.versionNumber}`}
          <small>
            {e.actorName ?? "系統"}，{when(e.at)}
          </small>
          {facts(e) && <small>{facts(e)}</small>}
        </li>
      ))}
    </ol>
  );
}
