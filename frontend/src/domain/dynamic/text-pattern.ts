/**
 * 文字欄位格式樣式的即時提示（s3c K-10）：樣式來自欄位設定（API），整個值都要符合，同後端 TextPattern。
 * 後端是 .NET 規則運算式（NonBacktracking）、一定再驗；瀏覽器是回溯式引擎，病態樣式遇長字串會卡住，
 * 所以只在算得出工作量上界、且上界夠小時才即時比對。編譯不了或判斷不到就回 null（不先擋，照常送出由後端回錯）。
 */
const compiled = new Map<string, RegExp | null>();

/** 即時比對的工作量上限（回溯路徑數上界 × 每條路徑步數）。瀏覽器卡頓的技術限制，不是業務政策。 */
const MAX_WORK = 1e7;

function compile(pattern: string): RegExp | null {
  if (!compiled.has(pattern)) {
    let re: RegExp | null = null;
    try {
      new RegExp(pattern, 'u');   // 先單獨編譯：不平衡的括號包進 ^(?:…)$ 會變成另一個樣式
      re = new RegExp(`^(?:${pattern})$`, 'u');
    } catch {
      re = null;
    }
    compiled.set(pattern, re);
  }
  return compiled.get(pattern)!;
}

/** 重複 lo～hi 次、每次有 cost 條路徑的上界；n 是輸入字數（能吃字的重複不會超過 n＋1 次，但至少要跑滿 lo 次）。 */
function repeat(cost: number, lo: number, hi: number, n: number): number {
  const max = Math.min(hi, Math.max(lo, n + 1));
  return (max - lo + 1) * Math.max(cost, 1) ** max;
}

/**
 * 回溯比對的路徑數上界：每個量詞是一組次數選擇、每個交替是一組分支選擇，路徑數不超過各選擇數的乘積（交替取和）。
 * 反向參照、環視、不認得的 (? 寫法回 null（不估）。樣式已確定能在 'u' 模式編譯，這裡只走結構、不再驗語法。
 */
function pathBound(pattern: string, n: number): number | null {
  type Frame = { sum: number; cur: number; last: number };
  const stack: Frame[] = [{ sum: 0, cur: 1, last: 1 }];
  const top = () => stack[stack.length - 1]!;
  const item = (cost: number) => {
    const f = top();
    f.cur *= f.last;
    f.last = cost;
  };
  for (let i = 0; i < pattern.length; i++) {
    const c = pattern[i]!;
    if (c === '\\') {
      const d = pattern[i + 1] ?? '';
      if (/[1-9k]/.test(d)) return null;   // 反向參照
      i += /[pPu]/.test(d) && pattern[i + 2] === '{' ? pattern.indexOf('}', i) - i : 1;
      item(1);
    } else if (c === '[') {
      for (i++; i < pattern.length && pattern[i] !== ']'; i++) if (pattern[i] === '\\') i++;
      item(1);
    } else if (c === '(') {
      if (pattern[i + 1] === '?') {
        if (pattern[i + 2] === ':') i += 2;
        else if (pattern[i + 2] === '<' && !/[=!]/.test(pattern[i + 3] ?? '')) i = pattern.indexOf('>', i);
        else return null;   // 環視或其他寫法
      }
      stack.push({ sum: 0, cur: 1, last: 1 });
    } else if (c === '|') {
      const f = top();
      f.sum += f.cur * f.last;
      f.cur = 1;
      f.last = 1;
    } else if (c === ')') {
      const f = stack.pop()!;
      item(f.sum + f.cur * f.last);
    } else if (c === '*' || c === '+' || c === '?' || c === '{') {
      const m = c === '{' ? /^\{(\d+)(,(\d*))?\}/.exec(pattern.slice(i)) : null;
      const [lo, hi] = m ? [Number(m[1]), m[2] === undefined ? Number(m[1]) : m[3] ? Number(m[3]) : Infinity]
        : c === '*' ? [0, Infinity] : c === '+' ? [1, Infinity] : [0, 1];
      if (m) i += m[0].length - 1;
      if (pattern[i + 1] === '?') i++;   // 非貪婪
      const f = top();
      f.last = repeat(f.last, lo, hi, n);
    } else {
      item(1);
    }
  }
  const root = top();
  return root.sum + root.cur * root.last;
}

/** true 符合、false 不符合、null 判斷不到（樣式在瀏覽器編譯不了，或比對可能太久）。值先去頭尾空白，同後端存檔。 */
export function matchesPattern(pattern: string, value: string): boolean | null {
  const re = compile(pattern);
  if (!re) return null;
  const v = value.trim();
  const paths = pathBound(pattern, v.length);
  if (paths === null || paths * (v.length + pattern.length + 1) > MAX_WORK) return null;
  return re.test(v);
}

/** 要不要先擋：有樣式、值改過（和存檔前的值不同，舊值豁免同後端）、而且確定不符合。 */
export function violatesPattern(pattern: string | undefined, value: unknown, previous: unknown): boolean {
  if (!pattern || typeof value !== 'string' || value.trim() === '') return false;
  if (typeof previous === 'string' && previous.trim() === value.trim()) return false;
  return matchesPattern(pattern, value) === false;
}
