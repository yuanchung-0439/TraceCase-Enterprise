import { useCallback, useEffect, useRef, useState } from "react";
import { Check, CircleCheck, CloudOff, LoaderCircle } from "lucide-react";
import { Refusal, request, type S } from "../api";
import { announce } from "../live";
import { Avatar, Icon, levelName, Modal, navigate, useData, when } from "../ui";

type Ticket = S<"EditTicket">;
type Editing = S<"EditingView">;
interface View {
  ViewId: string | number;
  UserId: string;
  Color: number;
}

const SAVE = 10_000;
const HERE = 15_000;
const SOON = 3_000;
const LONG = 30_000;
const clock = (at: string) => when(at).split(" ").at(-1);

/**
 * The online editor in the whole window, under one bar of the platform. The editor says when something was typed.
 * Its own saves only reach its own memory, so "saved" waits until it also passes on that the platform stored them.
 */
export function EditPage({ id, me, onRefused }: { id: string; me: S<"MeView">; onRefused: (error: Refusal) => void }) {
  const { data: doc } = useData<S<"DocumentView">>(`/api/documents/${id}`);
  const [ticket, setTicket] = useState<Ticket>();
  const [view, setView] = useState<Editing>();
  const [ready, setReady] = useState(false);
  const [unsaved, setUnsaved] = useState(false);
  const [lost, setLost] = useState(false);
  const [late, setLate] = useState(false);
  const [leaving, setLeaving] = useState(false);
  const [colors, setColors] = useState<Record<string, string>>({});
  const [listed, setListed] = useState(false);
  const form = useRef<HTMLFormElement>(null);
  const frame = useRef<HTMLIFrameElement>(null);
  const views = useRef<View[]>([]);
  /** Every token this page was given. All of them end together. */
  const seats = useRef<string[]>([]);
  const refused = useRef(onRefused);
  refused.current = onRefused;
  /** Something was typed that the editor has not saved. */
  const modified = useRef(false);
  /** Times the platform must still confirm. Two when one save was on its way as the next was made. */
  const owed = useRef(0);
  /** When the platform last stored the file. The editor repeats it when somebody joins. */
  const stored = useRef("");
  /** A save was asked for although nothing changed, only to hear from the platform. */
  const forced = useRef(false);
  /** Waits for what the editor says to the last save. */
  const asking = useRef(false);
  /** Nobody touched this editor for a while. */
  const away = useRef(true);
  const [idle, setIdle] = useState(false);

  const join = useCallback(async () => {
    const got = await request<Ticket>("POST", `/api/documents/${id}/edit`);
    seats.current.push(got.seat);
    return got;
  }, [id]);
  /** Also when the page closes, so nothing may wait for an answer. */
  const leave = useCallback(() => {
    for (const seat of seats.current.splice(0))
      void fetch(`/api/documents/${id}/editors`, { method: "POST", keepalive: true, headers: { "X-TraceCase": "1", "Content-Type": "application/json" }, body: JSON.stringify({ seat, left: true }) }).then(announce, () => {});
  }, [id]);

  // Opens once. Whatever stands in the way is explained on the page of the document.
  useEffect(() => {
    let live = true;
    join().then(
      (got) => (live ? setTicket(got) : leave()),
      (e: Refusal) => live && refused.current(e),
    );
    addEventListener("pagehide", leave);
    return () => {
      live = false;
      removeEventListener("pagehide", leave);
      leave();
    };
  }, [join, leave]);
  useEffect(() => {
    if (ticket) form.current?.submit(); // The token travels in a form, never in an address.
  }, [ticket]);

  const say = useCallback(
    (MessageId: string, Values: object = {}) => ticket && frame.current?.contentWindow?.postMessage(JSON.stringify({ MessageId, SendTime: Date.now(), Values }), new URL(ticket.action).origin),
    [ticket],
  );
  const save = useCallback((always = false) => say("Action_Save", { DontTerminateEdit: true, DontSaveIfUnmodified: !always, Notify: true }), [say]);

  const report = useCallback(async () => {
    const seat = seats.current.at(-1);
    if (!seat) return;
    try {
      const now = await request<Editing | null>("POST", `/api/documents/${id}/editors`, { seat }, undefined, away.current);
      if (!seats.current.length) return;
      setLost(false);
      if (now?.state !== "Open") return refused.current(new Refusal(409, "edit_ended", "這次線上編輯已經結束。要繼續修改時，請重新開啟。"));
      setView(now);
      if (!modified.current && !owed.current && !asking.current && Date.parse(now.savedAt) >= (Date.parse(stored.current) || 0)) setUnsaved(false);
      // Someone whose access was removed is still in the editor until another page there closes that view.
      for (const v of views.current) if (now.removed.includes(v.UserId)) say("Action_RemoveView", { ViewId: Number(v.ViewId) });
    } catch (e) {
      const { status } = e as Refusal;
      if (status === 401) return; // The sign-in page takes over.
      if (status && status < 500 && status !== 429) refused.current(e as Refusal);
      else setLost(true);
    }
  }, [id, say]);
  const often = unsaved || lost || leaving;
  useEffect(() => {
    if (!ticket) return;
    void report();
    const timer = setInterval(() => void report(), often ? SOON : HERE);
    return () => clearInterval(timer);
  }, [ticket, often, report]);
  useEffect(() => {
    const gone = () => setLost(true);
    addEventListener("offline", gone);
    return () => removeEventListener("offline", gone);
  }, []);
  useEffect(() => {
    if (!unsaved) return;
    const timer = setInterval(() => save(), SAVE);
    const warn = (e: BeforeUnloadEvent) => e.preventDefault();
    addEventListener("beforeunload", warn);
    return () => {
      clearInterval(timer);
      removeEventListener("beforeunload", warn);
    };
  }, [unsaved, save]);

  useEffect(() => {
    if (!ticket) return;
    const { origin } = new URL(ticket.action);
    const hear = (e: MessageEvent) => {
      if (e.origin !== origin || e.source !== frame.current?.contentWindow || typeof e.data !== "string") return;
      let message: { MessageId?: string; Values?: unknown };
      try {
        message = JSON.parse(e.data);
      } catch {
        return;
      }
      const values = (message.Values ?? {}) as { Status?: string; Modified?: boolean; LastModifiedTime?: string; success?: boolean; result?: string };
      switch (message.MessageId) {
        case "App_LoadingStatus":
          if (values.Status === "Frame_Ready") say("Host_PostmessageReady");
          if (values.Status === "Document_Loaded") {
            setReady(true);
            away.current = false;
          }
          break;
        case "User_Idle":
          // What others type changes the document as well, and the editor never says that somebody is back. So the page asks.
          away.current = true;
          setIdle(true);
          break;
        case "Doc_ModifiedStatus":
          if (values.Modified) setUnsaved(true);
          else if (modified.current) owed.current = owed.current ? 2 : 1;
          modified.current = !!values.Modified;
          break;
        case "Doc_LastModifiedTime":
          if (owed.current && (forced.current || values.LastModifiedTime !== stored.current)) owed.current = forced.current ? 0 : owed.current - 1;
          forced.current = false;
          stored.current = values.LastModifiedTime ?? "";
          void report();
          break;
        case "Action_Save_Resp":
          asking.current = false;
          if (values.success && !modified.current) owed.current ||= 1;
          else if (values.result === "unmodified" && !modified.current && owed.current) {
            // Saved in the editor, or undone. Only the platform's answer to another save tells which.
            forced.current = true;
            save(true);
          }
          void report();
          break;
        case "App_TokenExpiring":
          join().then(
            (next) => say("Reset_Access_Token", { token: next.token, accessTokenTTL: String(next.tokenTtl) }),
            (problem: Refusal) => (problem.status && problem.status < 500 ? refused.current(problem) : setLost(true)),
          );
          break;
        case "Views_List": {
          const list = message.Values as View[];
          if (!Array.isArray(list)) break;
          views.current = list;
          setColors(Object.fromEntries(list.map((v) => [v.UserId, `#${(Number(v.Color) & 0xffffff).toString(16).padStart(6, "0")}`])));
        }
      }
    };
    addEventListener("message", hear);
    return () => removeEventListener("message", hear);
  }, [ticket, say, save, join, report]);

  // Finishing: one more save, and the page stays until the platform has it.
  const finish = () => {
    asking.current = true;
    setUnsaved(true);
    setLeaving(true);
    save();
  };
  useEffect(() => {
    if (leaving && !unsaved) navigate(`/documents/${id}`, true);
  }, [leaving, unsaved, id]);
  const waits = leaving || (!!ticket && !ready);
  useEffect(() => {
    setLate(false);
    if (!waits) return;
    const timer = setTimeout(() => setLate(true), LONG);
    return () => clearTimeout(timer);
  }, [waits]);

  const editors = view?.editors ?? [];
  const first = (person: { id: string }) => (person.id === me.id ? 0 : 1);
  const people = [...editors].sort((a, b) => first(a) - first(b));
  const ring = (person: string) => colors[person] ?? "#17686f";
  return (
    <div className="editing">
      <header className={doc?.level}>
        <img src="/icon.svg" alt="TraceCase" width="28" height="28" />
        <div>
          <h1 tabIndex={-1}>{doc?.name ?? "線上編輯"}</h1>
          {doc && <span>{levelName(doc.level)}</span>}
        </div>
        <span role="status" className={lost ? "lost-line" : unsaved || !ready ? "saving" : "saved"}>
          <Icon of={lost ? CloudOff : unsaved || !ready ? LoaderCircle : CircleCheck} />
          {lost ? "還沒儲存" : !ready ? "正在開啟" : unsaved ? "正在儲存" : `已儲存，${clock(view?.savedAt ?? new Date().toISOString())}`}
        </span>
        {people.length > 0 && (
          <button type="button" className="plain people" aria-label={`${people.length} 人正在編輯，查看名單`} onClick={() => setListed(true)}>
            <span>
              {people.slice(0, 5).map((p) => (
                <Avatar key={p.id} name={p.name} ring={ring(p.id)} />
              ))}
            </span>
            {people.length} 人
          </button>
        )}
        <button type="button" className="primary" disabled={lost || leaving || !ready} onClick={finish}>
          <Icon of={Check} />
          完成編輯
        </button>
      </header>
      {lost ? (
        <div role="alert" className="strip red">
          <Icon of={CloudOff} />
          <p>
            <strong>暫時連不上平台。</strong>
            {view && `${clock(view.savedAt)} 以後的修改還沒存起來。`}請不要關閉這個分頁，連線恢復後會自動儲存。
          </p>
        </div>
      ) : (
        late && (
          <div role="alert" className="strip gold">
            <Icon of={CloudOff} />
            <p>
              <strong>{leaving ? "最後的修改還沒存好。" : "編輯服務還沒有回應。"}</strong>
              {leaving ? "可以再等一下。現在離開的話，還沒存好的部分可能會遺失。" : "可以再等一下，或先回到文件，改用簽出編輯。"}
            </p>
            <button type="button" onClick={() => navigate(`/documents/${id}`, true)}>
              {leaving ? "直接離開" : "回到文件"}
            </button>
          </div>
        )
      )}
      <main>
        {ticket && (
          <>
            <form ref={form} method="post" action={ticket.action} target="editor" hidden>
              <input type="hidden" name="access_token" value={ticket.token} />
              <input type="hidden" name="access_token_ttl" value={ticket.tokenTtl} />
            </form>
            <iframe ref={frame} name="editor" title="文件編輯區" allow="clipboard-read; clipboard-write; fullscreen" />
          </>
        )}
        {!ready && <p className="quiet">正在開啟文件</p>}
        {idle && (
          <button
            type="button"
            className="idle"
            autoFocus
            onClick={() => {
              away.current = false;
              setIdle(false);
              void report();
              frame.current?.focus();
            }}
          >
            <span>你有一段時間沒有操作了</span>
            <strong>繼續編輯</strong>
          </button>
        )}
      </main>
      {listed && (
        <Modal label="正在編輯的人" className="notices here" onClose={() => setListed(false)} light>
          <h2>正在編輯</h2>
          <ul className="members">
            {people.map((p) => (
              <li key={p.id}>
                <Avatar name={p.name} ring={ring(p.id)} />
                <span>
                  <strong>{p.name}</strong>
                  <small>{p.id === me.id ? "你" : `${clock(p.joinedAt)} 加入`}</small>
                </span>
              </li>
            ))}
          </ul>
          <p className="quiet">每個人的游標用自己的顏色標示。所有人都離開後，平台會檢測這次的修改，再存成一個新版本。</p>
        </Modal>
      )}
    </div>
  );
}
