// D1 的薄包裝：所有讀寫經過這裡，寫入列數（meta.changes）可以被觀察（驗收 O3-AC04 以此計算寫入量）。

export type Param = string | number | null;

export interface Stmt {
  sql: string;
  params: Param[];
}

export class Db {
  constructor(
    private readonly d1: D1Database,
    private readonly onWrite?: (changes: number, sql: string) => void,
  ) {}

  stmt(sql: string, ...params: Param[]): Stmt {
    return { sql, params };
  }

  async all<T>(sql: string, ...params: Param[]): Promise<T[]> {
    const r = await this.bind({ sql, params }).all<T>();
    this.count(r.meta, sql);
    return r.results;
  }

  async first<T>(sql: string, ...params: Param[]): Promise<T | null> {
    const rows = await this.all<T>(sql, ...params);
    return rows[0] ?? null;
  }

  /** 執行一個寫入陳述式，回傳影響列數。 */
  async run(sql: string, ...params: Param[]): Promise<number> {
    const r = await this.bind({ sql, params }).run();
    this.count(r.meta, sql);
    return r.meta.changes ?? 0;
  }

  /** D1 的 batch 是一個交易；回傳每個陳述式的影響列數。 */
  async batch(stmts: Stmt[]): Promise<number[]> {
    if (stmts.length === 0) return [];
    const results = await this.d1.batch(stmts.map((s) => this.bind(s)));
    return results.map((r, i) => {
      this.count(r.meta, stmts[i]!.sql);
      return r.meta.changes ?? 0;
    });
  }

  private bind(s: Stmt): D1PreparedStatement {
    const p = this.d1.prepare(s.sql);
    return s.params.length ? p.bind(...s.params) : p;
  }

  private count(meta: { changes?: number } | undefined, sql: string): void {
    const n = meta?.changes ?? 0;
    if (n > 0 && this.onWrite && /^\s*(insert|update|delete|replace)/i.test(sql)) this.onWrite(n, sql);
  }
}
