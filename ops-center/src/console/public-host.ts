// 探測網址只收公開主機（設計 §6.1、§14）：拒收 localhost、loopback、私有網段、link-local、CGNAT、多播與保留位址。
// 屬安全檢查，可寫死（AGENTS.md 鐵則 2 的例外清單）。只看網址字面值：網域名稱解析到內網的情況在 Workers 擋不到（§14 已知限制）。
// 傳入 WHATWG URL 的 hostname：IPv4 已正規化成四段十進位（2130706433、0x7f.1 都會變成 127.0.0.1），IPv6 帶中括號且已壓縮成十六進位。

/** [起始位址的四段, 前綴長度]：IPv4 不可探測的網段（以數字陣列表示，repo 不寫內網位址字面值）。 */
const V4_BLOCKED: readonly [readonly [number, number, number, number], number][] = [
  [[0, 0, 0, 0], 8], // 「這個網路」
  [[10, 0, 0, 0], 8], // 私有
  [[100, 64, 0, 0], 10], // CGNAT 共用位址
  [[127, 0, 0, 0], 8], // loopback
  [[169, 254, 0, 0], 16], // link-local（含雲端 metadata 位址）
  [[172, 16, 0, 0], 12], // 私有
  [[192, 0, 0, 0], 24], // IETF 協定保留
  [[192, 168, 0, 0], 16], // 私有
  [[198, 18, 0, 0], 15], // 效能測試保留
  [[224, 0, 0, 0], 4], // 多播
  [[240, 0, 0, 0], 4], // 保留與廣播
];

const toInt = (p: readonly number[]): number => ((p[0]! << 24) >>> 0) + (p[1]! << 16) + (p[2]! << 8) + p[3]!;

function v4ToInt(host: string): number | null {
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(host);
  if (!m) return null;
  const parts = m.slice(1).map(Number);
  if (parts.some((p) => p > 255)) return null;
  return toInt(parts);
}

function v4Blocked(n: number): boolean {
  return V4_BLOCKED.some(([base, bits]) => {
    const mask = (~0 << (32 - bits)) >>> 0;
    return ((n & mask) >>> 0) === ((toInt(base) & mask) >>> 0);
  });
}

/** 把 IPv6 字面值（不含中括號）展開成 8 個 16 位元整數；格式不對回 null。 */
function v6Groups(host: string): number[] | null {
  const halves = host.split("::");
  if (halves.length > 2) return null;
  const parse = (s: string) => (s === "" ? [] : s.split(":").map((g) => (/^[0-9a-f]{1,4}$/i.test(g) ? parseInt(g, 16) : NaN)));
  const head = parse(halves[0]!);
  const tail = halves.length === 2 ? parse(halves[1]!) : [];
  const fill = 8 - head.length - tail.length;
  if ((halves.length === 1 && fill !== 0) || fill < 0) return null;
  const groups = [...head, ...Array(fill).fill(0), ...tail];
  return groups.some(Number.isNaN) ? null : groups;
}

function v6Blocked(g: number[]): boolean {
  const [a] = g;
  if (g.every((x) => x === 0)) return true; // ::（未指定）
  if (g.slice(0, 7).every((x) => x === 0) && g[7] === 1) return true; // ::1
  if ((a! & 0xffc0) === 0xfe80) return true; // fe80::/10 link-local
  if ((a! & 0xfe00) === 0xfc00) return true; // fc00::/7 unique local
  if ((a! & 0xff00) === 0xff00) return true; // ff00::/8 多播
  // 內嵌 IPv4：::ffff:a.b.c.d（mapped）、::a.b.c.d（相容，已棄用）、64:ff9b::a.b.c.d（NAT64）
  const mapped = g.slice(0, 5).every((x) => x === 0) && (g[5] === 0xffff || g[5] === 0);
  const nat64 = a === 0x64 && g[1] === 0xff9b && g.slice(2, 6).every((x) => x === 0);
  if (mapped || nat64) return v4Blocked(((g[6]! << 16) >>> 0) + g[7]!);
  return false;
}

/** hostname 是公開主機才回 true。 */
export function isPublicHost(hostname: string): boolean {
  const host = hostname.toLowerCase().replace(/\.$/, "");
  if (host === "" || host === "localhost" || host.endsWith(".localhost")) return false;
  if (host.startsWith("[") && host.endsWith("]")) {
    const g = v6Groups(host.slice(1, -1));
    return g !== null && !v6Blocked(g);
  }
  const v4 = v4ToInt(host);
  if (v4 !== null) return !v4Blocked(v4);
  return true;
}
