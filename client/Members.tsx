import { useState } from "react";
import { request, type S } from "./api";
import { PersonPicker, type Principal } from "./PersonPicker";
import { Avatar, endOfDay, Field, Loading, Problem, ROLES, text, useAction, useData, when } from "./ui";

type Grant = S<"GrantView">;
const KINDS: Record<Grant["kind"], string> = {
  Person: "",
  Department: "（全部成員）",
  DepartmentManagers: "（主管）",
};

/** Who has access, and a form to add someone. Used for spaces, restricted folders and shared documents. */
export function Members({
  path,
  folderId,
  label,
  action,
  roles,
  empty,
  responsible,
}: {
  path: string;
  folderId?: string;
  label: string;
  action: string;
  roles: S<"SpaceRole">[];
  empty: string;
  /** Set on documents: whether this person may confirm suspended shares. */
  responsible?: boolean;
}) {
  const { data, error, reload } = useData<Grant[]>(folderId ? `${path}?folderId=${folderId}` : path);
  const change = useAction();
  const [who, setWho] = useState<Principal | null>(null);
  const after = (work: Promise<unknown>) => change.run(() => work.then(reload));
  return (
    <>
      <form
        className="stack"
        onSubmit={change.onSubmit(async (form) => {
          if (!who) return;
          await request("POST", path, {
            kind: who.kind,
            principalId: who.id,
            role: text(form, "role"),
            expiresAt: endOfDay(text(form, "until")),
            ...(folderId && { folderId }),
          });
          setWho(null);
          reload();
        })}
      >
        <PersonPicker label={label} value={who} onChange={setWho} />
        <div className="line">
          <Field label="權限">
            <select name="role">
              {roles.map((r) => (
                <option key={r} value={r}>
                  {ROLES[r]}
                </option>
              ))}
            </select>
          </Field>
          <Field label="到期日（可不填）">
            <input name="until" type="date" />
          </Field>
        </div>
        <button className="primary" disabled={!who || change.busy}>
          {action}
        </button>
      </form>
      <Problem error={change.error} />
      {!data ? (
        <Loading error={error} />
      ) : data.length ? (
        <ul className="members">
          {data.map((g) => (
            <li key={g.id}>
              <Avatar name={g.principalName} />
              <span>
                <strong>
                  {g.principalName}
                  {KINDS[g.kind]}
                </strong>
                <small>
                  可{ROLES[g.role]}
                  {g.expiresAt && `，到 ${when(g.expiresAt, true)}`}
                </small>
                {g.suspended && <small className="problem">分級提高，已暫停。{responsible ? "請確認對方仍需要這份文件。" : "等待文件責任人確認。"}</small>}
              </span>
              {g.suspended && responsible && (
                <button type="button" onClick={() => void after(request("POST", `/api/grants/${g.id}/resume`))}>
                  恢復
                </button>
              )}
              <button type="button" className="plain" aria-label={`移除 ${g.principalName}`} onClick={() => void after(request("DELETE", `/api/grants/${g.id}`))}>
                移除
              </button>
            </li>
          ))}
        </ul>
      ) : (
        <p className="quiet">{empty}</p>
      )}
    </>
  );
}
