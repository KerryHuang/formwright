<script setup lang="ts">
import { onMounted, ref, watch } from "vue";
import { api, ApiError, type Probe, type ProbeDetail } from "../api";
import { since, STATE_TEXT, toNumber, when } from "../text";

const props = defineProps<{ selected: string | null }>();
const emit = defineEmits<{ select: [id: string | null] }>();

const list = ref<Probe[] | null>(null);
const detail = ref<ProbeDetail | null>(null);
const message = ref("");
const form = ref({ id: "", name: "", url: "", interval: "", instanceId: "" });
const showForm = ref(false);

function errText(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.code === "invalidInput" && e.detail.field === "instanceId") return "找不到這個雲端實例代碼";
    if (e.code === "invalidInput") return `欄位不合格：${String(e.detail.field ?? "")}`;
    if (e.code === "duplicate") return "代碼已存在";
    return `失敗（${e.code}）`;
  }
  return "連線失敗";
}

async function load(): Promise<void> {
  try {
    list.value = await api<Probe[]>("GET", "/api/probes");
  } catch (e) {
    message.value = errText(e);
  }
}

async function loadDetail(id: string | null): Promise<void> {
  detail.value = null;
  if (!id) return;
  try {
    detail.value = await api<ProbeDetail>("GET", `/api/probes/${id}`);
  } catch (e) {
    message.value = errText(e);
  }
}

async function create(): Promise<void> {
  message.value = "";
  try {
    await api("POST", "/api/probes", {
      id: form.value.id.trim(),
      name: form.value.name,
      url: form.value.url.trim(),
      intervalMinutes: form.value.interval.trim() === "" ? null : toNumber(form.value.interval),
      instanceId: form.value.instanceId.trim() === "" ? null : form.value.instanceId.trim(),
    });
    form.value = { id: "", name: "", url: "", interval: "", instanceId: "" };
    showForm.value = false;
    await load();
  } catch (e) {
    message.value = errText(e);
  }
}

async function patch(p: Probe, body: Record<string, unknown>): Promise<void> {
  message.value = "";
  try {
    await api("PATCH", `/api/probes/${p.id}`, body);
    await load();
    if (props.selected === p.id) await loadDetail(p.id);
  } catch (e) {
    message.value = errText(e);
  }
}

async function changeInterval(p: Probe): Promise<void> {
  const v = prompt("探測間隔（分鐘，留空＝沿用出廠設定）", p.intervalMinutes == null ? "" : String(p.intervalMinutes));
  if (v === null) return;
  await patch(p, { intervalMinutes: v.trim() === "" ? null : toNumber(v) });
}

async function changeInstance(p: Probe): Promise<void> {
  const v = prompt("關聯的雲端實例代碼（留空＝不關聯）。關聯後，實例整台掛掉時只推探測掛掉，不再多推「推送中斷」。", p.instanceId ?? "");
  if (v === null) return;
  await patch(p, { instanceId: v.trim() === "" ? null : v.trim() });
}

async function remove(p: Probe): Promise<void> {
  if (!confirm(`刪除探測目標「${p.name}」？樣本與每日彙總會一起刪掉。`)) return;
  try {
    await api("DELETE", `/api/probes/${p.id}`);
    if (props.selected === p.id) emit("select", null);
    await load();
  } catch (e) {
    message.value = errText(e);
  }
}

const pct = (v: number | null | undefined) => (v == null ? "—" : `${(v * 100).toFixed(1)}%`);

onMounted(load);
watch(() => props.selected, loadDetail, { immediate: true });
</script>

<template>
  <div class="split" :class="{ open: !!selected }">
    <section class="list-pane">
      <div class="row-head">
        <h2>探測目標</h2>
        <button type="button" @click="showForm = !showForm">{{ showForm ? "取消" : "新增" }}</button>
      </div>
      <p v-if="message" class="error" role="alert">{{ message }}</p>
      <form v-if="showForm" class="card form" @submit.prevent="create">
        <label>代碼（小寫英數與連字號）<input v-model="form.id" required pattern="[a-z0-9][a-z0-9-]{0,39}" /></label>
        <label>名稱<input v-model="form.name" required maxlength="60" /></label>
        <label>網址（只收 https 公開網址，不收 localhost 與內網）<input v-model="form.url" required type="url" placeholder="https://…/api/health/ready" /></label>
        <label>間隔（分鐘，留空＝沿用出廠設定）<input v-model="form.interval" inputmode="numeric" /></label>
        <label>關聯的雲端實例代碼（選填）<input v-model="form.instanceId" pattern="[a-z0-9][a-z0-9-]{0,39}" /></label>
        <button type="submit">建立</button>
      </form>
      <p v-if="!list" class="muted">載入中…</p>
      <p v-else-if="list.length === 0" class="muted">還沒有探測目標。</p>
      <ul v-else class="probe-list">
        <li v-for="p in list" :key="p.id" class="card probe" :class="{ selected: selected === p.id }">
          <button type="button" class="link title" @click="emit('select', p.id)">{{ p.name }}</button>
          <span class="badge" :class="p.enabled ? p.state : 'off'">{{ p.enabled ? STATE_TEXT[p.state] : "停用" }}</span>
          <span class="url">{{ p.url }}</span>
          <dl class="facts">
            <div><dt>間隔</dt><dd>{{ p.effectiveIntervalMinutes }} 分{{ p.intervalMinutes == null ? "（出廠）" : "" }}</dd></div>
            <div><dt>持續</dt><dd>{{ since(p.stateSinceUtc) }}</dd></div>
            <div><dt>24 小時可用率</dt><dd>{{ pct(p.availability24h) }}</dd></div>
            <div><dt>最近延遲</dt><dd>{{ p.lastLatencyMs == null ? "—" : `${p.lastLatencyMs} ms` }}</dd></div>
          </dl>
          <div class="actions">
            <button type="button" class="ghost" @click="changeInterval(p)">改間隔</button>
            <button type="button" class="ghost" @click="changeInstance(p)">{{ p.instanceId ? `實例 ${p.instanceId}` : "關聯實例" }}</button>
            <button type="button" class="ghost" @click="patch(p, { enabled: !p.enabled })">{{ p.enabled ? "停用" : "啟用" }}</button>
            <button type="button" class="ghost danger" @click="remove(p)">刪除</button>
          </div>
        </li>
      </ul>
    </section>
    <section v-if="selected" class="detail-pane card">
      <div class="row-head">
        <h2>{{ detail?.target.name ?? selected }}</h2>
        <button type="button" class="ghost" @click="emit('select', null)">關閉</button>
      </div>
      <p v-if="!detail" class="muted">載入中…</p>
      <template v-else>
        <p class="muted">狀態：{{ STATE_TEXT[detail.target.state] }}（{{ when(detail.target.stateSinceUtc) }} 起）{{ detail.target.lastError ? `，錯誤 ${detail.target.lastError}` : "" }}</p>
        <h3>每日彙總（90 天）</h3>
        <div class="scroll-x">
          <table>
            <thead><tr><th>日期（UTC）</th><th>次數</th><th>失敗</th><th>中位延遲</th><th>最大延遲</th><th>掛掉分鐘</th></tr></thead>
            <tbody>
              <tr v-for="d in detail.daily" :key="d.day">
                <td>{{ d.day }}</td><td>{{ d.probes }}</td><td>{{ d.failures }}</td>
                <td>{{ d.medianLatencyMs }} ms</td><td>{{ d.maxLatencyMs }} ms</td><td>{{ d.downMinutes }}</td>
              </tr>
              <tr v-if="detail.daily.length === 0"><td colspan="6" class="muted">還沒有彙總</td></tr>
            </tbody>
          </table>
        </div>
        <h3>樣本（7 天）</h3>
        <div class="scroll-x samples">
          <table>
            <thead><tr><th>時間</th><th>結果</th><th>延遲</th></tr></thead>
            <tbody>
              <tr v-for="s in detail.samples" :key="s.sampledUtc">
                <td>{{ when(s.sampledUtc) }}</td>
                <td :class="{ bad: !s.ok }">{{ s.ok ? "成功" : s.error }}</td>
                <td>{{ s.latencyMs }} ms</td>
              </tr>
              <tr v-if="detail.samples.length === 0"><td colspan="3" class="muted">還沒有樣本</td></tr>
            </tbody>
          </table>
        </div>
      </template>
    </section>
  </div>
</template>
