import { useEffect, useState, useRef } from "react";
import {
  Background,
  Controls,
  Handle,
  MarkerType,
  MiniMap,
  Position,
  ReactFlow,
  useReactFlow,
  useNodesState,
  type Node,
  type NodeProps,
} from "@xyflow/react";
import {
  FileCheck2,
  GitBranch,
  GitMerge,
  ShieldCheck,
  Play,
  Settings2,
} from "lucide-react";
import {
  edgeId,
  defaults,
  layout,
  type Graph,
  type Step,
  type Trace,
  type Definition,
} from "./graph";

type Card = Node<{ def: Definition; step: Step; result?: Trace }>;
const icons: Record<string, typeof Play> = {
  source: Play,
  branch: GitBranch,
  control: GitMerge,
  gate: ShieldCheck,
  sink: FileCheck2,
};
function Block({ data, selected }: NodeProps<Card>) {
  const { def, step, result } = data;
  const Icon = icons[def.family] || Settings2;
  return (
    <div
      className={"block " + def.family + (selected ? " focus" : "")}
      data-status={result?.status}
    >
      {def.family !== "source" && (
        <Handle type="target" position={Position.Top} />
      )}
      <Icon size={18} />
      <div>
        <strong>{def.label}</strong>
        <small>
          {result
            ? result.status + " · " + (result.ms ?? 0) + " ms"
            : step.arg || def.category}
        </small>
      </div>
      <code>{step.id}</code>
      {def.family === "branch"
        ? ["yes", "no"].map((p, i) => (
            <Handle
              key={p}
              type="source"
              id={p}
              position={Position.Bottom}
              style={{ left: i ? "76%" : "24%" }}
            >
              <span>{i ? "否" : "是"}</span>
            </Handle>
          ))
        : def.family !== "sink" && (
            <Handle id="next" type="source" position={Position.Bottom} />
          )}
    </div>
  );
}
const nodeTypes = { block: Block };
type Props = {
  graph: Graph;
  edit: (g: Graph) => void;
  defs: Record<string, Definition>;
  select: (id: string) => void;
  selected: string;
  trace: Trace[];
  onFile: (id: number) => void;
};
export function Board({
  graph: g,
  edit,
  defs,
  select,
  selected,
  trace,
  onFile,
}: Props) {
  const { screenToFlowPosition, fitView } = useReactFlow();
  const [nodes, setNodes, onNodesChange] = useNodesState<Card>([]);
  const [query, search] = useState("");
  const [wire, pick] = useState("");
  const view = useRef<HTMLDivElement>(null);
  useEffect(() => {
    setNodes(
      g.nodes.map((n) => ({
        id: n.id,
        type: "block",
        selected: n.id === selected,
        position: { x: n.x, y: n.y },
        data: {
          def: defs[n.kind],
          step: n,
          result: trace.find((t) => t.id === n.id),
        },
      })),
    );
  }, [g, trace, selected, defs]);
  const fit = () =>
    setTimeout(() => fitView({ padding: 0.12, maxZoom: 1.15 }), 90);
  useEffect(() => {
    fit();
  }, [g.nodes.length, g.name]);
  const edges = g.edges.map((e) => {
    const color =
      wire === edgeId(e)
        ? "#7541dd"
        : e.port === "yes"
          ? "#018771"
          : e.port === "no"
            ? "#c57223"
            : "#7c95a7";
    return {
      ...e,
      id: edgeId(e),
      sourceHandle: e.port,
      markerEnd: { type: MarkerType.ArrowClosed, color },
      style: { stroke: color, strokeWidth: wire === edgeId(e) ? 3 : 1.8 },
      interactionWidth: 24,
    };
  });
  const groups = Array.from(
    new Set(Object.values(defs).map((d) => d.category)),
  );
  function add(kind: string, pos?: { x: number; y: number }, over?: string) {
    if (!Object.hasOwn(defs, kind)) return;
    const family = defs[kind].family;
    const old = g.nodes.find((n) => n.id === selected);
    const target =
      g.edges.find((e) => edgeId(e) === (over || wire)) ||
      (!pos &&
        g.edges.find(
          (e) =>
            e.source === selected ||
            (!selected &&
              defs[g.nodes.find((n) => n.id === e.target)!.kind].family ===
                "sink"),
        ));
    const auto =
      target &&
      ["process", "gate", "control"].includes(family) &&
      !["parallel", "merge", "join"].includes(kind);
    const base = view.current!.getBoundingClientRect();
    const location =
      pos ??
      screenToFlowPosition({
        x: base.left + base.width / 2 - 95,
        y: base.top + base.height / 2,
      });
    const n: Step = {
      kind,
      arg: defaults[kind] || "",
      value: "",
      id: "s" + Math.random().toString(36).slice(2, 7),
      ...location,
    };
    if (
      !pos &&
      old &&
      defs[old.kind].family === family &&
      ["source", "sink", "branch"].includes(family)
    ) {
      edit({
        ...g,
        nodes: g.nodes.map((t) =>
          t === old ? { ...old, kind, arg: n.arg, value: "" } : t,
        ),
      });
      return;
    }
    const next = {
      ...g,
      nodes: [...g.nodes, n],
      edges: auto
        ? g.edges.flatMap((e) =>
            e === target
              ? [
                  { ...e, target: n.id },
                  { source: n.id, target: e.target, port: "next" },
                ]
              : [e],
          )
        : g.edges,
    };
    edit(auto ? layout(next) : next);
    select(n.id);
    pick("");
  }
  return (
    <>
      <div className="shelf">
        <div className="cap">
          <b>模組庫</b>
          <span>{Object.keys(defs).length} 個模組</span>
        </div>
        <input
          aria-label="搜尋模組"
          placeholder="搜尋名稱或代碼"
          value={query}
          onChange={(e) => search(e.target.value)}
        />
        <p>拖到畫布自由連線，或點選連線後插入模組。</p>
        {groups.map((group, i) => {
          const list = Object.entries(defs).filter(
            ([k, d]) =>
              d.category === group &&
              (d.label + k).toLowerCase().includes(query.toLowerCase()),
          );
          return (
            list.length > 0 && (
              <details
                key={group + !!query}
                open={!!query || [0, 6, 8].includes(i)}
              >
                <summary>
                  {group}
                  <small>{list.length}</small>
                </summary>
                {list.map(([k, d]) => (
                  <button
                    key={k}
                    className={"tile " + d.family}
                    data-kind={k}
                    draggable
                    onDragStart={(e) =>
                      e.dataTransfer.setData("application/step", k)
                    }
                    onClick={() => add(k)}
                  >
                    {d.label}
                  </button>
                ))}
              </details>
            )
          );
        })}
      </div>
      <div
        className="board"
        ref={view}
        onDragOver={(e) => e.preventDefault()}
        onDrop={(e) => {
          e.preventDefault();
          const file = e.dataTransfer.getData("application/document");
          if (file) {
            onFile(Number(file));
            return;
          }
          const edge = document
            .elementsFromPoint(e.clientX, e.clientY)
            .map((el) => el.closest(".react-flow__edge"))
            .find(Boolean);
          const p = screenToFlowPosition({ x: e.clientX, y: e.clientY });
          add(
            e.dataTransfer.getData("application/step"),
            { x: p.x - 100, y: p.y - 30 },
            edge?.getAttribute("data-id") || undefined,
          );
        }}
      >
        <ReactFlow
          nodes={nodes}
          edges={edges}
          onNodesChange={onNodesChange}
          nodeTypes={nodeTypes}
          deleteKeyCode={null}
          minZoom={0.1}
          maxZoom={2}
          multiSelectionKeyCode={null}
          selectionOnDrag={false}
          onNodeDragStop={(_, n) =>
            edit({
              ...g,
              nodes: g.nodes.map((s) =>
                s.id === n.id ? { ...s, ...n.position } : s,
              ),
            })
          }
          onNodeClick={(_, n) => {
            select(n.id);
            pick("");
          }}
          onPaneClick={() => {
            select("");
            pick("");
          }}
          onEdgeClick={(_, e) => {
            pick(e.id);
            select("");
          }}
          onConnect={(e) => {
            if (
              e.source !== e.target &&
              !g.edges.some(
                (t) => t.source === e.source && t.target === e.target,
              )
            )
              edit({
                ...g,
                edges: [
                  ...g.edges,
                  {
                    source: e.source,
                    target: e.target,
                    port: e.sourceHandle || "next",
                  },
                ],
              });
          }}
        >
          <Background gap={19} color="#c3d1da" />
          <Controls showInteractive={false} />
          <MiniMap
            pannable
            zoomable
            nodeColor="#88abb2"
            style={{ height: 76, width: 116 }}
          />
        </ReactFlow>
        {wire && g.edges.some((e) => edgeId(e) === wire) && (
          <div className="float">
            <span>已選擇連線</span>
            <button
              onClick={() => {
                edit({
                  ...g,
                  edges: g.edges.filter((e) => edgeId(e) !== wire),
                });
                pick("");
              }}
            >
              移除連線
            </button>
          </div>
        )}
      </div>
    </>
  );
}
