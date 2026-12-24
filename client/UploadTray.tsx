import { useState } from "react";
import { type Refusal, request, type S } from "./api";
import { ChevronDown } from "lucide-react";
import { FileMark, Icon, Link, reasonText, SAFETY, SafetyMark } from "./ui";
import { dismiss, type Item, retry, useUploads } from "./uploads";

const another = (name: string) => {
  const dot = name.lastIndexOf(".");
  const [stem, ending] = dot > 0 ? [name.slice(0, dot), name.slice(dot)] : [name, ""];
  const n = / \((\d+)\)$/.exec(stem);
  return n ? `${stem.slice(0, n.index)} (${Number(n[1]) + 1})${ending}` : `${stem} (2)${ending}`;
};

function Row({ item }: { item: Item }) {
  const [error, setError] = useState<Refusal>();
  const existing = item.error?.extra.documentId as string | undefined;
  const taken = item.error?.code === "name_exists";
  const asVersion = async () => {
    try {
      const doc = await request<S<"DocumentView">>("GET", `/api/documents/${existing}`);
      retry(item.id, doc.name, {
        spaceId: doc.spaceId,
        folderId: doc.folderId,
        documentId: doc.id,
        baseVersion: doc.currentVersion,
        level: item.target.level,
      });
    } catch (e) {
      setError(e as Refusal);
    }
  };
  const done = item.state in SAFETY;
  return (
    <li>
      <div className="tray-name">
        <FileMark name={item.name} />
        {item.documentId ? <Link href={`/documents/${item.documentId}`}>{item.name}</Link> : <span>{item.name}</span>}
        {item.state === "sending" && <span>{Math.round(item.share * 100)}%</span>}
        {item.state === "waiting" && <span className="quiet">等候中</span>}
        {(item.state === "Checking" || item.state === "Available") && <SafetyMark safety={item.state} />}
        {(done || item.state === "failed") && (
          <button type="button" className="plain" aria-label={`移除 ${item.name}`} onClick={() => dismiss(item.id)}>
            移除
          </button>
        )}
      </div>
      {item.state === "sending" || item.state === "waiting" ? (
        <progress value={item.share} aria-label={`${item.name} 上傳進度`} />
      ) : item.state === "failed" ? (
        <>
          <p className="problem" role="alert">
            {(error ?? item.error)!.message}
          </p>
          <div className="line">
            {taken && existing && (
              <button type="button" onClick={() => void asVersion()}>
                上傳為新版本
              </button>
            )}
            {taken ? (
              <button type="button" onClick={() => retry(item.id, another(item.name))}>
                改名為「{another(item.name)}」
              </button>
            ) : (
              <button type="button" onClick={() => retry(item.id)}>
                再試一次
              </button>
            )}
          </div>
        </>
      ) : (
        item.reason && <p className="quiet">{reasonText(item.reason)}</p>
      )}
    </li>
  );
}

export function UploadTray() {
  const items = useUploads();
  if (!items.length) return null;
  return (
    <details className="tray" aria-label="上傳進度" open>
      <summary>
        上傳 {items.length} 個檔案
        <Icon of={ChevronDown} />
      </summary>
      <ul>
        {items.map((item) => (
          <Row key={item.id} item={item} />
        ))}
      </ul>
    </details>
  );
}
