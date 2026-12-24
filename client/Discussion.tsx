import { type KeyboardEvent, type ReactNode, useEffect, useId, useRef, useState } from "react";
import { CalendarClock, Check, CircleCheck, Pencil, Reply, RotateCcw, Send, Trash2 } from "lucide-react";
import { request, type S } from "./api";
import { announce, useChanges } from "./live";
import { PersonPicker, type Principal } from "./PersonPicker";
import { Avatar, Dialog, dueOn, Field, Icon, isOverdue, Loading, Problem, today, useAction, useData, when } from "./ui";

type Comment = S<"CommentView">;
type Person = S<"PersonRef">;

/** What people say about a document. Every thread names the version it was written on. */
export function Discussion({ documentId, versionId }: { documentId: string; versionId?: string }) {
  const { data, error, reload } = useData<S<"CommentsView">>(`/api/documents/${documentId}/comments`);
  useChanges(reload);
  const [finished, setFinished] = useState(false);
  if (!data) return <Loading error={error} />;
  const isDone = (c: Comment) => !!c.doneAt;
  const count = data.items.filter(isDone).length;
  const none = !data.items.some((c) => isDone(c) === finished);
  const choice = (done: boolean, name: string, n: number) => (
    <button type="button" aria-pressed={finished === done} onClick={() => setFinished(done)}>
      {name} {n}
    </button>
  );
  return (
    <div className="talk">
      <div className="chips" role="group" aria-label="篩選討論">
        {choice(false, "進行中", data.items.length - count)}
        {choice(true, "已完成", count)}
      </div>
      {data.items.length > 0 && (
        <ul>
          {data.items.map((c) => (
            <Thread key={c.id} thread={c} away={isDone(c) !== finished} documentId={documentId} versionId={data.canComment ? versionId : undefined} reload={reload} />
          ))}
        </ul>
      )}
      {none && (
        <p className="quiet">{finished ? "還沒有完成的交辦。" : "還沒有討論。留言給同事，或把要修改的地方交辦出去。"}</p>
      )}
      {!data.canComment ? (
        <p className="quiet">你可以閱讀討論，但不能留言。</p>
      ) : !versionId ? (
        <p className="quiet">文件通過安全檢測後才能留言。</p>
      ) : (
        <Compose
          hidden={finished}
          label="新增留言"
          action="送出"
          assigns
          send={async (written) => {
            await request("POST", `/api/documents/${documentId}/comments`, { versionId, ...written });
            reload();
          }}
        />
      )}
    </div>
  );
}

/** Everything stays in the page. A thread that belongs to the other list leaves the view, but not while someone writes in it. */
function Thread({ thread: c, away, documentId, versionId, reload }: { thread: Comment; away: boolean; documentId: string; versionId?: string; reload: () => void }) {
  const [replying, setReplying] = useState(false);
  const [changing, setChanging] = useState<string[]>([]);
  const change = (id: string, on: boolean) => setChanging((ids) => (on ? [...ids, id] : ids.filter((i) => i !== id)));
  const { busy, error, run } = useAction();
  const finish = (done: boolean) =>
    void run(async () => {
      await request("PUT", `/api/comments/${c.id}/done`, { done });
      announce();
    });
  return (
    <li hidden={away && !replying && !changing.length}>
      <Said comment={c} reload={reload} edits={changing.includes(c.id)} onEdit={change}>
        {c.assignee && (
          <div className={`job ${c.doneAt ? "done" : isOverdue(c.dueOn) ? "late" : ""}`}>
            <Icon of={c.doneAt ? CircleCheck : CalendarClock} />
            <span>
              <strong>{c.doneAt ? `${c.doneBy}已完成` : `交辦給${c.assignee.name}`}</strong>
              <small>{c.doneAt ? when(c.doneAt) : dueOn(c.dueOn)}</small>
            </span>
          </div>
        )}
      </Said>
      {c.replies.length > 0 && (
        <ul>
          {c.replies.map((r) => (
            <li key={r.id}>
              <Said comment={r} reload={reload} edits={changing.includes(r.id)} onEdit={change} small />
            </li>
          ))}
        </ul>
      )}
      {replying ? (
        <Compose
          label="回覆"
          action="送出回覆"
          autoFocus
          onCancel={() => setReplying(false)}
          send={async ({ body, mentions }) => {
            // The server keeps the version the thread began on.
            await request("POST", `/api/documents/${documentId}/comments`, { versionId, parentId: c.id, body, mentions });
            setReplying(false);
            reload();
          }}
        />
      ) : (
        <div className="acts">
          {versionId && (
            <button type="button" className="plain" onClick={() => setReplying(true)}>
              <Icon of={Reply} />
              回覆
            </button>
          )}
          {c.canFinish && (
            <button type="button" className="plain" disabled={busy} onClick={() => finish(!c.doneAt)}>
              <Icon of={c.doneAt ? RotateCcw : Check} />
              {c.doneAt ? "重新開啟" : "完成交辦"}
            </button>
          )}
        </div>
      )}
      <Problem error={error} />
    </li>
  );
}

/** One comment. Whoever wrote it can change it in place. */
function Said({ comment: c, small, edits, onEdit, reload, children }: { comment: Comment; small?: boolean; edits: boolean; onEdit: (id: string, on: boolean) => void; reload: () => void; children?: ReactNode }) {
  const [deleting, setDeleting] = useState(false);
  const { busy, error, run } = useAction();
  if (c.deleted) return <p className="quiet">這則留言已刪除。</p>;
  if (edits)
    return (
      <Compose
        label="修改留言"
        action="儲存"
        autoFocus
        assigns={!small}
        from={c}
        onCancel={() => onEdit(c.id, false)}
        send={async (written) => {
          await request("PATCH", `/api/comments/${c.id}`, written);
          onEdit(c.id, false);
          reload();
        }}
      />
    );
  return (
    <div className={small ? "said-by small" : "said-by"}>
      <Avatar name={c.author.name} />
      <div>
        <header>
          <span>
            <strong>{c.author.name}</strong>
            <small>
              {when(c.at)}
              {!small && `，v${c.version}`}
              {c.editedAt && "，已修改"}
            </small>
          </span>
          {c.canEdit && (
            <button type="button" className="plain icon" aria-label="修改留言" onClick={() => onEdit(c.id, true)}>
              <Icon of={Pencil} />
            </button>
          )}
          {c.canDelete && (
            <button type="button" className="plain icon" aria-label="刪除留言" onClick={() => setDeleting(true)}>
              <Icon of={Trash2} />
            </button>
          )}
        </header>
        <p className="said">
          <Addressed text={c.body} people={c.mentions} />
        </p>
        {children}
      </div>
      {deleting && (
        <Dialog title="刪除留言" onClose={() => setDeleting(false)}>
          <p>刪除後無法復原。{c.assignee && "這則留言的交辦也會取消。"}</p>
          <div className="line">
            <button
              type="button"
              className="danger"
              disabled={busy}
              onClick={() =>
                void run(async () => {
                  await request("DELETE", `/api/comments/${c.id}`);
                  reload();
                })
              }
            >
              <Icon of={Trash2} />
              刪除
            </button>
            <button type="button" onClick={() => setDeleting(false)}>
              取消
            </button>
          </div>
          <Problem error={error} />
        </Dialog>
      )}
    </div>
  );
}

/** Names of people who were addressed stand out. Everything else stays plain text. */
function Addressed({ text, people }: { text: string; people: Person[] }) {
  // The longest first, so that one name inside another is not cut short.
  const names = people.map((p) => "@" + p.name).sort((a, b) => b.length - a.length);
  const parts: ReactNode[] = [];
  for (let rest = text; rest; ) {
    const [at, name] = names.map((n): [number, string] => [rest.indexOf(n), n]).filter(([i]) => i >= 0).sort((a, b) => a[0] - b[0])[0] ?? [rest.length, ""];
    if (at) parts.push(rest.slice(0, at));
    if (name) parts.push(<strong key={parts.length}>{name}</strong>);
    rest = rest.slice(at + name.length);
  }
  return <>{parts}</>;
}

interface Written {
  body: string;
  mentions: string[];
  assigneeId?: string;
  dueOn?: string;
}

/** Writing a comment. An @ offers people, and a comment can become a task for one of them. */
function Compose({
  hidden,
  label,
  action,
  from,
  assigns,
  autoFocus,
  onCancel,
  send,
}: {
  hidden?: boolean;
  label: string;
  action: string;
  from?: Comment;
  assigns?: boolean;
  autoFocus?: boolean;
  onCancel?: () => void;
  send: (written: Written) => Promise<void>;
}) {
  const id = useId();
  const box = useRef<HTMLTextAreaElement>(null);
  const [body, setBody] = useState(from?.body ?? "");
  const [known, setKnown] = useState<Person[]>(from?.mentions ?? []);
  const [assigning, setAssigning] = useState(!!from?.assignee);
  const [assignee, setAssignee] = useState<Principal | null>(from?.assignee ? { kind: "Person", ...from.assignee } : null);
  const [due, setDue] = useState(from?.dueOn ?? "");
  const [asked, setAsked] = useState<string>();
  const [options, setOptions] = useState<S<"DirectoryView">["people"]>([]);
  const [at, setAt] = useState(0);
  const { busy, error, run } = useAction();

  useEffect(() => {
    setOptions([]);
    setAt(0);
    if (!asked) return;
    let live = true;
    const timer = setTimeout(
      () =>
        request<S<"DirectoryView">>("GET", `/api/directory?q=${encodeURIComponent(asked)}`).then(
          (found) => live && setOptions(found.people.slice(0, 6)),
          () => {},
        ),
      200,
    );
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [asked]);

  /** What stands between the last @ and the cursor. */
  const look = (e: HTMLTextAreaElement) => setAsked(/@([^\s@]{1,20})$/.exec(e.value.slice(0, e.selectionStart))?.[1]);
  const pick = (person: Person) => {
    const e = box.current!;
    const before = e.value.slice(0, e.selectionStart).replace(/@[^\s@]*$/, `@${person.name} `);
    const next = before + e.value.slice(e.selectionStart);
    setBody(next);
    setKnown([...known.filter((p) => p.id !== person.id), { id: person.id, name: person.name }]);
    setAsked(undefined);
    requestAnimationFrame(() => {
      e.focus();
      e.setSelectionRange(before.length, before.length);
    });
  };
  const keys = (e: KeyboardEvent) => {
    if (!options.length || e.nativeEvent.isComposing) return;
    const step = { ArrowDown: 1, ArrowUp: -1 }[e.key];
    if (step) setAt((at + step + options.length) % options.length);
    else if (e.key === "Enter" || e.key === "Tab") pick(options[at]!);
    else if (e.key === "Escape") setAsked(undefined);
    else return;
    e.preventDefault();
  };
  const submit = () =>
    void run(async () => {
      await send({
        body,
        mentions: known.filter((p) => body.includes("@" + p.name)).map((p) => p.id),
        ...(assigning && assignee ? { assigneeId: assignee.id, dueOn: due || undefined } : {}),
      });
      setBody("");
      setKnown([]);
      setAssigning(false);
      setAssignee(null);
      setDue("");
    });
  const missing = !body.trim() || (assigning && !assignee && !from);
  return (
    <form
      hidden={hidden}
      className={`compose ${assigning ? "" : "short"}`}
      onSubmit={(e) => {
        e.preventDefault();
        if (!missing) submit();
      }}
    >
      <div className="picker field">
        <label htmlFor={id}>{label}</label>
        <textarea
          ref={box}
          id={id}
          rows={2}
          required
          maxLength={2000}
          autoFocus={autoFocus}
          placeholder="輸入 @ 提及同事"
          aria-autocomplete="list"
          aria-controls={`${id}-list`}
          aria-activedescendant={options.length ? `${id}-${at}` : undefined}
          value={body}
          onChange={(e) => {
            setBody(e.target.value);
            look(e.target);
          }}
          onKeyDown={keys}
          onBlur={() => setAsked(undefined)}
        />
        <ul id={`${id}-list`} role="listbox" aria-label="提及的人" hidden={!options.length}>
          {options.map((p, i) => (
            <li
              key={p.id}
              id={`${id}-${i}`}
              role="option"
              aria-label={p.name}
              aria-selected={i === at}
              // Before blur, which would close the list.
              onMouseDown={(e) => {
                e.preventDefault();
                pick(p);
              }}
            >
              {p.name}
              {p.departmentName && <small>{p.departmentName}</small>}
            </li>
          ))}
        </ul>
      </div>
      {assigning && (
        <>
          <PersonPicker label="交辦給" value={assignee} onChange={setAssignee} peopleOnly autoFocus={!from} />
          <Field label="期限（可不填）">
            <input type="date" min={from?.dueOn && from.dueOn < today() ? from.dueOn : today()} value={due} onChange={(e) => setDue(e.target.value)} />
          </Field>
          <p className="quiet">只能提及和交辦看得到這份文件的人。對方會收到通知。</p>
        </>
      )}
      <Problem error={error} />
      <div className="line">
        {assigns && !assigning && (
          <button type="button" onClick={() => setAssigning(true)}>
            <Icon of={CalendarClock} />
            交辦
          </button>
        )}
        <button className="primary" disabled={busy || missing}>
          <Icon of={Send} />
          <span>{assigning && !from ? "交辦並送出" : action}</span>
        </button>
        {(assigning || onCancel) && (
          <button
            type="button"
            onClick={() => {
              if (onCancel) return onCancel();
              setAssigning(false);
              setAssignee(null);
              setDue("");
            }}
          >
            取消
          </button>
        )}
      </div>
    </form>
  );
}
