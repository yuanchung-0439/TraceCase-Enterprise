import type { S } from "../api";
import { LevelMark, Link, Loading, SafetyMark, useData, when } from "../ui";
import { useUploadProgress } from "../uploads";
import { useEffect } from "react";

type Doc = S<"DocumentItem">;

export function Home({ me, spaces }: { me: S<"MeView">; spaces?: S<"SpaceView">[] }) {
  const { data, error, reload } = useData<S<"PageOfDocumentItem">>("/api/documents", (d) => d.items.some((i) => i.pending === "Checking"));
  const security = me.duties.includes("Security");
  const reviews = useData<S<"ReviewItem">[]>(security ? "/api/reviews" : null);
  const progress = useUploadProgress();
  useEffect(reload, [progress, reload]);
  const mine = data?.items.filter((d) => d.pending) ?? [];
  const waiting = reviews.data?.filter((r) => !r.mine).length ?? 0;
  return (
    <main className="home">
      <h1 tabIndex={-1}>{me.name}</h1>
      <nav className="shelf" aria-label="我的空間">
        {spaces?.map((s) => (
          <Link key={s.id} href={`/files/${s.id}`} className={`binder ${s.kind}`} title={s.name}>
            <span>{s.name}</span>
          </Link>
        ))}
      </nav>
      {waiting > 0 && (
        <p className="notice">
          有 {waiting} 個檔案等待人工查核。 <Link href="/admin/reviews">開始查核</Link>
        </p>
      )}
      {mine.length > 0 && (
        <section>
          <h2>我上傳的檔案，尚未開放</h2>
          <DocumentTable items={mine} />
        </section>
      )}
      <section>
        <h2>最近文件</h2>
        {!data ? (
          <Loading error={error} />
        ) : data.items.length ? (
          <DocumentTable items={data.items.slice(0, 12)} />
        ) : (
          <p className="quiet">還沒有文件。從上方選擇一個空間，上傳第一份檔案。</p>
        )}
      </section>
    </main>
  );
}

export const status = (d: Doc) => d.pending ?? "Available";

export function DocumentTable({ items, place = true, actions }: { items: Doc[]; place?: boolean; actions?: (d: Doc) => React.ReactNode }) {
  return (
    <table className="documents">
      <thead>
        <tr>
          <th>名稱</th>
          <th>分級</th>
          <th>狀態</th>
          {place && <th className="wide">空間</th>}
          <th className="wide">責任人</th>
          <th className="wide">更新時間</th>
          {actions && <th>動作</th>}
        </tr>
      </thead>
      <tbody>
        {items.map((d) => (
          <tr key={d.id}>
            <td className="name">
              {d.deletedAt ? d.name : <Link href={`/documents/${d.id}`}>{d.name}</Link>}
              {d.currentVersion && <small>v{d.currentVersion}</small>}
            </td>
            <td>{d.currentVersion ? <LevelMark level={d.level} /> : <span className="quiet">未定</span>}</td>
            <td>
              <SafetyMark safety={status(d)} newer={d.currentVersion !== null} />
            </td>
            {place && <td className="wide">{d.spaceName}</td>}
            <td className="wide">{d.responsibleName}</td>
            <td className="wide">{when(d.updatedAt)}</td>
            {actions && <td>{actions(d)}</td>}
          </tr>
        ))}
      </tbody>
    </table>
  );
}
