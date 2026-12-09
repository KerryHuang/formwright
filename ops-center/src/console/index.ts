// fw-ops-console（設計 §13.2）：控制台 API＋靜態資源。
// 靜態資源（登入頁與前端程式）不需登入；/api/* 除了登入端點一律要有效 session。
// CSRF（O3-T25）：非 GET／HEAD 的 /api/* 必須帶 X-FW-Console: 1，有 Origin 時必須等於自己的 origin；不回任何 CORS 標頭。

import { Db } from "../shared/db";
import { telegramConfigured } from "../shared/channels";
import { realRuntime } from "../shared/runtime";
import { anonDetail, createRelease, listAnon, listReleases, updateRelease } from "./anon";
import { createProbe, deleteProbe, listProbes, listSettings, notifyTest, overview, probeDetail, putSetting, updateProbe } from "./api";
import type { ConsoleCtx, ConsoleDeps, ConsoleEnv, SessionInfo } from "./context";
import { ackIncident, createInstance, createKey, incidentDetail, instanceDetail, listIncidents, listInstances, revokeKey, updateInstance } from "./cloud";
import { importSessionKey } from "./crypto";
import { error } from "./http";
import { listSessions, logout, logoutAll, requestCode, verifyCode } from "./login";
import { authenticate } from "./session";

export type { ConsoleEnv } from "./context";

function csrfOk(req: Request): boolean {
  if (req.method === "GET" || req.method === "HEAD") return true;
  if (req.headers.get("x-fw-console") !== "1") return false;
  const origin = req.headers.get("origin");
  return origin === null || origin === new URL(req.url).origin;
}

export async function handleConsole(req: Request, env: ConsoleEnv, deps: ConsoleDeps): Promise<Response> {
  const url = new URL(req.url);
  const path = url.pathname;
  if (!path.startsWith("/api/")) {
    // 靜態資源：不讀 D1、不看 cookie
    return env.ASSETS ? env.ASSETS.fetch(req) : error("notFound", 404);
  }

  // fail closed：TELEGRAM_* 或 CONSOLE_SESSION_KEY 不全時 key 為 null（§13.2.6）
  const key = telegramConfigured(env) ? await importSessionKey(env.CONSOLE_SESSION_KEY) : null;
  const c: ConsoleCtx = { ...deps, env, key };

  if (path === "/api/login/code" || path === "/api/login/verify") {
    if (req.method !== "POST") return csrfOk(req) ? error("methodNotAllowed", 405) : error("csrf", 403);
    if (!key) return error("loginNotConfigured", 503);
    if (!csrfOk(req)) return error("csrf", 403);
    return path === "/api/login/code" ? requestCode(c) : verifyCode(c, req);
  }

  if (!csrfOk(req)) return error("csrf", 403);
  try {
    const auth = await authenticate(c, req);
    if (auth instanceof Response) return auth;
    return await route(c, auth, req, path);
  } catch (e) {
    console.error("console api error", path, e instanceof Error ? e.message : String(e));
    return error("internal", 500);
  }
}

async function route(c: ConsoleCtx, s: SessionInfo, req: Request, path: string): Promise<Response> {
  const m = req.method;
  if (path === "/api/logout" && m === "POST") return logout(c, s);
  if (path === "/api/logout-all" && m === "POST") return logoutAll(c, s);
  if (path === "/api/sessions" && m === "GET") return listSessions(c, s);
  if (path === "/api/overview" && m === "GET") return overview(c);
  if (path === "/api/probes" && m === "GET") return listProbes(c);
  if (path === "/api/probes" && m === "POST") return createProbe(c, s, req);
  if (path === "/api/settings" && m === "GET") return listSettings(c);
  if (path === "/api/notify-test" && m === "POST") return notifyTest(c, s, req);
  if (path === "/api/anon" && m === "GET") return listAnon(c, new URL(req.url));
  if (path === "/api/releases" && m === "GET") return listReleases(c);
  if (path === "/api/releases" && m === "POST") return createRelease(c, s, req);
  const anon = /^\/api\/anon\/([0-9a-f]{16})$/.exec(path);
  if (anon && m === "GET") return anonDetail(c, anon[1]!);
  const release = /^\/api\/releases\/([0-9]+\.[0-9]+\.[0-9]+)$/.exec(path);
  if (release && m === "PATCH") return updateRelease(c, s, release[1]!, req);
  const probe = /^\/api\/probes\/([a-z0-9-]+)$/.exec(path);
  if (probe) {
    const id = probe[1]!;
    if (m === "GET") return probeDetail(c, id);
    if (m === "PATCH") return updateProbe(c, s, id, req);
    if (m === "DELETE") return deleteProbe(c, s, id);
  }
  if (path === "/api/instances" && m === "GET") return listInstances(c);
  if (path === "/api/instances" && m === "POST") return createInstance(c, s, req);
  if (path === "/api/incidents" && m === "GET") return listIncidents(c, new URL(req.url));
  const instance = /^\/api\/instances\/([a-z0-9-]+)$/.exec(path);
  if (instance && m === "GET") return instanceDetail(c, instance[1]!);
  if (instance && m === "PATCH") return updateInstance(c, s, instance[1]!, req);
  const keys = /^\/api\/instances\/([a-z0-9-]+)\/keys$/.exec(path);
  if (keys && m === "POST") return createKey(c, s, keys[1]!);
  const revoke = /^\/api\/instances\/([a-z0-9-]+)\/keys\/([a-z0-9-]+)\/revoke$/.exec(path);
  if (revoke && m === "POST") return revokeKey(c, s, revoke[1]!, revoke[2]!);
  const incident = /^\/api\/incidents\/([a-z0-9-]+)\/([0-9a-f]{16})$/.exec(path);
  if (incident && m === "GET") return incidentDetail(c, incident[1]!, incident[2]!);
  const ack = /^\/api\/incidents\/([a-z0-9-]+)\/([0-9a-f]{16})\/ack$/.exec(path);
  if (ack && m === "POST") return ackIncident(c, s, ack[1]!, ack[2]!);
  const setting = /^\/api\/settings\/([A-Za-z0-9.]+)$/.exec(path);
  if (setting && m === "PUT") return putSetting(c, s, setting[1]!, req);
  return error("notFound", 404);
}

export default {
  fetch(req: Request, env: ConsoleEnv, ctx: ExecutionContext): Promise<Response> {
    return handleConsole(req, env, { db: new Db(env.DB), anon: new Db(env.ANON), rt: realRuntime, waitUntil: (p) => ctx.waitUntil(p) });
  },
} satisfies ExportedHandler<ConsoleEnv>;
