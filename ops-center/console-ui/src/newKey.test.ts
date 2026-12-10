import { describe, expect, it } from "vitest";
import { keepShownKey, type ShownKey } from "./newKey";

const shown: ShownKey = { instanceId: "c-001", keyId: "c-001-aaaa0001", key: "secret-once" };

describe("o3c r3 走查：一次性新金鑰提示只在換實例、關閉或撤銷這把新金鑰時清掉", () => {
  it("撤銷舊金鑰、同一個實例重新讀取（改名、靜音）→ 留著", () => {
    expect(keepShownKey(shown, { revoked: "c-001-0ld00001" })).toBe(shown);
    expect(keepShownKey(shown, { selected: "c-001" })).toBe(shown);
  });

  it("撤銷的正是這把新金鑰 → 清掉", () => {
    expect(keepShownKey(shown, { revoked: "c-001-aaaa0001" })).toBeNull();
  });

  it("換到別的實例或關閉詳細 → 清掉", () => {
    expect(keepShownKey(shown, { selected: "c-002" })).toBeNull();
    expect(keepShownKey(shown, { selected: null })).toBeNull();
  });

  it("本來就沒有 → 維持沒有", () => {
    expect(keepShownKey(null, { selected: "c-001" })).toBeNull();
    expect(keepShownKey(null, { revoked: "c-001-aaaa0001" })).toBeNull();
  });
});
