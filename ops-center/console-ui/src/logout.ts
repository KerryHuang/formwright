// 登出結果判定（審查 M3）：只有 204（已撤銷）或 401（session 本來就失效）才算登出完成；
// 其他失敗（500、403、網路中斷）cookie 與 D1 session 可能都還有效，畫面不能切回登入頁。
import { ApiError } from "./api";

export type LogoutResult = "done" | "failed";

export async function performLogout(call: () => Promise<unknown>): Promise<LogoutResult> {
  try {
    await call();
    return "done";
  } catch (e) {
    return e instanceof ApiError && e.status === 401 ? "done" : "failed";
  }
}
