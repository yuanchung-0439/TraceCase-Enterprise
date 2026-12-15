import { create } from "zustand";
export type Step = {
  id: string;
  kind: string;
  arg: string;
  value: string;
  x: number;
  y: number;
};
export type Link = { source: string; target: string; port: string };
export type Graph = { name: string; nodes: Step[]; edges: Link[] };
export type Definition = {
  label: string;
  category: string;
  family: string;
  fields: string[];
};
export type Version = {
  id: number;
  spec: Graph;
  owner: string;
  parent: number | null;
  state: string;
  canReview: boolean;
  digest: string;
};
export type Catalog = {
  registry: Record<string, Definition>;
  versions: Version[];
  bindings: number[];
};
export type Trace = {
  id: string;
  kind: string;
  inputs: string[];
  status: string;
  ms?: number;
  details?: Record<string, unknown>;
  error?: string;
};
export type Run = {
  job: number;
  flow: number;
  name: string;
  doc: number;
  version: number;
  state: string;
  result: string;
  delivery?: string;
  actor: string;
  due: number;
  canReview: boolean;
  spec?: Graph;
  waiting: {
    node?: string;
    fingerprint?: string;
    roles?: string[];
    paused?: boolean;
  };
  votes: { actor: string; action: string; node: string }[];
  timeline: Trace[];
};
export type Host = {
  api: (route: string, body?: unknown, signal?: AbortSignal) => Promise<any>;
  workspace: {
    user: string;
    role: string;
    duty?: string;
    documents: {
      id: number;
      version: number;
      owner: string;
      name: string;
      locked?: boolean;
      held?: boolean;
      canRead?: boolean;
    }[];
  };
  close: () => void;
  quick: (
    box: HTMLDivElement,
    convert: (graph: Graph, doc: number) => Promise<void>,
  ) => Promise<void>;
};
export function layout(g: Graph) {
  const ranks = new Map<string, number>(),
    positions = new Map<string, { x: number; y: number }>();
  for (let i = 0; i < g.nodes.length; i++) {
    const row = g.nodes.filter(
      (n) =>
        !ranks.has(n.id) &&
        g.edges.every((e) => e.target !== n.id || ranks.has(e.source)),
    );
    if (!row.length) break;
    row.forEach((n, j) => {
      ranks.set(n.id, i);
      positions.set(n.id, {
        x: 300 + (j - (row.length - 1) / 2) * 282,
        y: 30 + 138 * i,
      });
    });
  }
  return {
    ...g,
    nodes: g.nodes.map((n) => ({ ...n, ...positions.get(n.id) })),
  };
}
export const edgeId = (l: Link) => [l.source, l.port, l.target].join(".");
export const defaults: Record<string, string> = {
  first: "10",
  last: "10",
  keywords: "10",
  level: "L3",
  template: "{{text}}",
  format: "txt",
  large: "1024",
  delay: "60",
  split: "800",
  context: "3",
  total: "10000",
};
export function example(
  name: string,
  steps: string[],
  paths?: [number, number, string?][],
): Graph {
  const nodes = steps.map((kind, i) => ({
    kind,
    x: 0,
    y: 0,
    id: "n" + i,
    arg: defaults[kind] || "",
    value: "",
  }));
  const edges = paths
    ? paths.map(([a, b, port]) => ({
        source: "n" + a,
        target: "n" + b,
        port: port || "next",
      }))
    : nodes
        .slice(1)
        .map((n, i) => ({ source: "n" + i, target: n.id, port: "next" }));
  return layout({ name, nodes, edges });
}
export const examples = [
  example(
    "機敏文件分級覆核",
    ["manual", "dlp", "level", "joint", "stats", "report", "report"],
    [
      [0, 1],
      [1, 2],
      [2, 3, "yes"],
      [2, 4, "no"],
      [3, 5],
      [4, 6],
    ],
  ),
  example(
    "平行檢查與主管簽核",
    ["manual", "parallel", "dlp", "hash", "merge", "manager", "report"],
    [
      [0, 1],
      [1, 2],
      [1, 3],
      [2, 4],
      [3, 4],
      [4, 5],
      [5, 6],
    ],
  ),
  example("文件清理與發布", [
    "manual",
    "trim",
    "dedup",
    "mask",
    "manager",
    "publish",
  ]),
  example("上傳後建立檢索索引", ["upload", "injection", "index"]),
  example("摘要引用核對", ["manual", "summary", "cite", "report"]),
  example("空白流程", ["manual", "report"]),
];
type Snapshot = { graph: Graph; version: number | null };
type History = Snapshot & {
  past: Snapshot[];
  future: Snapshot[];
  edit: (g: Graph, v?: number | null) => void;
  travel: (offset: number) => void;
};
export const createEditor = () =>
  create<History>((set) => ({
    graph: examples[0],
    version: null,
    past: [],
    future: [],
    edit: (graph, version) =>
      set((s) => ({
        graph,
        version: version === undefined ? s.version : version,
        past: [...s.past.slice(-49), { graph: s.graph, version: s.version }],
        future: [],
      })),
    travel: (offset) =>
      set((s) => {
        const [from, to] =
          offset < 0
            ? (["past", "future"] as const)
            : (["future", "past"] as const);
        if (!s[from].length) return s;
        return {
          ...s[from].at(-1)!,
          [from]: s[from].slice(0, -1),
          [to]: [...s[to], { graph: s.graph, version: s.version }],
        };
      }),
  }));
