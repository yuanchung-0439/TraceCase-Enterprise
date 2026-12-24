import { useState } from "react";
import { Refusal, request, type S } from "../api";
import { Field, Problem, text, useAction, useData } from "../ui";

export const Brand = () => (
  <span className="brand">
    <img src="/icon.svg" alt="" width="28" height="28" />
    TraceCase
  </span>
);

const EXTERNAL: Record<string, string> = {
  external_failed: "公司單一登入沒有完成，請再試一次。",
};

export function Login({ onDone }: { onDone: () => void }) {
  const { data: options } = useData<S<"SignInOptions">>("/api/auth/options");
  const { busy, error, onSubmit } = useAction();
  const returned = new URLSearchParams(location.search).get("error");
  return (
    <main className="gate">
      <form
        onSubmit={onSubmit(async (form) => {
          await request("POST", "/api/auth/login", { login: text(form, "login"), password: String(form.get("password")) });
          onDone();
        })}
      >
        <Brand />
        <h1>登入文件管理平台</h1>
        {returned && (
          <p className="problem" role="alert">
            {EXTERNAL[returned] ?? "這個公司帳號尚未開通，請洽平台管理員。"}
          </p>
        )}
        {options?.external && (
          <a className="button primary" href="/api/auth/external">
            使用公司帳號登入
          </a>
        )}
        <Field label="帳號">
          <input name="login" autoComplete="username" required autoFocus />
        </Field>
        <Field label="密碼">
          <input name="password" type="password" autoComplete="current-password" required />
        </Field>
        <Problem error={error} />
        <button className={options?.external ? "" : "primary"} disabled={busy}>
          登入
        </button>
      </form>
    </main>
  );
}

export function NewPassword({ onDone }: { onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const [next, setNext] = useState("");
  return (
    <main className="gate">
      <form
        onSubmit={onSubmit(async (form) => {
          if (form.get("again") !== next) throw new Refusal(0, "mismatch", "兩次輸入的新密碼不同，請重新輸入。");
          await request("POST", "/api/auth/password", { current: String(form.get("current")), next });
          onDone();
        })}
      >
        <Brand />
        <h1>設定自己的密碼</h1>
        <p>管理員配發的是臨時密碼。改成只有你知道的密碼後，就能開始使用。</p>
        <Field label="目前的臨時密碼">
          <input name="current" type="password" autoComplete="current-password" required autoFocus />
        </Field>
        <Field label="新密碼" hint="至少 12 個字">
          <input type="password" autoComplete="new-password" required minLength={12} value={next} onChange={(e) => setNext(e.target.value)} />
        </Field>
        <Field label="再輸入一次新密碼">
          <input name="again" type="password" autoComplete="new-password" required />
        </Field>
        <Problem error={error} />
        <button className="primary" disabled={busy}>
          設定新密碼
        </button>
      </form>
    </main>
  );
}
