import { describe, expect, it } from "vitest";
import { ApiError } from "./api";
import { performLogout } from "./logout";

describe("M3 登出：只有確認 session 已撤銷或已失效才切回登入頁", () => {
  it("204 → 完成", async () => {
    expect(await performLogout(async () => undefined)).toBe("done");
  });

  it("401（session 已失效或逾時）→ 完成", async () => {
    expect(await performLogout(async () => { throw new ApiError(401, "unauthorized", null, {}); })).toBe("done");
    expect(await performLogout(async () => { throw new ApiError(401, "sessionExpired", null, {}); })).toBe("done");
  });

  it("500、403、網路中斷 → 未完成（畫面不能顯示成已登出）", async () => {
    expect(await performLogout(async () => { throw new ApiError(500, "internal", null, {}); })).toBe("failed");
    expect(await performLogout(async () => { throw new ApiError(403, "csrf", null, {}); })).toBe("failed");
    expect(await performLogout(async () => { throw new TypeError("Failed to fetch"); })).toBe("failed");
  });
});
