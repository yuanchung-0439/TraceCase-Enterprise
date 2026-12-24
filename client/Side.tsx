import { useState } from "react";
import { Files, Folder as FolderIcon, House, Lock, LogOut, PenLine, Plus, Settings, Trash2, Users } from "lucide-react";
import { request, type S } from "./api";
import { administers } from "./pages/Admin";
import { Brand } from "./pages/Login";
import { Dialog, Field, Icon, Link, navigate, Problem, SPACES, text, useAction } from "./ui";

export type Folder = S<"FolderView">;
type Space = S<"SpaceView">;
export interface Place {
  spaceId?: string;
  folderId?: string | null;
}

/** Parents first. A folder whose parent is hidden from this person is shown at the top. */
export function tree(folders: Folder[]) {
  const known = new Set(folders.map((f) => f.id));
  const below = (parent: string | null, depth: number): { folder: Folder; depth: number }[] =>
    folders.filter((f) => (f.parentId && known.has(f.parentId) ? f.parentId : null) === parent).flatMap((folder) => [{ folder, depth }, ...below(folder.id, depth + 1)]);
  return below(null, 0);
}

export const inOrder = (spaces: Space[] = []) => (Object.keys(SPACES) as Space["kind"][]).flatMap((kind) => spaces.filter((s) => s.kind === kind));

/** The way to every place. at is the space and folder on screen, or the one that holds the open document. */
export function Side({
  me,
  waiting,
  path,
  spaces,
  reloadSpaces,
  at,
  folders,
  onSignOut,
}: {
  me: S<"MeView">;
  /** Cases that wait for this person. */
  waiting: number;
  path: string;
  spaces?: Space[];
  reloadSpaces: () => void;
  at?: Place;
  folders?: Folder[];
  onSignOut: () => void;
}) {
  const [creating, setCreating] = useState(false);
  const here = path.startsWith("/documents/") ? "location" : true;
  const post = me.positions.find((p) => p.kind === "Primary") ?? me.positions[0];
  return (
    <div className="side">
      <Link href="/" className="home-link" aria-label="TraceCase 首頁">
        <Brand />
      </Link>
      <nav aria-label="主選單">
        <Link href="/" current={path === "/"}>
          <Icon of={House} />
          首頁
        </Link>
        <Link href="/approvals" current={path === "/approvals" || (path.startsWith("/approvals/") && "location")}>
          <Icon of={PenLine} />
          簽核
          {waiting > 0 && <span className="count solid">{waiting}</span>}
        </Link>
        <Link href="/files" current={path === "/files"}>
          <Icon of={Files} />
          文件
        </Link>
        <Link href="/files/shared" current={path === "/files/shared"}>
          <Icon of={Users} />
          與我分享
        </Link>
        <Link href="/files/trash" current={path === "/files/trash"}>
          <Icon of={Trash2} />
          回收桶
        </Link>
      </nav>
      <nav aria-label="空間">
        {(Object.keys(SPACES) as Space["kind"][]).map((kind) => {
          const list = spaces?.filter((s) => s.kind === kind) ?? [];
          if (!list.length && kind !== "Project") return null;
          return (
            <section key={kind} className={kind}>
              <header>
                <h2>{SPACES[kind].name}</h2>
                {kind === "Project" && (
                  <button type="button" className="plain icon" aria-label="建立專案空間" onClick={() => setCreating(true)}>
                    <Icon of={Plus} />
                  </button>
                )}
              </header>
              <ul>
                {list.map((s) => (
                  <li key={s.id}>
                    <Link href={`/files/${s.id}`} current={s.id === at?.spaceId && !folders?.some((f) => f.id === at.folderId) && here}>
                      <span className="dot" />
                      {s.name}
                    </Link>
                    {s.id === at?.spaceId && folders && folders.length > 0 && (
                      <ul>
                        {tree(folders).map(({ folder, depth }) => (
                          <li key={folder.id} data-depth={Math.min(depth, 4)}>
                            <Link href={`/files/${s.id}/${folder.id}`} current={folder.id === at.folderId && here}>
                              <Icon of={FolderIcon} />
                              <span>{folder.name}</span>
                              {folder.restricted && <Icon of={Lock} />}
                            </Link>
                          </li>
                        ))}
                      </ul>
                    )}
                  </li>
                ))}
              </ul>
            </section>
          );
        })}
      </nav>
      <div className="foot">
        {administers(me) && (
          <Link href="/admin" current={path.startsWith("/admin")}>
            <Icon of={Settings} />
            管理
          </Link>
        )}
        <div className="who">
          <span>
            <strong>{me.name}</strong>
            <small>
              {post && `${post.departmentName}${post.isManager ? "主管" : ""}，`}
              <Link href="/me">個人設定</Link>
            </small>
          </span>
          <button type="button" className="plain icon" aria-label="登出" onClick={onSignOut}>
            <Icon of={LogOut} />
          </button>
        </div>
      </div>
      {creating && <NewProject onClose={() => setCreating(false)} reload={reloadSpaces} />}
    </div>
  );
}

export function NewProject({ onClose, reload }: { onClose: () => void; reload: () => void }) {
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
          <input name="name" required maxLength={100} placeholder="例如：總部搬遷" />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy}>
            建立專案空間
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}
