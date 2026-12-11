/**
 * 文字欄位格式樣式的即時提示（s3c K-10）：樣式來自欄位設定（API），整個值都要符合，同後端 TextPattern。
 * 後端是 .NET 規則運算式、一定再驗；瀏覽器編譯不了的樣式回 null（判斷不到就不先擋，照常送出由後端回錯）。
 */
const compiled = new Map<string, RegExp | null>();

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

/** true 符合、false 不符合、null 判斷不到（樣式在瀏覽器編譯不了）。值先去頭尾空白，同後端存檔。 */
export function matchesPattern(pattern: string, value: string): boolean | null {
  const re = compile(pattern);
  return re ? re.test(value.trim()) : null;
}

/** 要不要先擋：有樣式、值改過（和存檔前的值不同，舊值豁免同後端）、而且確定不符合。 */
export function violatesPattern(pattern: string | undefined, value: unknown, previous: unknown): boolean {
  if (!pattern || typeof value !== 'string' || value.trim() === '') return false;
  if (typeof previous === 'string' && previous.trim() === value.trim()) return false;
  return matchesPattern(pattern, value) === false;
}
