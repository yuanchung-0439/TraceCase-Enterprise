import { useSyncExternalStore } from "react";
import { type Refusal, request, type S, type Target, upload } from "./api";

export interface Item {
  id: number;
  file: File;
  name: string;
  target: Target;
  share: number;
  state: "waiting" | "sending" | "failed" | S<"Safety">;
  error?: Refusal;
  documentId?: string;
  reason?: string | null;
}

const ATONCE = 2;
let items: Item[] = [];
let next = 1;
const listeners = new Set<() => void>();
const watch = (notify: () => void) => {
  listeners.add(notify);
  return () => listeners.delete(notify);
};
function change(id: number, patch: Partial<Item>) {
  items = items.map((i) => (i.id === id ? { ...i, ...patch } : i));
  for (const notify of listeners) notify();
}

export const useUploads = () => useSyncExternalStore(watch, () => items);

/** Changes whenever a file arrives or its inspection ends, so lists know when to load again. */
export const useUploadProgress = () =>
  useSyncExternalStore(watch, () =>
    items
      .filter((i) => i.documentId)
      .map((i) => i.id + i.state)
      .join(),
  );

export function add(files: Iterable<File>, target: Target) {
  items = [
    ...items,
    ...Array.from(files, (file) => ({
      id: next++,
      file,
      name: file.name,
      target,
      share: 0,
      state: "waiting" as const,
    })),
  ];
  start();
}

export function retry(id: number, name?: string, target?: Target) {
  const item = items.find((i) => i.id === id)!;
  change(id, {
    state: "waiting",
    share: 0,
    error: undefined,
    name: name ?? item.name,
    target: target ?? item.target,
  });
  start();
}

export function dismiss(id: number) {
  items = items.filter((i) => i.id !== id);
  for (const notify of listeners) notify();
}

export const isActive = () => items.some((i) => i.state === "sending" || i.state === "waiting");

let owner: string | undefined;
/** Nothing of one person's uploads may reach the next person on this tab. */
export function belongTo(person: string | undefined) {
  const before = owner;
  owner = person;
  if (!before || before === person) return; // A reloaded page keeps what is needed to resume.
  items = [];
  for (const key of Object.keys(localStorage)) if (key.startsWith("upload:")) localStorage.removeItem(key);
  for (const notify of listeners) notify();
}

function start() {
  for (const notify of listeners) notify();
  const free = ATONCE - items.filter((i) => i.state === "sending").length;
  for (const item of items.filter((i) => i.state === "waiting").slice(0, Math.max(0, free)))
    void send(item);
}

async function send({ id, file, name, target }: Item) {
  change(id, { state: "sending" });
  try {
    const renamed = name === file.name ? file : new File([file], name, { lastModified: file.lastModified });
    const done = await upload(renamed, target, (share) => change(id, { share }));
    change(id, { state: "Checking", share: 1, documentId: done.documentId });
    void follow(id, done);
  } catch (e) {
    change(id, { state: "failed", error: e as Refusal });
  }
  start();
}

async function follow(id: number, { documentId, versionId }: S<"UploadedView">) {
  while (items.some((i) => i.id === id)) {
    await new Promise((r) => setTimeout(r, 3000));
    try {
      const document = await request<S<"DocumentView">>("GET", `/api/documents/${documentId}`, undefined, undefined, true);
      const version = document.versions.find((v) => v.id === versionId);
      if (version && version.safety !== "Checking") {
        change(id, { state: version.safety, reason: version.reason });
        // The list already shows it. Only problems stay, so the tray does not cover the page.
        if (version.safety === "Available") setTimeout(() => dismiss(id), 4000);
        return;
      }
    } catch (e) {
      // Deleted, or the session ended. A lost connection or a restarting server is worth another try.
      const { status } = e as Refusal;
      if (status >= 400 && status < 500) return dismiss(id);
    }
  }
}

addEventListener("beforeunload", (e) => {
  if (isActive()) e.preventDefault();
});
