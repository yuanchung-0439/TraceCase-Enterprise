import { useEffect, useRef, useState } from "react";
import { Menu, PenLine, Search as SearchIcon, X } from "lucide-react";
import { createRoot } from "react-dom/client";
import { type Refusal, request, type S, session } from "./api";
import "./styles.css";
import { useChanges, useFeed } from "./live";
import { Notices } from "./Notices";
import { Admin } from "./pages/Admin";
import { ApprovalPage } from "./pages/Approval";
import { Approvals, isView } from "./pages/Approvals";
import { DocumentPage } from "./pages/Document";
import { Files } from "./pages/Files";
import { Home } from "./pages/Home";
import { EditPage } from "./pages/Edit";
import { Login, NewPassword } from "./pages/Login";
import { Personal } from "./pages/Personal";
import { AskPage, SearchPage } from "./pages/Search";
import { type Folder, type Place, Side } from "./Side";
import { address as addressOf, Dialog, Icon, isQuestion, keepTime, Link, Loading, Modal, navigate, Rings, text, useAddress, useData } from "./ui";
import { belongTo, isActive } from "./uploads";
import { UploadTray } from "./UploadTray";

function App() {
  const [ended, setEnded] = useState(false);
  const { data: me, error, reload } = useData<S<"MeView">>("/api/me");
  session.ended = () => setEnded(true);
  const enter = () => {
    setEnded(false);
    reload();
    if (location.pathname === "/login") navigate("/", true);
  };
  if (ended || error?.code === "signed_out") return <Login onDone={enter} />;
  if (!me) return <Loading error={error} />;
  keepTime(me.timeZone);
  if (me.passwordTemporary) return <NewPassword onDone={enter} />;
  return <Shell key={me.id} me={me} reloadMe={reload} />;
}

function Shell({ me, reloadMe }: { me: S<"MeView">; reloadMe: () => void }) {
  const address = new URL(useAddress(), location.origin);
  const [, section = "", one, two, three] = address.pathname.split("/").map(decodeURIComponent);
  const query = section === "search" ? (address.searchParams.get("q") ?? "") : "";
  // Why the online editor did not open, for the page of that document.
  const [refusal, setRefusal] = useState<{ id: string; error: Refusal }>();
  const spaces = useData<S<"SpaceView">[]>("/api/spaces");
  useFeed();
  const waiting = useData<S<"InboxPage">>("/api/inbox");
  useChanges(waiting.reload);
  const count = waiting.data?.items.length ?? 0;
  const [opened, setOpened] = useState<Place>();
  const at = section === "documents" ? opened : section === "files" ? { spaceId: one, folderId: two } : undefined;
  const inside = spaces.data?.some((s) => s.id === at?.spaceId);
  const folders = useData<Folder[]>(inside ? `/api/spaces/${at!.spaceId}/folders` : null);
  const [menu, setMenu] = useState(false);
  useHeading(address.pathname);
  // Someone else may have signed in after this person's session ran out.
  useEffect(() => belongTo(me.id), [me.id]);
  const [asking, setAsking] = useState(false);
  // Without this, a file dropped beside its target opens in place of the page and ends every upload.
  useEffect(() => {
    const keep = (e: DragEvent) => {
      if (e.defaultPrevented || !e.dataTransfer?.types.includes("Files")) return;
      e.preventDefault();
      e.dataTransfer.dropEffect = "none";
    };
    addEventListener("dragover", keep);
    addEventListener("drop", keep);
    return () => {
      removeEventListener("dragover", keep);
      removeEventListener("drop", keep);
    };
  }, []);
  const signOut = async () => {
    await request("POST", "/api/auth/logout").catch(() => {});
    belongTo(undefined);
    session.ended();
  };
  const leave = () => (isActive() ? setAsking(true) : void signOut());
  const side = (
    <Side me={me} waiting={count} path={section === "search" || section === "ask" ? "/files" : section === "login" ? "/" : address.pathname} spaces={spaces.data} reloadSpaces={spaces.reload} at={at} folders={folders.data} onSignOut={leave} />
  );
  if (section === "documents" && one && two === "edit")
    return (
      <EditPage
        key={one}
        id={one}
        me={me}
        onRefused={(error) => {
          setRefusal({ id: one, error });
          navigate(`/documents/${one}`, true);
        }}
      />
    );
  return (
    <>
      <a className="skip" href="#page">
        跳到主要內容
      </a>
      <div className="app">
        {side}
        <div id="page" tabIndex={-1}>
          <Top waiting={count} query={query} openMenu={() => setMenu(true)} searches={section !== "admin"} />
          {section === "" || section === "login" ? (
            <Home me={me} waiting={waiting.data?.items} spaces={spaces.data} reloadSpaces={spaces.reload} />
          ) : section === "files" ? (
            <Files place={one} folderId={two} spaces={spaces.data} folders={folders} />
          ) : section === "documents" && one ? (
            <DocumentPage key={one + address.search} id={one} me={me} spaces={spaces.data} onPlace={setOpened} open={address.searchParams} refusal={refusal?.id === one ? refusal.error : undefined} onSettled={() => setRefusal(undefined)} />
          ) : section === "search" ? (
            <SearchPage params={address.searchParams} spaces={spaces.data} />
          ) : section === "ask" ? (
            <AskPage query={address.searchParams.get("q") ?? ""} />
          ) : section === "admin" ? (
            <Admin me={me} page={one} view={two} id={three} />
          ) : section === "approvals" && isView(one) ? (
            <Approvals view={one} waiting={waiting} />
          ) : section === "approvals" ? (
            <ApprovalPage key={one} id={one!} me={me} />
          ) : section === "me" ? (
            <Personal me={me} reload={reloadMe} />
          ) : (
            <main className="lost">
              <Rings tones="jajgj" className="pale" />
              <h1 tabIndex={-1}>找不到這個頁面</h1>
              <Link className="button primary" href="/">
                回到首頁
              </Link>
            </main>
          )}
        </div>
      </div>
      {menu && (
        <Modal className="drawer" label="選單" onClose={() => setMenu(false)}>
          <div onClick={(e) => (e.target as Element).closest("a") && setMenu(false)}>{side}</div>
          <button type="button" className="plain icon" aria-label="關閉選單" onClick={() => setMenu(false)}>
            <Icon of={X} />
          </button>
        </Modal>
      )}
      <UploadTray />
      {asking && (
        <Dialog title="還有檔案正在上傳" onClose={() => setAsking(false)}>
          <p>現在登出會停止上傳，還沒傳完的檔案需要重新上傳。</p>
          <div className="line">
            <button type="button" className="danger" onClick={() => void signOut()}>
              停止上傳並登出
            </button>
            <button type="button" onClick={() => setAsking(false)}>
              取消
            </button>
          </div>
        </Dialog>
      )}
    </>
  );
}

/** Search from anywhere. On a phone this row also opens the menu. */
function Top({ waiting, query, openMenu, searches }: { waiting: number; query: string; openMenu: () => void; searches: boolean }) {
  const [asked, setAsked] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (asked) input.current?.focus();
  }, [asked]);
  useEffect(() => {
    if (!searches) return;
    const slash = (e: KeyboardEvent) => {
      const busy = (e.target as Element).closest("input, textarea, select") || document.querySelector("dialog[open]");
      if (e.key !== "/" || e.metaKey || e.ctrlKey || e.altKey || busy) return;
      e.preventDefault();
      setAsked(true);
      input.current?.focus();
    };
    addEventListener("keydown", slash);
    return () => removeEventListener("keydown", slash);
  }, [searches]);
  return (
    <div className={`top ${searches ? "" : "bare"}`}>
      <button type="button" className="plain icon" aria-label="選單" onClick={openMenu}>
        <Icon of={Menu} />
      </button>
      <Link href="/" className="home-link">
        TraceCase
      </Link>
      <Link href="/approvals" className="button plain icon pending" aria-label={waiting ? `簽核，${waiting} 件` : "簽核"}>
        <Icon of={PenLine} />
        {waiting > 0 && <span className="spot" />}
      </Link>
      <Notices />
      {searches && (
        <>
          <button type="button" className="plain icon ask" aria-label="搜尋" aria-expanded={asked} onClick={() => setAsked(!asked)}>
            <Icon of={SearchIcon} />
          </button>
          <form
            role="search"
            className={asked || query ? "asked" : undefined}
            onSubmit={(e) => {
              e.preventDefault();
              const q = text(new FormData(e.currentTarget), "q");
              navigate(addressOf(isQuestion(q) ? "/ask" : "/search", { q }));
            }}
          >
            <Icon of={SearchIcon} />
            <input ref={input} key={query} name="q" type="search" defaultValue={query} aria-label="搜尋文件" placeholder="搜尋檔名、內文，或直接問問題" maxLength={200} />
            <kbd aria-hidden="true">/</kbd>
          </form>
        </>
      )}
    </div>
  );
}

/** Names the tab after the page, and moves focus there after a link, as a full page load would. */
function useHeading(path: string) {
  const last = useRef(path);
  useEffect(() => {
    const follow = () => {
      const heading = document.querySelector("h1");
      if (!heading) return;
      document.title = `${heading.textContent} - TraceCase`;
      if (last.current === path) return;
      last.current = path;
      const at = document.activeElement;
      if (!at || at === document.body || at.closest("nav, table, .top button")) heading.focus({ preventScroll: true });
    };
    follow();
    const watcher = new MutationObserver(follow);
    watcher.observe(document.getElementById("root")!, { childList: true, subtree: true });
    return () => watcher.disconnect();
  }, [path]);
}

createRoot(document.getElementById("root")!).render(<App />);
