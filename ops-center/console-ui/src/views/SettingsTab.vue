<script setup lang="ts">
import { onMounted, ref } from "vue";
import { api, ApiError, type SessionItem, type SettingItem } from "../api";
import { performLogout } from "../logout";
import { toNumber, when } from "../text";

const emit = defineEmits<{ "logged-out": [] }>();
const items = ref<SettingItem[] | null>(null);
const drafts = ref<Record<string, string | Record<string, boolean>>>({});
const sessions = ref<SessionItem[]>([]);
const message = ref("");
const testResult = ref<Record<string, string>>({});

function draftOf(s: SettingItem): string | Record<string, boolean> {
  if (s.type === "rules") return { ...((s.value ?? s.default) as Record<string, boolean>) };
  return s.value == null ? "" : String(s.value);
}

async function load(): Promise<void> {
  items.value = await api<SettingItem[]>("GET", "/api/settings");
  drafts.value = Object.fromEntries(items.value.map((s) => [s.key, draftOf(s)]));
  sessions.value = await api<SessionItem[]>("GET", "/api/sessions");
}

async function save(s: SettingItem): Promise<void> {
  message.value = "";
  const d = drafts.value[s.key];
  const value = s.type === "rules" ? d : d === "" ? null : toNumber(d as string);
  try {
    await api("PUT", `/api/settings/${s.key}`, { value });
    message.value = `已儲存：${s.label}`;
    await load();
  } catch (e) {
    message.value = e instanceof ApiError ? `儲存失敗：${String(e.detail.message ?? e.code)}` : "儲存失敗";
  }
}

async function reset(s: SettingItem): Promise<void> {
  await api("PUT", `/api/settings/${s.key}`, { value: null });
  message.value = `已回到出廠值：${s.label}`;
  await load();
}

async function test(channel: "telegram" | "email"): Promise<void> {
  testResult.value[channel] = "送出中…";
  try {
    const r = await api<{ state: string; error: string | null }>("POST", "/api/notify-test", { channel });
    testResult.value[channel] = r.state === "sent" ? "已送出" : `沒送出（${r.error ?? r.state}），會依重試規則再送`;
  } catch (e) {
    testResult.value[channel] = e instanceof ApiError ? `失敗（${e.code}）` : "失敗";
  }
}

async function logoutAll(): Promise<void> {
  if (!confirm("登出全部 session（包含目前這個）？")) return;
  message.value = "";
  const result = await performLogout(() => api("POST", "/api/logout-all", {}, { quiet401: true }));
  if (result === "done") emit("logged-out");
  else message.value = "全部登出未完成：伺服器沒有確認撤銷，各 session 仍有效。請再按一次「全部登出」。";
}

onMounted(load);
</script>

<template>
  <p v-if="message" class="notice" role="status">{{ message }}</p>
  <div class="cards">
    <section class="card">
      <h3>推播測試</h3>
      <div class="actions">
        <button type="button" @click="test('telegram')">測試 Telegram</button>
        <button type="button" @click="test('email')">測試 Email</button>
      </div>
      <p v-for="(v, k) in testResult" :key="k" class="muted">{{ k === "telegram" ? "Telegram" : "Email" }}：{{ v }}</p>
    </section>
    <section class="card">
      <div class="row-head">
        <h3>登入中的 session</h3>
        <button type="button" class="ghost danger" @click="logoutAll">全部登出</button>
      </div>
      <ul class="plain">
        <li v-for="s in sessions" :key="s.ref">
          <code>{{ s.ref }}</code>{{ s.current ? "（目前這個）" : "" }}
          <span class="muted">建立 {{ when(s.createdUtc) }}、最後使用 {{ when(s.lastSeenUtc) }}</span>
        </li>
      </ul>
    </section>
  </div>
  <h2>廠商設定</h2>
  <p class="muted">留空＝出廠值。範圍外的值會被拒收。</p>
  <p v-if="!items" class="muted">載入中…</p>
  <ul v-else class="settings">
    <li v-for="s in items" :key="s.key" class="card setting">
      <div class="setting-head">
        <strong>{{ s.label }}</strong>
        <code class="muted">{{ s.key }}</code>
      </div>
      <template v-if="s.type === 'rules'">
        <template v-for="(label, rule) in s.ruleLabels ?? {}" :key="rule">
          <label class="check">
            <input v-model="(drafts[s.key] as Record<string, boolean>)[rule]" type="checkbox" />{{ label }}
          </label>
          <p v-if="rule === 'heartbeat'" class="muted rule-note">
            每日心跳是看門狗的第二道確認：哪天早上沒收到就表示維運中心出事了。關掉後只剩 GitHub 看門狗一道。
          </p>
        </template>
      </template>
      <label v-else class="inline">
        <input
          v-model="drafts[s.key] as string"
          inputmode="numeric"
          :placeholder="`出廠 ${s.default}`"
          :aria-label="s.label"
        />
        <span class="muted">{{ s.unit }}（{{ s.min }}–{{ s.max }}）</span>
      </label>
      <div class="actions">
        <button type="button" @click="save(s)">儲存</button>
        <button v-if="s.value !== null" type="button" class="ghost" @click="reset(s)">回到出廠值</button>
      </div>
    </li>
  </ul>
</template>
