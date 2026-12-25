import { useState } from "react";
import { Check, Clock3, TriangleAlert, Undo2 } from "lucide-react";
import { type Refusal, request, type S } from "../api";
import { useChanges } from "../live";
import { Chain, due, isLate, KindMark, SEAL } from "../Trail";
import { FileMark, Icon, Link, Loading, navigate, Problem, useAction, useData, when } from "../ui";

type Item = S<"InboxItem">;
type Page = S<"InboxPage">;
export interface Waiting {
  data?: Page;
  error?: Refusal;
}

const VIEWS = [
  { id: "waiting", name: "待我簽" },
  { id: "sent", name: "我送出的" },
  { id: "finished", name: "已完成" },
];
export const isView = (id?: string) => !id || VIEWS.some((v) => v.id === id);

export function Approvals({ view = "waiting", waiting }: { view?: string; waiting: Waiting }) {
  const count = waiting.data?.items.length ?? 0;
  return (
    <main>
      <h1 tabIndex={-1}>簽核</h1>
      <nav className="tabs views" aria-label="簽核清單">
        {VIEWS.map((v) => (
          <Link key={v.id} href={v.id === "waiting" ? "/approvals" : `/approvals/${v.id}`} current={v.id === view}>
            {v.name}
            {v.id === "waiting" && count > 0 && <span className="count solid">{count}</span>}
          </Link>
        ))}
      </nav>
      {view === "waiting" ? <Mine {...waiting} /> : <Past key={view} view={view} />}
    </main>
  );
}

const Name = ({ item }: { item: Item }) => (
  <td className="name">
    <FileMark name={item.documentName} />
    <span>
      <Link href={hrefOf(item)}>{item.documentName}</Link>
      {item.number && <small>{item.number}</small>}
    </span>
  </td>
);
const hrefOf = (item: Item) => (item.kind === "Inspection" ? "/admin/reviews" : `/approvals/${item.id}`);

function Table({ items, heads, cells }: { items: Item[]; heads: string[]; cells: (item: Item) => React.ReactNode }) {
  return (
    <div className="panel">
      <table className="cases">
        <thead>
          <tr>
            {["文件", "用途", ...heads].map((h) => (
              <th key={h}>{h}</th>
            ))}
          </tr>
        </thead>
        <tbody>
          {items.map((i) => (
            <tr
              key={i.id}
              className="opens"
              onClick={(e) => {
                if (!(e.target as Element).closest("a") && !getSelection()?.toString()) navigate(hrefOf(i));
              }}
            >
              <Name item={i} />
              <td>
                <KindMark kind={i.kind} />
              </td>
              {cells(i)}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

export const Due = ({ at }: { at: string }) =>
  isLate(at) ? (
    <span className="late">
      <Icon of={TriangleAlert} />
      {due(at)}
    </span>
  ) : (
    <>{when(at)}</>
  );

function Mine({ data, error }: Waiting) {
  if (!data) return <Loading error={error} />;
  if (!data.items.length) return <p className="quiet">目前沒有等你簽核的案件。輪到你時，平台會通知你。</p>;
  return (
    <>
      <Table
        items={data.items}
        heads={["送件人", "輪到", "期限"]}
        cells={(i) => (
          <>
            <td>{i.requester}</td>
            <td>
              {i.stepName ?? "資安"}
              {i.onBehalfOf && <small>代理{i.onBehalfOf}</small>}
            </td>
            <td>{i.dueAt ? <Due at={i.dueAt} /> : <span className="quiet">沒有期限</span>}</td>
          </>
        )}
      />
      <p className="quiet">核准前需要再次確認身分，所以沒有批次核准。</p>
    </>
  );
}

export function progressOf(i: Item) {
  const now = i.currentStep ?? 0;
  const all = i.state === "Signing" || i.state === "Done";
  const steps = (i.steps ?? []).map((name, n) => ({ name, state: all || n + 1 < now ? ("done" as const) : n + 1 === now && i.state === "Open" ? ("now" as const) : ("wait" as const) }));
  return i.companySignature ? [...steps, { name: SEAL, state: all ? ("now" as const) : ("gold" as const) }] : steps;
}

const RESULTS: Partial<Record<S<"ApprovalState">, { name: string; tone: string; icon: typeof Check }>> = {
  Done: { name: "已核准", tone: "good", icon: Check },
  Returned: { name: "已退回", tone: "bad", icon: Undo2 },
  Withdrawn: { name: "已撤回", tone: "quiet", icon: Undo2 },
  Failed: { name: "無法繼續", tone: "bad", icon: TriangleAlert },
};
function Result({ state }: { state: S<"ApprovalState"> }) {
  const { name, tone, icon } = RESULTS[state] ?? { name: "後續關卡進行中", tone: "going", icon: Clock3 };
  return (
    <span className={`result ${tone}`}>
      <Icon of={icon} />
      {name}
    </span>
  );
}

function Past({ view }: { view: string }) {
  const sent = view === "sent";
  const path = `/api/inbox?view=${sent ? "Sent" : "Finished"}`;
  const { data, error, reload } = useData<Page>(path);
  const [more, setMore] = useState<Page>();
  const { busy, error: refused, run } = useAction();
  // Loading the first page again would leave a gap before the pages that follow it.
  useChanges(more ? nothing : reload);
  if (!data) return <Loading error={error} />;
  const items = [...data.items, ...(more?.items ?? [])];
  const next = more ? more.next : data.next;
  if (!items.length) return <p className="quiet">{sent ? "你目前沒有進行中的案件。可以從文件頁送審或提出申請。" : "還沒有已完成的案件。"}</p>;
  return (
    <>
      <Table
        items={items}
        heads={sent ? ["進度", "送出"] : ["送件人", "結果", "時間"]}
        cells={(i) =>
          sent ? (
            <>
              <td>{i.state === "Failed" ? <Result state="Failed" /> : <Chain steps={progressOf(i)} />}</td>
              <td>{when(i.createdAt)}</td>
            </>
          ) : (
            <>
              <td>{i.requester}</td>
              <td>
                <Result state={i.state} />
              </td>
              <td>{when(i.closedAt ?? i.createdAt)}</td>
            </>
          )
        }
      />
      <Problem error={refused} />
      {next && (
        <button
          type="button"
          className="more"
          disabled={busy}
          onClick={() =>
            void run(async () => {
              const page = await request<Page>("GET", `${path}&cursor=${next}`);
              setMore({ items: [...(more?.items ?? []), ...page.items], next: page.next });
            })
          }
        >
          載入更多
        </button>
      )}
    </>
  );
}
const nothing = () => {};
