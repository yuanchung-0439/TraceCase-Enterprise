import {
  type AnchorHTMLAttributes,
  type FormEvent,
  type ReactElement,
  type ReactNode,
  cloneElement,
  useCallback,
  useEffect,
  useId,
  useRef,
  useState,
  useSyncExternalStore,
} from "react";
import { type Refusal, request, type S } from "./api";

// Addresses. The History API is enough for a handful of pages.
const changed = "tracecase:address";
export function navigate(to: string, replace = false) {
  history[replace ? "replaceState" : "pushState"](null, "", to);
  dispatchEvent(new Event(changed));
}
const watchAddress = (notify: () => void) => {
  addEventListener("popstate", notify);
  addEventListener(changed, notify);
  return () => {
    removeEventListener("popstate", notify);
    removeEventListener(changed, notify);
  };
};
export const useAddress = () =>
  useSyncExternalStore(
    watchAddress,
    () => location.pathname + location.search,
  );

export function Link({
  href,
  current,
  ...rest
}: AnchorHTMLAttributes<HTMLAnchorElement> & {
  href: string;
  current?: boolean;
}) {
  return (
    <a
      {...rest}
      href={href}
      aria-current={current ? "page" : undefined}
      onClick={(e) => {
        if (e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
        e.preventDefault();
        navigate(href);
      }}
    />
  );
}

/** Loads a path again when it changes, when reload is called, and every few seconds while busy says so. */
export function useData<T>(path: string | null, busy?: (data: T) => boolean) {
  const [state, setState] = useState<{
    path: string | null;
    data?: T;
    error?: Refusal;
  }>({ path });
  const [turn, setTurn] = useState(0);
  const isBusy = useRef(busy);
  isBusy.current = busy;
  useEffect(() => {
    if (!path) return;
    let live = true;
    let timer = 0;
    request<T>("GET", path).then(
      (data) => {
        if (!live) return;
        setState({ path, data });
        if (isBusy.current?.(data))
          timer = window.setTimeout(() => setTurn((n) => n + 1), 3000);
      },
      (error: Refusal) => {
        if (!live) return;
        setState((s) => ({ path, data: s.path === path ? s.data : undefined, error }));
        // A list that watches for changes keeps watching through a short outage.
        if (isBusy.current && (!error.status || error.status >= 500))
          timer = window.setTimeout(() => setTurn((n) => n + 1), 3000);
      },
    );
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [path, turn]);
  const reload = useCallback(() => setTurn((n) => n + 1), []);
  const fresh = state.path === path ? state : { data: undefined, error: undefined };
  return { data: fresh.data, error: fresh.error, reload };
}

/** Runs one change at a time and keeps its refusal for display. */
export function useAction() {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<Refusal>();
  const run = async (work: () => Promise<unknown>) => {
    if (busy) return false;
    setBusy(true);
    setError(undefined);
    try {
      await work();
      return true;
    } catch (e) {
      setError(e as Refusal);
      return false;
    } finally {
      setBusy(false);
    }
  };
  const onSubmit = (work: (form: FormData) => Promise<unknown>) => (e: FormEvent<HTMLFormElement>) => {
    e.preventDefault();
    const form = new FormData(e.currentTarget);
    void run(() => work(form));
  };
  return { busy, error, run, onSubmit };
}

export const text = (form: FormData, name: string) =>
  String(form.get(name) ?? "").trim();

export const Problem = ({ error }: { error?: Refusal }) =>
  error ? (
    <p className="problem" role="alert">
      {error.message}
    </p>
  ) : null;

export function Loading({ error }: { error?: Refusal }) {
  return error ? (
    <Problem error={error} />
  ) : (
    <p className="quiet" role="status">
      載入中
    </p>
  );
}

export function Dialog({
  title,
  onClose,
  children,
}: {
  title: string;
  onClose: () => void;
  children: ReactNode;
}) {
  const ref = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    const dialog = ref.current!;
    dialog.showModal();
    return () => dialog.close();
  }, []);
  return (
    <dialog
      ref={ref}
      aria-label={title}
      onCancel={(e) => {
        e.preventDefault();
        onClose();
      }}
    >
      <header>
        <h2>{title}</h2>
        <button type="button" className="plain" onClick={onClose}>
          關閉
        </button>
      </header>
      {children}
    </dialog>
  );
}

/** The hint describes the control without becoming part of its name. */
export function Field({ label, hint, children }: { label: string; hint?: string; children: ReactElement<{ id?: string; "aria-describedby"?: string }> }) {
  const id = useId();
  return (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      {cloneElement(children, { id, "aria-describedby": hint && id + "hint" })}
      {hint && <small id={id + "hint"}>{hint}</small>}
    </div>
  );
}

const LEVELS = { L1: "公開", L2: "內部", L3: "敏感", L4: "機密", L5: "極機密" };
export const levelName = (level: S<"Level">) => `${level} ${LEVELS[level]}`;
export const LevelMark = ({ level }: { level: S<"Level"> | null }) =>
  level && <span className={`level ${level}`}>{levelName(level)}</span>;

export const SAFETY: Record<S<"Safety">, string> = {
  Checking: "檢測中",
  Available: "可用",
  NeedsReview: "待查核",
  Blocked: "已攔截",
};
export const SafetyMark = ({ safety, newer }: { safety: S<"Safety">; newer?: boolean }) => (
  <span className={`safety ${safety}`}>
    {newer && safety !== "Available" && <span className="newer">新版</span>}
    <span>{SAFETY[safety]}</span>
  </span>
);

const REASONS: Record<string, string> = {
  secret: "檔案含有密碼或金鑰。請先更換外洩的憑證，從檔案中移除後再上傳新版。",
  restricted: "檔名或內容含有公司限制的字詞，或意圖操控自動處理的文字。請移除後再上傳新版，或洽資安人員。",
  malware: "防毒檢測發現惡意程式。請勿再開啟原檔，並立即通知資安人員。",
  unreadable: "檔案內容與副檔名不符。請用原本的程式重新存檔後再上傳新版。",
  hash_mismatch: "收到的內容與原檔不一致。請重新上傳。",
  rejected: "資安人員查核後未放行。",
  opaque: "平台無法自動讀取這個檔案的內容，需要資安人員查核後才能開放。",
  level_hold: "檔案內容的分級較高，需要資安人員查核後才能開放。",
  inspection_failed: "自動檢測未能完成，需要資安人員查核後才能開放。",
};
export const reasonText = (reason: string | null) =>
  reason ? (REASONS[reason] ?? "檔案未通過檢測，請洽資安人員。") : "";

export const ROLES: Record<S<"SpaceRole">, string> = {
  Viewer: "檢視",
  Editor: "編輯",
  Manager: "管理",
};

const time = new Intl.DateTimeFormat("zh-TW", {
  dateStyle: "medium",
  timeStyle: "short",
  hourCycle: "h23",
});
export const when = (at: string) => time.format(new Date(at));
export const size = (bytes: number) => {
  let n = bytes;
  let unit = "B";
  for (const next of ["KB", "MB", "GB"])
    if (n >= 1024) [n, unit] = [n / 1024, next];
  return `${unit === "B" ? n : n.toFixed(1)} ${unit}`;
};

/** The end of the chosen day, where the person is. */
export const endOfDay = (day: string) =>
  day ? new Date(`${day}T23:59:59`).toISOString() : null;

export async function download(versionId: string, purpose?: string) {
  const { url } = await request<S<"DownloadLink">>(
    "POST",
    `/api/versions/${versionId}/download`,
    { purpose: purpose ?? null },
  );
  const link = document.createElement("a");
  link.href = url;
  link.download = "";
  link.click();
}
