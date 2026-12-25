import { useEffect, useId, useState } from "react";
import { request, type S } from "./api";

export interface Principal {
  kind: S<"PrincipalKind">;
  id: string;
  name: string;
}

/** Finds people and, unless peopleOnly, departments. Works with the arrow keys and Enter. */
export function PersonPicker({
  label,
  value,
  onChange,
  peopleOnly,
  placeholder = peopleOnly ? "輸入姓名或帳號" : "輸入姓名、帳號或部門",
  autoFocus,
}: {
  label: string;
  value: Principal | null;
  onChange: (value: Principal | null) => void;
  peopleOnly?: boolean;
  placeholder?: string;
  autoFocus?: boolean;
}) {
  const id = useId();
  const [typed, setTyped] = useState("");
  const [options, setOptions] = useState<(Principal & { note?: string })[]>([]);
  const [at, setAt] = useState(-1);
  const query = value ? "" : typed.trim();
  useEffect(() => {
    setAt(-1);
    setOptions([]); // Enter must not take somebody found by what was typed before.
    if (!query) return;
    let live = true;
    const timer = setTimeout(async () => {
      const found = await request<S<"DirectoryView">>("GET", `/api/directory?q=${encodeURIComponent(query)}`).catch(() => null);
      if (!live || !found) return;
      setOptions([
        ...(peopleOnly
          ? []
          : found.departments.flatMap((d) => [
              { kind: "Department" as const, id: d.id, name: `${d.name}（全部成員）` },
              { kind: "DepartmentManagers" as const, id: d.id, name: `${d.name}（主管）` },
            ])),
        ...found.people.map((p) => ({ kind: "Person" as const, id: p.id, name: p.name, note: p.departmentName ?? undefined })),
      ]);
    }, 200);
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [query, peopleOnly]);
  const pick = (option: Principal) => {
    onChange({ kind: option.kind, id: option.id, name: option.name });
    setOptions([]);
  };
  const open = options.length > 0;
  return (
    <div className="picker field">
      <label htmlFor={id}>{label}</label>
      <input
        id={id}
        role="combobox"
        autoComplete="off"
        aria-expanded={open}
        aria-controls={`${id}-list`}
        aria-activedescendant={at >= 0 ? `${id}-${at}` : undefined}
        placeholder={placeholder}
        autoFocus={autoFocus}
        value={value ? value.name : typed}
        onChange={(e) => {
          onChange(null);
          setTyped(e.target.value);
        }}
        onKeyDown={(e) => {
          if (!open) return;
          if (e.key === "ArrowDown" || e.key === "ArrowUp") {
            e.preventDefault();
            const step = e.key === "ArrowDown" ? 1 : -1;
            setAt((at + step + options.length) % options.length);
          } else if (e.key === "Enter") {
            e.preventDefault();
            pick(options[Math.max(at, 0)]!);
          } else if (e.key === "Escape") {
            e.preventDefault();
            setOptions([]);
          }
        }}
        onBlur={() => setOptions([])}
      />
      <ul id={`${id}-list`} role="listbox" aria-label="搜尋結果" hidden={!open}>
        {options.map((o, i) => (
          <li
            key={o.kind + o.id}
            id={`${id}-${i}`}
            role="option"
            aria-label={o.name}
            aria-selected={i === at}
            // Before blur, which would close the list.
            onMouseDown={(e) => {
              e.preventDefault();
              pick(o);
            }}
          >
            {o.name}
            {o.note && <small>{o.note}</small>}
          </li>
        ))}
      </ul>
    </div>
  );
}
