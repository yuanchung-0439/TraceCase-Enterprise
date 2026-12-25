import type { components } from "./schema";

type Schemas = components["schemas"];
/** A named type from contracts/openapi.json. */
export type S<K extends keyof Schemas> = NonNullable<Schemas[K]>;

export class Refusal extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
    message: string,
    readonly extra: Record<string, unknown> = {},
  ) {
    super(message);
  }
}

/** Called when the session has ended, so the page can ask for a new sign-in. */
export const session = { ended: () => {} };

export async function request<T = void>(
  method: string,
  path: string,
  body?: unknown,
  revision?: number,
  background = false,
): Promise<T> {
  const raw = body instanceof Blob;
  const headers: Record<string, string> = { "X-TraceCase": "1" };
  if (body !== undefined && !raw) headers["Content-Type"] = "application/json";
  // The page asks by itself, so this must not keep an unattended session alive.
  if (background) headers["X-Background"] = "1";
  if (revision !== undefined) headers["If-Match"] = `"${revision}"`;
  let response: Response;
  try {
    response = await fetch(path, {
      method,
      headers,
      body: body === undefined ? undefined : raw ? body : JSON.stringify(body),
    });
  } catch {
    throw new Refusal(
      0,
      "offline",
      "無法連線到平台，請檢查網路連線後再試一次。",
    );
  }
  if (response.status === 204) return undefined as T;
  if (response.ok) return response.json();
  const problem = await response.json().catch(() => null);
  if (problem?.code === "signed_out") session.ended();
  const { code, detail, status: _, ...extra } = problem ?? {};
  throw new Refusal(
    response.status,
    code ?? `http_${response.status}`,
    detail ?? "平台暫時沒有回應，請稍後再試一次。",
    extra,
  );
}

export function chunks(size: number, chunkSize: number) {
  return Array.from({ length: Math.ceil(size / chunkSize) }, (_, i) => ({
    number: i + 1,
    from: i * chunkSize,
    to: Math.min(size, (i + 1) * chunkSize),
  }));
}

export interface Target {
  spaceId: string;
  folderId?: string | null;
  documentId?: string;
  baseVersion?: number | null;
  level?: string;
}

const PARALLEL = 3;
const TRIES = 5;
const pause = (ms: number) => new Promise((r) => setTimeout(r, ms));

/**
 * Sends a file in chunks. Remembers the upload, so choosing the same file again after a lost
 * connection or a closed tab sends only what is missing.
 */
export async function upload(
  file: File,
  target: Target,
  progress: (share: number) => void,
  retryDelay = 1000,
): Promise<S<"UploadedView">> {
  const saved = globalThis.localStorage;
  const key = `upload:${JSON.stringify([file.name, file.size, file.lastModified, target])}`;
  const known = saved?.getItem(key);
  let started: S<"UploadView"> | undefined;
  if (known)
    started = await request<S<"UploadView">>(
      "GET",
      `/api/uploads/${known}`,
    ).catch((e: Refusal) => {
      if (e.status !== 404) throw e;
      return undefined;
    });
  started ??= await request<S<"UploadView">>("POST", "/api/uploads", {
    ...target,
    name: file.name,
    size: file.size,
  });
  const { id, chunkSize, received } = started;
  saved?.setItem(key, id);

  const all = chunks(file.size, chunkSize);
  const waiting = all.filter((c) => !received.includes(c.number));
  let sent = file.size - waiting.reduce((sum, c) => sum + c.to - c.from, 0);
  progress(sent / file.size);

  // A refusal will not change by itself. A lost connection or a restarting server may.
  // Both steps are safe to repeat.
  const steady = async <T>(step: () => Promise<T>) => {
    for (let tries = 1; ; tries++) {
      try {
        return await step();
      } catch (e) {
        const { status } = e as Refusal;
        if ((status > 0 && status < 500) || tries === TRIES) {
          waiting.length = 0;
          throw e;
        }
        await pause(retryDelay * tries);
      }
    }
  };
  const send = async () => {
    for (let c = waiting.shift(); c; c = waiting.shift()) {
      const { number, from, to } = c;
      await steady(() =>
        request(
          "PUT",
          `/api/uploads/${id}/chunks/${number}`,
          file.slice(from, to),
        ),
      );
      sent += c.to - c.from;
      progress(sent / file.size);
    }
  };
  try {
    await Promise.all(Array.from({ length: PARALLEL }, send));
    const done = await steady(() =>
      request<S<"UploadedView">>("POST", `/api/uploads/${id}/complete`, {}),
    );
    saved?.removeItem(key);
    return done;
  } catch (e) {
    // Refused for good, so a new attempt must start over. Waiting for the last version is not for good.
    const { status, code } = e as Refusal;
    if (status >= 400 && status < 500 && status !== 401 && code !== "version_pending")
      saved?.removeItem(key);
    throw e;
  }
}
