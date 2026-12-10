/**
 * Field ids a formula references with `{id}`, skipping text literals (`"…"`, no escapes — an unclosed quote turns
 * the rest into text) the same way the backend's FormulaReferences does; braces never nest (`{a{b}` only counts `{b}`).
 */
export function formulaFieldIds(expr: string): number[] {
  const ids: number[] = [];
  let i = 0;
  while (i < expr.length) {
    const c = expr[i];
    if (c === '"') {
      const close = expr.indexOf('"', i + 1);
      if (close < 0) break;
      i = close + 1;
    } else if (c === '{') {
      let j = i + 1;
      while (j < expr.length && !'{}"'.includes(expr[j]!)) j++;
      if (expr[j] === '}') {
        const token = expr.slice(i + 1, j);
        if (/^\d+$/.test(token)) ids.push(Number(token));
        i = j + 1;
      } else i = j;
    } else i++;
  }
  return ids;
}
