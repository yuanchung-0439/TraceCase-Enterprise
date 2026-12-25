import { type AnchorHTMLAttributes, type FormEvent, type ReactElement, type ReactNode, cloneElement, useCallback, useEffect, useId, useRef, useState, useSyncExternalStore } from "react";
import { BookOpen, Briefcase, Building2, Check, Clock3, Ellipsis, LoaderCircle, type LucideIcon, TriangleAlert, Upload, UserRound, X } from "lucide-react";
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
/** A path with its query. What is empty is left out. */
export function address(path: string, query: Record<string, string | null | undefined>) {
  const params = new URLSearchParams(Object.entries(query).filter((e): e is [string, string] => !!e[1]));
  return path + (params.size ? `?${params}` : "");
}
/** A question goes to the documents, words go to the search. */
export const isQuestion = (q: string) => /[?？嗎呢]$|什麼|甚麼|多久|多少|多長|幾[天日個次年月]|如何|怎麼|怎樣|為何|哪[裡些個一]|誰|是否|可不可以|能不能|要不要/.test(q.trim());
export const useAddress = () => useSyncExternalStore(watchAddress, () => location.pathname + location.search);

export function Link({
  href,
  current,
  ...rest
}: AnchorHTMLAttributes<HTMLAnchorElement> & {
  href: string;
  /** "location" marks the place that holds the open document. */
  current?: boolean | "location";
}) {
  return (
    <a
      {...rest}
      href={href}
      aria-current={current === true ? "page" : current || undefined}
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
  const opened = useRef<string | null>(null);
  useEffect(() => {
    if (!path) return;
    let live = true;
    let timer = 0;
    // Only opening something counts as activity. What follows a click has the click's own request.
    const again = opened.current === path;
    opened.current = path;
    request<T>("GET", path, undefined, undefined, again).then(
      (data) => {
        if (!live) return;
        setState({ path, data });
        if (isBusy.current?.(data)) timer = window.setTimeout(() => setTurn((n) => n + 1), 3000);
      },
      (error: Refusal) => {
        if (!live) return;
        setState((s) => ({ path, data: s.path === path ? s.data : undefined, error }));
        // A list that watches for changes keeps watching through a short outage.
        if (isBusy.current && (!error.status || error.status >= 500)) timer = window.setTimeout(() => setTurn((n) => n + 1), 3000);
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

/** Loads the next page on request and joins it to the first. */
export function useMore<Item, Page extends { items: Item[]; next: string | null }>(path: string | null | "", keyOf: (item: Item) => string, busy?: (page: Page) => boolean) {
  const first = useData<Page>(path || null, busy);
  const [asked, setAsked] = useState({ path, pages: 0 });
  const [rest, setRest] = useState<{ items: Item[]; next: string | null }>();
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<Refusal>();
  const pages = asked.path === path ? asked.pages : 0;
  const start = first.data?.next ?? null;
  // When the first page changes, rows move across its end. Loading the rest again keeps every row.
  useEffect(() => {
    if (!path || !pages || !start) return setRest(undefined);
    let live = true;
    const load = async () => {
      const items: Item[] = [];
      let next: string | null = start;
      for (let i = 0; i < pages && next; i++) {
        const page: Page = await request("GET", `${path}${path.includes("?") ? "&" : "?"}cursor=${next}`);
        items.push(...page.items);
        next = page.next;
      }
      if (live) setRest({ items, next });
    };
    setLoading(true);
    setError(undefined);
    load()
      .catch((e: Refusal) => live && setError(e))
      .finally(() => live && setLoading(false));
    return () => {
      live = false;
    };
  }, [path, pages, start]);
  const next = pages && rest ? rest.next : start;
  const seen = new Set(first.data?.items.map(keyOf));
  return {
    first: first.data,
    items: first.data && [...first.data.items, ...((pages && rest?.items.filter((i) => !seen.has(keyOf(i)))) || [])],
    error: first.error ?? error,
    reload: first.reload,
    more: next ? () => setAsked({ path, pages: pages + 1 }) : undefined,
    busy: loading,
  };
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

export const text = (form: FormData, name: string) => String(form.get(name) ?? "").trim();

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

export const Icon = ({ of: Drawing }: { of: LucideIcon }) => <Drawing aria-hidden="true" />;

/** Jade discs. Each letter is one ring from the outside in: j jade, a apricot, g gold. */
export const Rings = ({ tones, className = "" }: { tones: string; className?: string }) => {
  const step = 100 / (tones.length + 0.6);
  return (
    <svg className={`rings ${className}`} viewBox="0 0 200 200" aria-hidden="true">
      {[...tones].map((tone, i) => (
        <circle key={i} className={tone} cx="100" cy="100" r={100 - step * (i + 0.5)} strokeWidth={step * 0.62} />
      ))}
    </svg>
  );
};

export const SPACES: Record<S<"SpaceKind">, { name: string; icon: LucideIcon }> = {
  Department: { name: "部門", icon: Building2 },
  Project: { name: "專案", icon: Briefcase },
  Company: { name: "全公司", icon: BookOpen },
  Personal: { name: "個人", icon: UserRound },
};

const FORMATS: Record<string, string[]> = {
  text: ["doc", "docx", "odt", "rtf"],
  sheet: ["xls", "xlsx", "xlsm", "ods", "csv"],
  slides: ["ppt", "pptx", "odp"],
  pdf: ["pdf"],
  drawing: ["dwg", "dxf", "png", "jpg", "jpeg", "gif", "webp", "tif", "tiff", "bmp"],
};
const PHOTOS = FORMATS.drawing!.slice(2);
/** The short mark on a file and its colour group. */
export const fileKind = (name: string): [string, string] => {
  const dot = name.lastIndexOf(".");
  if (dot < 0) return ["FILE", ""];
  const ending = name.slice(dot + 1).toLowerCase();
  const group = Object.keys(FORMATS).find((g) => FORMATS[g]!.includes(ending)) ?? "";
  return [PHOTOS.includes(ending) ? "IMG" : ending.slice(0, 3).toUpperCase(), group];
};
export const FileMark = ({ name }: { name: string }) => {
  const [mark, group] = fileKind(name);
  return (
    <span className={`file ${group}`} aria-hidden="true">
      {mark}
    </span>
  );
};

/** With a ring in the colour of the person's cursor while editing. */
export const Avatar = ({ name, ring }: { name: string; ring?: string }) => (
  <span className={ring ? "avatar here" : "avatar"} style={ring ? { borderColor: ring, color: ring } : undefined} aria-hidden="true">
    {[...name][0]}
  </span>
);

export function FileButton({ children, onFiles, disabled, second, ...input }: { children: ReactNode; onFiles: (files: File[]) => void; disabled?: boolean; /** Something else is the main action. */ second?: boolean; accept?: string; multiple?: boolean }) {
  return (
    <label className={second ? "button" : "button primary"}>
      <Icon of={Upload} />
      {children}
      <input
        {...input}
        type="file"
        disabled={disabled}
        onChange={(e) => {
          onFiles([...e.target.files!]);
          e.target.value = "";
        }}
      />
    </label>
  );
}

/** A modal layer. The browser keeps focus inside, closes it with Escape and returns focus afterwards. */
export function Modal({ label, className, light, onClose, children }: { label: string; className?: string; /** A click beside it closes it too. */ light?: boolean; onClose: () => void; children: ReactNode }) {
  const ref = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    const dialog = ref.current!;
    dialog.showModal();
    return () => dialog.close();
  }, []);
  return (
    <dialog
      ref={ref}
      className={className}
      aria-label={label}
      onClick={(e) => light && e.target === e.currentTarget && onClose()}
      onCancel={(e) => {
        e.preventDefault();
        onClose();
      }}
    >
      {children}
    </dialog>
  );
}

export function Dialog({ title, wide, onClose, children }: { title: string; wide?: boolean; onClose: () => void; children: ReactNode }) {
  return (
    <Modal label={title} className={wide ? "wider" : undefined} onClose={onClose}>
      <header>
        <h2>{title}</h2>
        <button type="button" className="plain icon" aria-label="關閉" onClick={onClose}>
          <Icon of={X} />
        </button>
      </header>
      {children}
    </Modal>
  );
}

/** Actions that are needed less often. */
export function More({ className = "", children }: { className?: string; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  return (
    <div
      className={`choose ${className}`}
      // Lets Safari, where buttons take no focus, keep it inside while one is pressed.
      tabIndex={-1}
      onBlur={(e) => !e.currentTarget.contains(e.relatedTarget) && setOpen(false)}
      onKeyDown={(e) => {
        if (e.key !== "Escape" || !open) return;
        setOpen(false);
        button.current?.focus();
      }}
    >
      <button ref={button} type="button" aria-expanded={open} onClick={() => setOpen(!open)}>
        <Icon of={Ellipsis} />
        更多
      </button>
      {open && <div onClick={() => setOpen(false)}>{children}</div>}
    </div>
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

/** Pages that belong together, one of them open. */
export const Switch = ({ label, items }: { label: string; items: { name: string; href: string; current: boolean }[] }) => (
  <nav className="toggle" aria-label={label}>
    {items.map((i) => (
      <Link key={i.href} href={i.href} current={i.current}>
        {i.name}
      </Link>
    ))}
  </nav>
);

const narrow = globalThis.matchMedia?.("(max-width: 760px)");
const watchWidth = (notify: () => void) => {
  narrow?.addEventListener("change", notify);
  return () => narrow?.removeEventListener("change", notify);
};
export const useNarrow = () => useSyncExternalStore(watchWidth, () => !!narrow?.matches);

const LEVELS = { L1: "公開", L2: "內部", L3: "敏感", L4: "機密", L5: "極機密" };
export const levelName = (level: S<"Level">) => `${level} ${LEVELS[level]}`;
export const LevelMark = ({ level }: { level: S<"Level"> | null }) => level && <span className={`level ${level}`}>{levelName(level)}</span>;

export const SAFETY: Record<S<"Safety">, string> = {
  Checking: "檢測中",
  Available: "可用",
  NeedsReview: "待查核",
  Blocked: "已攔截",
};
const SAFETY_ICONS: Record<S<"Safety">, LucideIcon> = {
  Checking: LoaderCircle,
  Available: Check,
  NeedsReview: Clock3,
  Blocked: TriangleAlert,
};
export const SafetyIcon = ({ safety }: { safety: S<"Safety"> }) => <Icon of={SAFETY_ICONS[safety]} />;
export const SafetyMark = ({ safety, newer }: { safety: S<"Safety">; newer?: boolean }) => (
  <span className={`safety ${safety}`}>
    <SafetyIcon safety={safety} />
    {newer && safety !== "Available" && <span className="newer">新版</span>}
    <span>{SAFETY[safety]}</span>
  </span>
);

const REASONS: Record<string, string> = {
  secret: "檔案含有密碼或金鑰。請先更換外洩的憑證，從檔案中移除後再上傳新版。",
  restricted: "檔名或內容含有公司限制的字詞，或意圖操控自動處理的文字。請移除後再上傳新版。",
  appeal: "上傳者認為這是誤擋，等待資安人員查核。",
  malware: "防毒檢測發現惡意程式。請勿再開啟原檔，並立即通知資安人員。",
  unreadable: "檔案內容與副檔名不符。請用原本的程式重新存檔後再上傳新版。",
  hash_mismatch: "收到的內容與原檔不一致。請重新上傳。",
  rejected: "資安人員查核後未放行。",
  opaque: "平台無法自動讀取這個檔案的內容，需要資安人員查核後才能開放。",
  level_hold: "檔案內容的分級較高，需要資安人員查核後才能開放。",
  inspection_failed: "自動檢測未能完成，需要資安人員查核後才能開放。",
};
export const reasonText = (reason: string | null) => (reason ? (REASONS[reason] ?? "檔案未通過檢測，請洽資安人員。") : "");

export const ROLES: Record<S<"SpaceRole">, string> = {
  Viewer: "檢視",
  Editor: "編輯",
  Manager: "管理",
};

// Days and clocks are the organization's, as on the server, wherever the browser is.
const inZone = (timeZone?: string) => ({
  clock: new Intl.DateTimeFormat("zh-TW", { timeZone, hour: "2-digit", minute: "2-digit", hourCycle: "h23" }),
  /** 2026-12-26 08:00:00 */
  full: new Intl.DateTimeFormat("sv", { timeZone, dateStyle: "short", timeStyle: "medium" }),
  name: new Intl.DateTimeFormat("zh-TW", { timeZone, timeZoneName: "long" }),
});
let here = inZone();
/** From the server, before anything else is shown. */
export const keepTime = (timeZone?: string) => void (here = inZone(timeZone));
/** Whose time the pages show, if this computer shows another. */
export const elsewhere = (now = new Date()) =>
  inZone().full.format(now) === here.full.format(now) ? undefined : here.name.formatToParts(now).find((p) => p.type === "timeZoneName")!.value;

// A day has no time zone. UTC only counts it.
const date = new Intl.DateTimeFormat("zh-TW", { timeZone: "UTC", month: "long", day: "numeric" });
const fullDate = new Intl.DateTimeFormat("zh-TW", { timeZone: "UTC", year: "numeric", month: "long", day: "numeric" });
const plus = (day: string, days: number) => new Date(Date.parse(day) + days * 86_400_000).toISOString().slice(0, 10);
const dayOf = (at: Date) => here.full.format(at).slice(0, 10);
export const longToday = (now = new Date()) => date.format(new Date(dayOf(now)));
/** yyyy-mm-dd, as date fields use it. */
export const today = (later = 0, now = new Date()) => plus(dayOf(now), later);
/** A day without a clock, such as 2027-01-04. */
export const day = (at: string, now = new Date()) => (at.slice(0, 4) === dayOf(now).slice(0, 4) ? date : fullDate).format(new Date(at));
/** When something given to a person is due. */
export function dueOn(at: string | null, now = new Date()) {
  if (!at) return "沒有期限";
  const [first, next] = [today(0, now), today(1, now)];
  return at === first ? "今天到期" : at === next ? "明天到期" : at < first ? `${day(at, now)}到期` : `${day(at, now)}前`;
}
export const isOverdue = (at: string | null) => !!at && at < today();
/** Yesterday, today and tomorrow by name, other days by date. Brief leaves out the clock on those. */
export function when(at: string, brief = false, now = new Date()) {
  const then = new Date(at);
  const on = dayOf(then);
  const near = on === today(0, now) ? "今天" : on === today(-1, now) ? "昨天" : on === today(1, now) ? "明天" : undefined;
  const said = near ?? day(on, now);
  return brief && !near ? said : `${said} ${here.clock.format(then)}`;
}
export const size = (bytes: number) => {
  let n = bytes;
  let unit = "B";
  for (const next of ["KB", "MB", "GB"]) if (n >= 1024) [n, unit] = [n / 1024, next];
  return `${unit === "B" ? n : n.toFixed(1)} ${unit}`;
};

/** The moment a day begins. The second round is for days on which the clocks change. */
export function startOf(day: string, later = 0) {
  const wanted = Date.parse(plus(day, later));
  let at = wanted;
  for (let i = 0; i < 2; i++) at += wanted - Date.parse(here.full.format(at).replace(" ", "T") + "Z");
  return new Date(at).toISOString();
}
/** The last second of the chosen day. */
export const endOfDay = (day: string) => (day ? new Date(Date.parse(startOf(day, 1)) - 1000).toISOString() : null);

/** Signed asks for the PDF with the company's signature instead of the uploaded file. */
export async function download(versionId: string, purpose?: string, signed = false) {
  const { url } = await request<S<"DownloadLink">>("POST", `/api/versions/${versionId}/${signed ? "signed" : "download"}`, { purpose: purpose ?? null });
  const link = document.createElement("a");
  link.href = url;
  link.download = "";
  link.click();
}
