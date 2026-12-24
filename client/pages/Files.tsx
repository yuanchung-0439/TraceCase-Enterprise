import { useEffect, useState } from "react";
import { type Refusal, request, type S } from "../api";
import { Members } from "../Members";
import { Dialog, Field, Link, Loading, levelName, navigate, Problem, text, useAction, useData } from "../ui";
import { add, useUploadProgress } from "../uploads";
import { DocumentTable } from "./Home";

type Folder = S<"FolderView">;
type Space = S<"SpaceView">;
type Doc = S<"DocumentItem">;

const GROUPS: [Space["kind"], string][] = [
  ["Department", "部門"],
  ["Project", "專案"],
  ["Company", "全公司"],
  ["Personal", "個人"],
];
const canEdit = (role?: S<"SpaceRole"> | null) => role === "Editor" || role === "Manager";

/** Parents first. A folder whose parent is hidden from this person is shown at the top. */
export function tree(folders: Folder[]) {
  const known = new Set(folders.map((f) => f.id));
  const below = (parent: string | null, depth: number): { folder: Folder; depth: number }[] =>
    folders
      .filter((f) => (f.parentId && known.has(f.parentId) ? f.parentId : null) === parent)
      .flatMap((folder) => [{ folder, depth }, ...below(folder.id, depth + 1)]);
  return below(null, 0);
}

/** Keeps a place the person cannot see as a choice, so saving something else never moves the item. */
export function FolderOptions({ folders, current }: { folders: Folder[]; current?: string | null }) {
  return (
    <>
      {current && !folders.some((f) => f.id === current) && <option value={current}>目前的位置（你沒有檢視權限）</option>}
      <option value="">空間最上層</option>
      {tree(folders).map(({ folder, depth }) => (
        <option key={folder.id} value={folder.id}>
          {"　".repeat(depth) + folder.name}
        </option>
      ))}
    </>
  );
}

export function Files({ place, folderId, query, spaces, reloadSpaces }: { place?: string; folderId?: string; query: string; spaces?: Space[]; reloadSpaces: () => void }) {
  const special = place === "shared" || place === "trash" ? place : undefined;
  const first = spaces?.[0]?.id;
  useEffect(() => {
    if (!place && first) navigate(`/files/${first}`, true);
  }, [place, first]);
  const space = spaces?.find((s) => s.id === place);
  const folders = useData<Folder[]>(space ? `/api/spaces/${space.id}/folders` : null);
  const [creating, setCreating] = useState(false);
  return (
    <div className="files">
      <nav className="tree" aria-label="空間與資料夾">
        {GROUPS.map(([kind, label]) => {
          const list = spaces?.filter((s) => s.kind === kind) ?? [];
          return (
            list.length > 0 && (
              <section key={kind}>
                <h2>{label}</h2>
                <ul>
                  {list.map((s) => (
                    <li key={s.id}>
                      <Link href={`/files/${s.id}`} current={s.id === place && !folderId}>
                        {s.name}
                      </Link>
                      {s.id === place && folders.data && folders.data.length > 0 && (
                        <ul>
                          {tree(folders.data).map(({ folder, depth }) => (
                            <li key={folder.id} data-depth={Math.min(depth, 5)}>
                              <Link href={`/files/${s.id}/${folder.id}`} current={folder.id === folderId}>
                                {folder.name}
                              </Link>
                            </li>
                          ))}
                        </ul>
                      )}
                    </li>
                  ))}
                </ul>
              </section>
            )
          );
        })}
        <section>
          <h2>其他</h2>
          <ul>
            <li>
              <Link href="/files/shared" current={special === "shared"}>
                與我分享
              </Link>
            </li>
            <li>
              <Link href="/files/trash" current={special === "trash"}>
                回收桶
              </Link>
            </li>
          </ul>
        </section>
        <button type="button" onClick={() => setCreating(true)}>
          建立專案空間
        </button>
      </nav>
      {special ? (
        <Special key={special} kind={special} />
      ) : space ? (
        <Place key={space.id + folderId + query} space={space} folders={folders} folder={folders.data?.find((f) => f.id === folderId)} folderId={folderId} query={query} />
      ) : (
        <main>
          {spaces && place ? (
            <>
              <h1 tabIndex={-1}>找不到這個空間</h1>
              <p>它可能已移除，或你沒有權限。請從左側選擇其他空間，或洽空間管理者。</p>
            </>
          ) : (
            <Loading />
          )}
        </main>
      )}
      {creating && <NewProject onClose={() => setCreating(false)} reload={reloadSpaces} />}
    </div>
  );
}

function NewProject({ onClose, reload }: { onClose: () => void; reload: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title="建立專案空間" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          const space = await request<Space>("POST", "/api/spaces", { kind: "Project", name: text(form, "name") });
          reload();
          onClose();
          navigate(`/files/${space.id}`);
        })}
      >
        <p>你會成為管理者，之後可以加入任何部門的人員。</p>
        <Field label="專案名稱">
          <input name="name" required maxLength={100} />
        </Field>
        <Problem error={error} />
        <button className="primary" disabled={busy}>
          建立專案空間
        </button>
      </form>
    </Dialog>
  );
}

/** Loads the next 50 on request and joins them to the first page. */
function useMore(path: string) {
  const first = useData<S<"PageOfDocumentItem">>(path, (d) => d.items.some((i) => i.pending === "Checking"));
  const [pages, setPages] = useState(0);
  const [rest, setRest] = useState<{ items: Doc[]; next: string | null }>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<Refusal>();
  const start = first.data?.next ?? null;
  // When the first page changes, rows move across its end. Loading the rest again keeps every row.
  useEffect(() => {
    if (!pages || !start) return setRest(undefined);
    let live = true;
    const load = async () => {
      const items: Doc[] = [];
      let next: string | null = start;
      for (let i = 0; i < pages && next; i++) {
        const page: S<"PageOfDocumentItem"> = await request("GET", `${path}${path.includes("?") ? "&" : "?"}cursor=${next}`);
        items.push(...page.items);
        next = page.next;
      }
      if (live) setRest({ items, next });
    };
    setBusy(true);
    setError(undefined);
    load()
      .catch((e: Refusal) => live && setError(e))
      .finally(() => live && setBusy(false));
    return () => {
      live = false;
    };
  }, [path, pages, start]);
  const next = rest ? rest.next : start;
  const seen = new Set(first.data?.items.map((i) => i.id));
  return {
    items: first.data && [...first.data.items, ...(rest?.items.filter((i) => !seen.has(i.id)) ?? [])],
    error: first.error ?? error,
    reload: first.reload,
    more: next ? () => setPages(pages + 1) : undefined,
    busy,
  };
}

function List({ list, empty, ...table }: { list: ReturnType<typeof useMore>; empty: React.ReactNode; place?: boolean; actions?: (d: Doc) => React.ReactNode }) {
  if (!list.items) return <Loading error={list.error} />;
  if (!list.items.length) return <div className="empty">{empty}</div>;
  return (
    <>
      <DocumentTable items={list.items} {...table} />
      <Problem error={list.error} />
      {list.more && (
        <button type="button" disabled={list.busy} onClick={list.more}>
          載入更多
        </button>
      )}
    </>
  );
}

function Special({ kind }: { kind: "shared" | "trash" }) {
  const list = useMore(`/api/documents?scope=${kind === "shared" ? "Shared" : "Trash"}`);
  const { busy, error, run } = useAction();
  return (
    <main>
      <h1 tabIndex={-1}>{kind === "shared" ? "與我分享" : "回收桶"}</h1>
      <Problem error={error} />
      <List
        list={list}
        empty={kind === "shared" ? <p>其他人直接分享給你的文件會出現在這裡。</p> : <p>回收桶是空的。</p>}
        actions={
          kind === "trash"
            ? (d) => (
                <button type="button" disabled={busy} aria-label={`還原 ${d.name}`} onClick={() => void run(() => request("POST", `/api/documents/${d.id}/restore`).then(list.reload))}>
                  還原
                </button>
              )
            : undefined
        }
      />
    </main>
  );
}

function Place({
  space,
  folders,
  folder,
  folderId,
  query,
}: {
  space: Space;
  folders: { data?: Folder[]; error?: Refusal; reload: () => void };
  folder?: Folder;
  folderId?: string;
  query: string;
}) {
  const here = `/files/${space.id}${folderId ? `/${folderId}` : ""}`;
  const params = new URLSearchParams({ spaceId: space.id });
  if (query) params.set("q", query);
  else if (folderId) params.set("folderId", folderId);
  const list = useMore(`/api/documents?${params}`);
  const progress = useUploadProgress();
  useEffect(list.reload, [progress, list.reload]);
  const [level, setLevel] = useState("");
  const [over, setOver] = useState(false);
  const [dialog, setDialog] = useState<"new" | "folder" | "members">();
  const role = folderId ? folder?.role : space.role;
  const editable = canEdit(role) && !query;
  const send = (files: Iterable<File>) => add(files, { spaceId: space.id, folderId: folderId ?? null, level: level || undefined });

  if (folderId && folders.data && !folder)
    return (
      <main>
        <h1 tabIndex={-1}>找不到這個資料夾</h1>
        <p>它可能已移除，或你沒有權限。</p>
      </main>
    );
  return (
    <main
      data-drop={editable || undefined}
      className={over ? "over" : undefined}
      onDragOver={(e) => {
        if (!editable) return;
        e.preventDefault();
        setOver(true);
      }}
      onDragLeave={(e) => e.currentTarget.contains(e.relatedTarget as Node) || setOver(false)}
      onDrop={(e) => {
        if (!editable) return;
        e.preventDefault();
        setOver(false);
        send(e.dataTransfer.files);
      }}
    >
      <header className="place">
        <h1 tabIndex={-1}>{folder?.name ?? space.name}</h1>
        {folder?.restricted && <span className="tag">獨立授權</span>}
        {editable && (
          <label className="button primary">
            上傳檔案
            <input
              type="file"
              multiple
              onChange={(e) => {
                send([...e.target.files!]);
                e.target.value = "";
              }}
            />
          </label>
        )}
      </header>
      <div className="tools">
        <form
          role="search"
          onSubmit={(e) => {
            e.preventDefault();
            const q = text(new FormData(e.currentTarget), "q");
            navigate(here + (q ? `?q=${encodeURIComponent(q)}` : ""));
          }}
        >
          <input key={query} name="q" type="search" defaultValue={query} aria-label={`在${space.name}找檔名`} placeholder="找檔名" />
          <button>尋找</button>
        </form>
        {editable && (
          <label className="inline">
            上傳時的分級
            <select value={level} onChange={(e) => setLevel(e.target.value)}>
              <option value="">自動判定</option>
              {(["L1", "L2", "L3", "L4"] as const).map((l) => (
                <option key={l} value={l}>
                  至少 {levelName(l)}
                </option>
              ))}
            </select>
          </label>
        )}
        {editable && (
          <button type="button" onClick={() => setDialog("new")}>
            新增資料夾
          </button>
        )}
        {editable && folder && (
          <button type="button" onClick={() => setDialog("folder")}>
            資料夾設定
          </button>
        )}
        {space.role === "Manager" && space.kind !== "Personal" && (!folder || folder.restricted) && (
          <button type="button" onClick={() => setDialog("members")}>
            成員
          </button>
        )}
      </div>
      {query && (
        <p className="quiet">
          「{query}」的結果，包含所有資料夾。 <Link href={here}>清除</Link>
        </p>
      )}
      <List
        list={list}
        place={false}
        empty={
          query ? (
            <p>沒有檔名符合的文件。</p>
          ) : (
            <>
              <h2>這裡還沒有文件</h2>
              <p>{editable ? "把檔案拖曳到這裡，或使用「上傳檔案」。檔案通過安全檢測後，其他成員就能看到。" : "有編輯權限的成員上傳後，文件會出現在這裡。"}</p>
            </>
          )
        }
      />
      {dialog === "new" && <FolderDialog space={space} parentId={folderId} folders={folders} onClose={() => setDialog(undefined)} />}
      {dialog === "folder" && <FolderDialog space={space} folder={folder} folders={folders} onClose={() => setDialog(undefined)} />}
      {dialog === "members" && (
        <Dialog title={`${folder?.name ?? space.name}的成員`} onClose={() => setDialog(undefined)}>
          <Members
            path={`/api/spaces/${space.id}/grants`}
            folderId={folder?.id}
            label="加入成員"
            action="加入"
            roles={folder ? ["Viewer", "Editor"] : ["Viewer", "Editor", "Manager"]}
            empty="目前只有空間管理者能看到這個資料夾。"
          />
        </Dialog>
      )}
    </main>
  );
}

function FolderDialog({ space, folder, parentId, folders, onClose }: { space: Space; folder?: Folder; parentId?: string; folders: { data?: Folder[]; reload: () => void }; onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const title = folder ? "資料夾設定" : "新增資料夾";
  return (
    <Dialog title={title} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          const parent = text(form, "parent") || null;
          if (folder) {
            const restricted = space.role === "Manager" ? form.has("restricted") : folder.restricted;
            await request("PATCH", `/api/folders/${folder.id}`, { name: text(form, "name"), restricted, parentId: parent }, folder.revision);
          } else await request("POST", "/api/folders", { spaceId: space.id, name: text(form, "name"), parentId: parent });
          folders.reload();
          onClose();
        })}
      >
        <Field label="名稱">
          <input name="name" required maxLength={100} defaultValue={folder?.name} />
        </Field>
        <Field label="位置">
          <select name="parent" defaultValue={folder?.parentId ?? parentId ?? ""}>
            <FolderOptions folders={folders.data ?? []} current={folder?.parentId} />
          </select>
        </Field>
        {folder && space.role === "Manager" && (
          <label className="check">
            <input type="checkbox" name="restricted" defaultChecked={folder.restricted} />
            獨立授權：只有另外加入的成員與空間管理者能看到
          </label>
        )}
        {folder?.restricted && <p className="quiet">取消獨立授權會移除這個資料夾的成員設定，空間成員都會看到內容。</p>}
        <Problem error={error} />
        <button className="primary" disabled={busy}>
          {folder ? "儲存" : "新增資料夾"}
        </button>
      </form>
    </Dialog>
  );
}
