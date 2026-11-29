import { fillPatch } from './fill';
import type { SchemaField } from './types';

// 上層過濾（config.parentFilter）的表單互動：哪些下層要清空。挑選框的候選與存檔檢查由後端負責。
const isEmpty = (v: unknown) => v === null || v === undefined || v === '';

export type Cleared = {
  /** Field key -> new value: the cleared children plus whatever their fill empties. */
  patch: Record<string, unknown>;
  cleared: SchemaField[];
};

/**
 * Children to clear after `changed` fields of one record (the header, or one detail row) took new values, following the chain.
 * A child that changed in the same step (written by the same fill) is kept. `headerChanged` is for detail rows:
 * header fields that changed, which empty the row's `scope: header` children.
 */
export function clearChildren(
  fields: SchemaField[], values: Record<string, unknown>, changed: Iterable<string>, canClear: (f: SchemaField) => boolean,
  options: { headerChanged?: Set<string>; baseline?: Record<string, unknown> } = {},
): Cleared {
  const next = { ...values };
  const patch: Record<string, unknown> = {};
  const cleared: SchemaField[] = [];
  const done = new Set(changed);
  const queue = [...done];
  const clear = (f: SchemaField) => {
    if (done.has(f.key) || isEmpty(next[f.key]) || !canClear(f)) return;
    done.add(f.key);
    queue.push(f.key);
    cleared.push(f);
    const filled = f.config.fill ? fillPatch(f.config.fill, undefined, next, options.baseline) : {};
    Object.assign(patch, filled, { [f.key]: null });
    Object.assign(next, patch);
  };
  for (const f of fields) {
    const p = f.reference?.parent;
    if (p?.scope === 'header' && options.headerChanged?.has(p.field)) clear(f);
  }
  // the queue grows while it is walked: a cleared child may be the parent of another
  for (const key of queue) {
    for (const f of fields) {
      const p = f.reference?.parent;
      if (p && p.scope !== 'header' && p.field === key) clear(f);
    }
  }
  return { patch, cleared };
}
