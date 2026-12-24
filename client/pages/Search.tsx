import { type ReactNode, useEffect, useState } from "react";
import { CircleHelp, FileSearch, Search, Send, SlidersHorizontal } from "lucide-react";
import { type Refusal, request, type S } from "../api";
import { PersonPicker, type Principal } from "../PersonPicker";
import { inOrder } from "../Side";
import { address, Field, FileMark, Icon, LevelMark, Link, Loading, navigate, Problem, Rings, text, today, useData, useMore, when } from "../ui";

type Hit = S<"Hit">;
type Space = S<"SpaceView">;

const FORMATS = { docx: "Word", xlsx: "Excel", pptx: "PowerPoint", pdf: "PDF", txt: "純文字" };
const TIMES = { month: "最近一個月", year: "最近一年", dates: "指定日期" };

/** The two ways to look for something share one place in the menu. */
function Ways({ asking, query, children }: { asking?: boolean; query: string; children: ReactNode }) {
  return (
    <main className="search">
      <nav className="tabs views" aria-label="搜尋方式">
        <Link href={address("/search", { q: query })} current={!asking}>
          <Icon of={FileSearch} />
          找文件
        </Link>
        <Link href={address("/ask", { q: query })} current={asking}>
          <Icon of={CircleHelp} />
          問文件
        </Link>
      </nav>
      {children}
    </main>
  );
}

export function SearchPage({ params, spaces }: { params: URLSearchParams; spaces?: Space[] }) {
  const query = params.get("q") ?? "";
  const [within, format, type, time] = ["in", "format", "type", "time"].map((k) => params.get(k) ?? "") as [string, string, string, string];
  const [responsible, setResponsible] = useState<Principal | null>(null);
  const [open, setOpen] = useState(false);
  const types = useData<S<"DocumentType">[]>("/api/document-types");
  const dates = time === "month" ? { from: today(-30) } : time === "year" ? { from: today(-365) } : time === "dates" ? { from: params.get("from"), to: params.get("to") } : {};
  const list = useMore<Hit, S<"SearchResult">>(
    query &&
      address("/api/search", {
        q: query,
        ...(within === "shared" ? { shared: "true" } : { spaceId: within }),
        ...{ extension: format, typeId: type, responsibleId: responsible?.id, ...dates },
      }),
    (h) => h.documentId,
  );
  const change = (patch: Record<string, string>) => navigate(address("/search", { ...Object.fromEntries(params), ...patch }), true);
  const narrowed = !!(within || format || type || time || responsible);
  const place = within === "shared" ? "與我分享的文件裡" : (spaces?.find((s) => s.id === within)?.name ?? (narrowed ? "這個範圍裡" : ""));
  const words = query.split(/\s+/).filter(Boolean);
  const select = (key: string, label: string, value: string, all: string, options: [string, string][]) => (
    <Field label={label}>
      <select value={value} onChange={(e) => change({ [key]: e.target.value })}>
        <option value="">{all}</option>
        {options.map(([v, name]) => (
          <option key={v} value={v}>
            {name}
          </option>
        ))}
      </select>
    </Field>
  );
  return (
    <Ways query={query}>
      <h1 tabIndex={-1} className="unseen">
        {query ? `「${query}」的搜尋結果` : "搜尋文件"}
      </h1>
      <button type="button" className="unfold" aria-expanded={open} onClick={() => setOpen(!open)}>
        <Icon of={SlidersHorizontal} />
        篩選{narrowed && "，已套用"}
      </button>
      <div className={`tools filters ${open ? "shown" : ""}`} role="group" aria-label="篩選">
        {select("in", "空間", within, "全部空間", [...inOrder(spaces).map((s): [string, string] => [s.id, s.name]), ["shared", "與我分享"]])}
        {select("format", "格式", format, "全部格式", Object.entries(FORMATS))}
        {select("type", "文件類型", type, "全部類型", types.data?.map((t): [string, string] => [t.id!, t.name]) ?? [])}
        <PersonPicker label="責任人" placeholder="所有人" value={responsible} onChange={setResponsible} peopleOnly />
        {select("time", "更新時間", time, "不限時間", Object.entries(TIMES))}
        {time === "dates" &&
          (["from", "to"] as const).map((key) => (
            <Field key={key} label={key === "from" ? "從" : "到"}>
              <input type="date" defaultValue={params.get(key) ?? ""} max={today()} onChange={(e) => change({ [key]: e.target.value })} />
            </Field>
          ))}
      </div>
      {!query ? (
        <p className="quiet">在上方輸入檔名或文件裡的字詞。</p>
      ) : !list.items ? (
        <Loading error={list.error} />
      ) : list.items.length ? (
        <>
          <ul className="hits">
            {list.items.map((h) => (
              <Found key={h.documentId} hit={h} words={words} />
            ))}
          </ul>
          <Problem error={list.error} />
          {list.more && (
            <button type="button" className="more" disabled={list.busy} onClick={list.more}>
              載入更多
            </button>
          )}
          <p className="quiet" role="status">
            {list.more && "已列出 "}
            {list.items.length} 份文件。{list.first?.namesOnly && "字詞太短，只比對了檔名。"}
            {!!list.first?.skipped.length && `「${list.first.skipped.join("」「")}」太短，沒有用來搜尋。`}只搜尋你打得開的文件，被遮住的內容不會出現在這裡。
          </p>
        </>
      ) : (
        <div className="none">
          <Rings tones="jajgj" className="pale" />
          <h2>
            {place}沒有符合「{query}」的文件
          </h2>
          <p>試試更短的字詞。如果文件是其他部門的，請對方分享給你。</p>
          <div className="line">
            {narrowed && (
              <button
                type="button"
                className="primary"
                onClick={() => {
                  setResponsible(null);
                  navigate(address("/search", { q: query }), true);
                }}
              >
                <Icon of={Search} />
                搜尋全部空間
              </button>
            )}
            <Link className="button" href={address("/ask", { q: query })}>
              <Icon of={CircleHelp} />
              改用問文件
            </Link>
          </div>
        </div>
      )}
    </Ways>
  );
}

/** The words that were looked for, wherever they appear in the name. */
function Marked({ name, words }: { name: string; words: string[] }) {
  const parts = words.length ? name.split(new RegExp(`(${words.map((w) => w.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")).join("|")})`, "i")) : [name];
  return <>{parts.map((part, i) => (i % 2 ? <mark key={i}>{part}</mark> : part))}</>;
}

function Found({ hit, words }: { hit: Hit; words: string[] }) {
  const at = `/documents/${hit.documentId}`;
  return (
    <li>
      <FileMark name={hit.name} />
      <div>
        <div>
          <Link href={at}>
            <Marked name={hit.name} words={words} />
          </Link>
          <LevelMark level={hit.level} />
          <small>
            v{hit.version}，{hit.spaceName}，{when(hit.updatedAt, true)}
          </small>
        </div>
        {hit.page ? (
          <>
            <p>
              {hit.snippet.map((piece, i) => (piece.match ? <mark key={i}>{piece.text}</mark> : piece.text))}
            </p>
            <Link className="to" href={address(at, { v: String(hit.version), page: String(hit.page) })} aria-label={`打開第 ${hit.page} 頁，${hit.name}`}>
              打開第 {hit.page} 頁
            </Link>
          </>
        ) : (
          <p className="quiet">檔名符合</p>
        )}
      </div>
    </li>
  );
}

export function AskPage({ query }: { query: string }) {
  const [state, setState] = useState<{ query: string; answer?: S<"Answer">; error?: Refusal }>();
  const [turn, setTurn] = useState(0);
  useEffect(() => {
    if (!query) return;
    let live = true;
    setState(undefined);
    request<S<"Answer">>("POST", "/api/search/ask", { question: query }).then(
      (answer) => live && setState({ query, answer }),
      (error: Refusal) => live && setState({ query, error }),
    );
    return () => {
      live = false;
    };
  }, [query, turn]);
  const done = state?.query === query ? state : undefined;
  const found = done?.answer?.mode === "Insufficient" ? [] : (done?.answer?.citations ?? []);
  return (
    <Ways asking query={query}>
      <h1 tabIndex={-1} className="unseen">
        問文件
      </h1>
      <form
        className="question"
        onSubmit={(e) => {
          e.preventDefault();
          const q = text(new FormData(e.currentTarget), "question");
          if (q === query) setTurn(turn + 1);
          else navigate(address("/ask", { q }));
        }}
      >
        <Field label="你想知道什麼？">
          <input key={query} name="question" required maxLength={200} defaultValue={query} placeholder="例如：出差回來多久內要核銷？" />
        </Field>
        <button className="primary" disabled={!!query && !done}>
          <Icon of={Send} />
          問文件
        </button>
      </form>
      {!query ? (
        <p className="quiet">平台會從你打得開的文件裡，找出回答問題的原文和出處。</p>
      ) : !done ? (
        <p className="quiet" role="status">
          正在從文件裡找原文
        </p>
      ) : done.error ? (
        <Problem error={done.error} />
      ) : found.length ? (
        <>
          <section className="answer" aria-live="polite">
            <h2>文件裡這樣寫</h2>
            <ul>
              {found.map((c) => (
                <li key={c.documentId + c.page + c.quote}>
                  <blockquote>{c.quote}</blockquote>
                  <Link href={address(`/documents/${c.documentId}`, { v: String(c.version), page: String(c.page) })}>
                    <FileMark name={c.name} />
                    <span>
                      <strong>{c.name}</strong>
                      <small>
                        v{c.version}，第 {c.page} 頁
                      </small>
                    </span>
                  </Link>
                </li>
              ))}
            </ul>
          </section>
          <p className="quiet">平台只摘錄文件原文，不會自己寫答案。多份文件說法不同時，請以生效中的制度為準。</p>
        </>
      ) : (
        <div className="none" role="status">
          <Rings tones="jajgj" className="pale" />
          <h2>你看得到的文件裡沒有寫到</h2>
          <p>換成制度裡可能用的說法再問一次，或用關鍵字直接找相關的文件。</p>
          <Link className="button" href="/search">
            <Icon of={FileSearch} />
            改用關鍵字找文件
          </Link>
        </div>
      )}
    </Ways>
  );
}
