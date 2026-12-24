import { useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { request, type S, session } from "./api";
import "./styles.css";
import { Admin, administers } from "./pages/Admin";
import { DocumentPage } from "./pages/Document";
import { Files } from "./pages/Files";
import { Home } from "./pages/Home";
import { Brand, Login, NewPassword } from "./pages/Login";
import { Dialog, Link, Loading, navigate, useAddress, useData } from "./ui";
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
  if (me.passwordTemporary) return <NewPassword onDone={enter} />;
  return <Shell key={me.id} me={me} />;
}

function Shell({ me }: { me: S<"MeView"> }) {
  const address = new URL(useAddress(), location.origin);
  const [, section = "", one, two] = address.pathname.split("/").map(decodeURIComponent);
  const spaces = useData<S<"SpaceView">[]>("/api/spaces");
  useHeading(address.pathname);
  // Someone else may have signed in after this person's session ran out.
  useEffect(() => belongTo(me.id), [me.id]);
  const [asking, setAsking] = useState(false);
  const signOut = async () => {
    await request("POST", "/api/auth/logout").catch(() => {});
    belongTo(undefined);
    session.ended();
  };
  return (
    <>
      <header className="bar">
        <Link href="/" className="home-link" aria-label="TraceCase 首頁">
          <Brand />
        </Link>
        <nav aria-label="主選單">
          <Link href="/" current={section === ""}>
            首頁
          </Link>
          <Link href="/files" current={section === "files" || section === "documents"}>
            文件
          </Link>
          {administers(me) && (
            <Link href="/admin" current={section === "admin"}>
              管理
            </Link>
          )}
        </nav>
        <span className="who">{me.name}</span>
        <button type="button" onClick={() => (isActive() ? setAsking(true) : void signOut())}>
          登出
        </button>
      </header>
      {section === "" || section === "login" ? (
        <Home me={me} spaces={spaces.data} />
      ) : section === "files" ? (
        <Files place={one} folderId={two} query={address.searchParams.get("q") ?? ""} spaces={spaces.data} reloadSpaces={spaces.reload} />
      ) : section === "documents" && one ? (
        <DocumentPage key={one} id={one} me={me.id} spaces={spaces.data} />
      ) : section === "admin" ? (
        <Admin me={me} page={one} />
      ) : (
        <main className="lost">
          <h1 tabIndex={-1}>找不到這個頁面</h1>
          <Link className="button" href="/">
            回到首頁
          </Link>
        </main>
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
      if (!at || at === document.body || at.closest("nav, table, .bar")) heading.focus({ preventScroll: true });
    };
    follow();
    const watcher = new MutationObserver(follow);
    watcher.observe(document.getElementById("root")!, { childList: true, subtree: true });
    return () => watcher.disconnect();
  }, [path]);
}

createRoot(document.getElementById("root")!).render(<App />);
