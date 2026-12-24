import { request, type S } from "../api";
import { useChanges } from "../live";
import { Link, Problem, useAction, useData, when } from "../ui";

/** Links that were handed to people outside, on the document they lead to. */
export function ExternalLinks({ documentId }: { documentId: string }) {
  const { data, reload } = useData<S<"LinkView">[]>(`/api/documents/${documentId}/links`);
  useChanges(reload);
  const { busy, error, run } = useAction();
  if (!data?.length) return null;
  return (
    <section className="stack">
      <h3>對外連結</h3>
      <ul className="members">
        {data.map((l) => (
          <li key={l.id}>
            <span>
              <strong>{l.recipient}</strong>
              <small>
                v{l.version}，{l.createdBy}，到 {when(l.expiresAt, true)}
              </small>
              <small>
                已下載 {l.downloads} 次，最多 {l.maxDownloads} 次
              </small>
              {l.approvalId && (
                <small>
                  <Link href={`/approvals/${l.approvalId}`}>查看案件</Link>
                </small>
              )}
            </span>
            {l.live ? (
              <button type="button" disabled={busy} onClick={() => void run(() => request("DELETE", `/api/links/${l.id}`).then(reload))}>
                撤銷
              </button>
            ) : (
              <span className="quiet">{l.revoked ? "已撤銷" : "已失效"}</span>
            )}
          </li>
        ))}
      </ul>
      <Problem error={error} />
    </section>
  );
}
