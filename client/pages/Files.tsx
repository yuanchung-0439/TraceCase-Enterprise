import { useEffect, useState } from "react";
import { Folder as FolderIcon, FolderLock, FolderPlus, RotateCcw, Settings2, Upload, Users } from "lucide-react";
import { type Refusal, request, type S } from "../api";
import { Members } from "../Members";
import { type Folder, inOrder, tree } from "../Side";
import { Dialog, Field, FileButton, Icon, Link, Loading, levelName, Problem, Rings, SPACES, text, useAction, useData } from "../ui";
import { add, useUploadProgress } from "../uploads";
import { canEdit, type Column, DocumentTable } from "./Home";

type Space = S<"SpaceView">;
type Doc = S<"DocumentItem">;
interface Folders {
  data?: Folder[];
  error?: Refusal;
  reload: () => void;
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

export function Files({ place, folderId, query, spaces, folders }: { place?: string; folderId?: string; query: string; spaces?: Space[]; folders: Folders }) {
  const space = spaces?.find((s) => s.id === place);
  if (query) return <Found key={place + query} place={place} query={query} spaces={spaces} />;
  if (!place) return <Listing key="all" title="文件" path="/api/documents" show={["status", "place", "time"]} empty="還沒有文件。選擇一個空間，上傳第一份檔案。" />;
  if (place === "shared")
    return <Listing key={place} title="與我分享" path="/api/documents?scope=Shared" show={["status", "place", "person", "time"]} empty="其他人直接分享給你的文件會出現在這裡。" />;
  if (place === "trash") return <Trash />;
  if (space) return <Inside key={space.id + folderId} space={space} folders={folders} folder={folders.data?.find((f) => f.id === folderId)} folderId={folderId} />;
  if (!spaces)
    return (
      <main>
        <Loading />
      </main>
    );
  return (
    <main className="lost">
      <Rings tones="jajgj" className="pale" />
      <h1 tabIndex={-1}>找不到這個空間</h1>
      <p>它可能已移除，或你沒有權限。請選擇其他空間，或洽空間管理者。</p>
      <Link className="button primary" href="/files">
        回到文件
      </Link>
    </main>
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

function List({ list, empty, ...table }: { list: ReturnType<typeof useMore>; empty: React.ReactNode; show: Column[]; actions?: (d: Doc) => React.ReactNode }) {
  if (!list.items) return <Loading error={list.error} />;
  if (!list.items.length) return <div className="empty">{empty}</div>;
  return (
    <>
      <DocumentTable items={list.items} {...table} />
      <Problem error={list.error} />
      {list.more && (
        <button type="button" className="more" disabled={list.busy} onClick={list.more}>
          載入更多
        </button>
      )}
    </>
  );
}

function Listing({ title, path, show, empty }: { title: string; path: string; show: Column[]; empty: string }) {
  return (
    <main>
      <h1 tabIndex={-1}>{title}</h1>
      <List list={useMore(path)} show={show} empty={<p>{empty}</p>} />
    </main>
  );
}

function Trash() {
  const list = useMore("/api/documents?scope=Trash");
  const { busy, error, run } = useAction();
  return (
    <main>
      <h1 tabIndex={-1}>回收桶</h1>
      <p className="quiet">這裡的文件連同所有版本都保留著。有編輯權限的成員可以還原。</p>
      <Problem error={error} />
      <List
        list={list}
        show={["place", "person"]}
        empty={<p>回收桶是空的。</p>}
        actions={(d) => (
          <button type="button" disabled={busy} aria-label={`還原 ${d.name}`} onClick={() => void run(() => request("POST", `/api/documents/${d.id}/restore`).then(list.reload))}>
            <Icon of={RotateCcw} />
            還原
          </button>
        )}
      />
    </main>
  );
}

function Found({ place, query, spaces }: { place?: string; query: string; spaces?: Space[] }) {
  const params = new URLSearchParams({ q: query });
  if (place === "shared") params.set("scope", "Shared");
  else if (place) params.set("spaceId", place);
  const list = useMore(`/api/documents?${params}`);
  const within = (to: string | undefined, name: string) => (
    <Link key={to ?? ""} href={`/files${to ? `/${to}` : ""}?q=${encodeURIComponent(query)}`} current={place === to}>
      {name}
    </Link>
  );
  return (
    <main>
      <h1 tabIndex={-1}>「{query}」的搜尋結果</h1>
      <nav className="chips" aria-label="搜尋範圍">
        {within(undefined, "全部")}
        {inOrder(spaces).map((s) => within(s.id, s.name))}
        {within("shared", "與我分享")}
      </nav>
      <List list={list} show={["status", "place", "time"]} empty={<p>沒有檔名符合的文件。</p>} />
      {list.items && list.items.length > 0 && (
        <p className="quiet">
          {list.more && "已列出 "}
          {list.items.length} 份文件。只列出你有權限查看的文件。
        </p>
      )}
    </main>
  );
}

function Inside({ space, folders, folder, folderId }: { space: Space; folders: Folders; folder?: Folder; folderId?: string }) {
  const list = useMore(`/api/documents?spaceId=${space.id}${folderId ? `&folderId=${folderId}` : ""}`);
  const progress = useUploadProgress();
  useEffect(list.reload, [progress, list.reload]);
  const [level, setLevel] = useState("");
  const [over, setOver] = useState(0);
  const [dialog, setDialog] = useState<"new" | "folder" | "members">();
  const editable = canEdit(folderId ? folder?.role : space.role);
  const send = (files: Iterable<File>) => add(files, { spaceId: space.id, folderId: folderId ?? null, level: level || undefined });
  const name = folder?.name ?? space.name;
  const known = tree(folders.data ?? []);
  const children = folderId ? known.filter((f) => f.folder.parentId === folderId) : known.filter((f) => !f.depth);

  if (folderId && folders.data && !folder)
    return (
      <main className="lost">
        <Rings tones="jajgj" className="pale" />
        <h1 tabIndex={-1}>找不到這個資料夾</h1>
        <p>它可能已移除，或你沒有權限。</p>
        <Link className="button primary" href={`/files/${space.id}`}>
          回到{space.name}
        </Link>
      </main>
    );
  return (
    <main
      data-drop={editable || undefined}
      onDragOver={(e) => {
        if (!editable || !e.dataTransfer.types.includes("Files")) return;
        e.preventDefault();
        setOver(e.dataTransfer.items.length || 1);
      }}
      onDragLeave={(e) => e.currentTarget.contains(e.relatedTarget as Node) || setOver(0)}
      onDrop={(e) => {
        if (!editable) return;
        e.preventDefault();
        setOver(0);
        send(e.dataTransfer.files);
      }}
    >
      <header className={`banner ${space.kind}`}>
        <Rings tones="jjjj" />
        <span className="tile">
          <Icon of={folder ? (folder.restricted ? FolderLock : FolderIcon) : SPACES[space.kind].icon} />
        </span>
        <div>
          <h1 tabIndex={-1}>{name}</h1>
          <p>
            {folder ? <Link href={`/files/${space.id}`}>{space.name}</Link> : SPACES[space.kind].name}
            {space.kind === "Personal" && !folder && "，只有你看得到"}
            {folder?.restricted && <span className="tag">獨立授權</span>}
          </p>
        </div>
        {space.role === "Manager" && space.kind !== "Personal" && (!folder || folder.restricted) && (
          <button type="button" onClick={() => setDialog("members")}>
            <Icon of={Users} />
            成員
          </button>
        )}
        {editable && folder && (
          <button type="button" onClick={() => setDialog("folder")}>
            <Icon of={Settings2} />
            資料夾設定
          </button>
        )}
        {editable && (
          <>
            <button type="button" onClick={() => setDialog("new")}>
              <Icon of={FolderPlus} />
              新增資料夾
            </button>
            <FileButton multiple onFiles={send}>
              上傳檔案
            </FileButton>
          </>
        )}
      </header>
      {(children.length > 0 || editable) && (
        <div className="folders">
          {children.map(({ folder: f }) => (
            <Link key={f.id} href={`/files/${space.id}/${f.id}`} className={f.restricted ? "locked" : undefined}>
              <span className="tile">
                <Icon of={f.restricted ? FolderLock : FolderIcon} />
              </span>
              {f.name}
            </Link>
          ))}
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
        </div>
      )}
      <List
        list={list}
        show={["status", "person", "time"]}
        empty={
          <>
            <Rings tones="jajg" className="pale" />
            <span className="tile">
              <Icon of={Upload} />
            </span>
            <h2>這裡還沒有文件</h2>
            <p>{editable ? "把檔案拖曳到這裡，或使用「上傳檔案」。" : "有編輯權限的成員上傳後，文件會出現在這裡。"}</p>
          </>
        }
      />
      {editable && space.kind !== "Personal" && <p className="quiet">檔案通過安全檢測後，其他成員才看得到。</p>}
      {over > 0 && (
        <div className="over">
          <div>
            <Icon of={Upload} />
            <strong>放開後上傳到「{name}」</strong>
            <span>
              {over} 個檔案，分級{level ? `至少 ${levelName(level as S<"Level">)}` : "自動判定"}
            </span>
          </div>
        </div>
      )}
      {dialog === "new" && <FolderDialog space={space} parentId={folderId} folders={folders} onClose={() => setDialog(undefined)} />}
      {dialog === "folder" && <FolderDialog space={space} folder={folder} folders={folders} onClose={() => setDialog(undefined)} />}
      {dialog === "members" && (
        <Dialog title={`「${name}」的成員`} onClose={() => setDialog(undefined)}>
          {folder && <p className="hint">這個資料夾是獨立授權，只有下列成員與空間管理者看得到。</p>}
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

function FolderDialog({ space, folder, parentId, folders, onClose }: { space: Space; folder?: Folder; parentId?: string; folders: Folders; onClose: () => void }) {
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
