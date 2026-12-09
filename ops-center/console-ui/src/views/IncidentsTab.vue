<script setup lang="ts">
import { computed, onMounted, ref, watch } from "vue";
import { api, ApiError, type Incident, type IncidentDetail, type Instance } from "../api";
import { INCIDENT_STATUS_TEXT, RESOLVED_REASON_TEXT, SEVERITY_ICON, TRANSITION_TEXT, when } from "../text";

/** selected 是「實例代碼/指紋」；instance 是從實例分頁帶過來的篩選。 */
const props = defineProps<{ selected: string | null; instance: string | null }>();
const emit = defineEmits<{ select: [key: string | null] }>();

const instances = ref<Instance[]>([]);
const filter = ref({ instance: props.instance ?? "", category: "", severity: "", status: "unresolved" });
const list = ref<{ items: Incident[]; truncated: boolean } | null>(null);
const detail = ref<IncidentDetail | null>(null);
const message = ref("");

function errText(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.code === "notAckable") return "這件事件已結案或已確認";
    return `失敗（${e.code}）`;
  }
  return "連線失敗";
}

const query = computed(() => {
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(filter.value)) if (v) q.set(k, v);
  return q.toString();
});

async function load(): Promise<void> {
  message.value = "";
  list.value = null;
  try {
    list.value = await api<{ items: Incident[]; truncated: boolean }>("GET", `/api/incidents?${query.value}`);
  } catch (e) {
    message.value = errText(e);
  }
}

async function loadDetail(key: string | null): Promise<void> {
  detail.value = null;
  if (!key) return;
  try {
    detail.value = await api<IncidentDetail>("GET", `/api/incidents/${key}`);
  } catch (e) {
    message.value = errText(e);
  }
}

async function ack(i: Incident): Promise<void> {
  message.value = "";
  try {
    await api("POST", `/api/incidents/${i.instanceId}/${i.fingerprint}/ack`);
    await loadDetail(`${i.instanceId}/${i.fingerprint}`);
    await load();
  } catch (e) {
    message.value = errText(e);
  }
}

onMounted(async () => {
  try {
    instances.value = await api<Instance[]>("GET", "/api/instances");
  } catch (e) {
    message.value = errText(e);
  }
});
watch(query, load, { immediate: true });
watch(() => props.instance, (v) => { filter.value.instance = v ?? ""; });
watch(() => props.selected, loadDetail, { immediate: true });
</script>

<template>
  <div class="split" :class="{ open: !!selected }">
    <section class="list-pane">
      <h2>雲端事件</h2>
      <div class="filters">
        <label>實例
          <select v-model="filter.instance">
            <option value="">全部</option>
            <option v-for="i in instances" :key="i.id" :value="i.id">{{ i.name }}</option>
          </select>
        </label>
        <label>類別
          <select v-model="filter.category">
            <option value="">全部</option>
            <option value="defect">產品缺陷</option>
            <option value="infra">基礎設施</option>
            <option value="security">安全</option>
            <option value="config">客戶設定</option>
          </select>
        </label>
        <label>嚴重度
          <select v-model="filter.severity">
            <option value="">全部</option>
            <option value="critical">嚴重</option>
            <option value="warning">警告</option>
            <option value="info">資訊</option>
          </select>
        </label>
        <label>狀態
          <select v-model="filter.status">
            <option value="unresolved">未結</option>
            <option value="open">未處理</option>
            <option value="acknowledged">客戶已確認</option>
            <option value="resolved">已結案</option>
            <option value="all">全部</option>
          </select>
        </label>
      </div>
      <p v-if="message" class="error" role="alert">{{ message }}</p>
      <p v-if="!list" class="muted">載入中…</p>
      <p v-else-if="list.items.length === 0" class="muted">沒有符合的事件。</p>
      <template v-else>
        <p v-if="list.truncated" class="notice">只列出前 200 件，請加篩選條件。</p>
        <ul class="probe-list">
          <li
            v-for="i in list.items"
            :key="`${i.instanceId}/${i.fingerprint}`"
            class="card probe"
            :class="{ selected: selected === `${i.instanceId}/${i.fingerprint}` }"
          >
            <button type="button" class="link title wrap" @click="emit('select', `${i.instanceId}/${i.fingerprint}`)">
              {{ SEVERITY_ICON[i.severity] }} {{ i.title }}
            </button>
            <span class="badge" :class="i.status === 'resolved' ? 'off' : i.severity === 'critical' ? 'down' : 'unknown'">
              {{ INCIDENT_STATUS_TEXT[i.status] }}
            </span>
            <span class="url">{{ i.instanceName }}　{{ i.categoryText }}・{{ i.severityText }}{{ i.raised ? "（回歸提高一級）" : "" }}{{ i.vendorAckUtc ? "　✔ 已確認" : "" }}</span>
            <dl class="facts">
              <div><dt>次數</dt><dd>{{ i.count }}</dd></div>
              <div><dt>最近發生</dt><dd>{{ when(i.lastSeenUtc) }}</dd></div>
              <div><dt>版本</dt><dd class="wrap">{{ i.lastVersion }}</dd></div>
              <div class="minor"><dt>首次</dt><dd>{{ when(i.firstSeenUtc) }}</dd></div>
            </dl>
          </li>
        </ul>
      </template>
    </section>
    <section v-if="selected" class="detail-pane card">
      <div class="row-head">
        <h2 class="wrap">{{ detail ? `${SEVERITY_ICON[detail.incident.severity]} ${detail.incident.title}` : "事件" }}</h2>
        <button type="button" class="ghost" @click="emit('select', null)">關閉</button>
      </div>
      <p v-if="!detail" class="muted">載入中…</p>
      <template v-else>
        <dl class="facts">
          <div><dt>實例</dt><dd class="wrap">{{ detail.incident.instanceName }}</dd></div>
          <div><dt>類別</dt><dd>{{ detail.incident.categoryText }}</dd></div>
          <div><dt>嚴重度</dt><dd>{{ detail.incident.severityText }}{{ detail.incident.raised ? "（客戶端回報較低，回歸提高一級）" : "" }}</dd></div>
          <div><dt>狀態</dt><dd>{{ INCIDENT_STATUS_TEXT[detail.incident.status] }}</dd></div>
          <div><dt>次數</dt><dd>{{ detail.incident.count }}</dd></div>
          <div><dt>重開次數</dt><dd>{{ detail.incident.reopenCount }}</dd></div>
          <div><dt>首次</dt><dd>{{ when(detail.incident.firstSeenUtc) }}（{{ detail.incident.firstVersion }}）</dd></div>
          <div><dt>最近</dt><dd>{{ when(detail.incident.lastSeenUtc) }}（{{ detail.incident.lastVersion }}）</dd></div>
        </dl>
        <p class="muted wrap">代碼 <code>{{ detail.incident.code }}</code>　指紋 <code>{{ detail.incident.fingerprint }}</code></p>
        <p v-if="detail.incident.route" class="muted wrap">路由 <code>{{ detail.incident.route }}</code></p>
        <p v-if="detail.incident.moduleKey" class="muted wrap">模組 <code>{{ detail.incident.moduleKey }}</code></p>
        <p v-if="detail.incident.lastRequestId" class="muted wrap">最近請求 <code>{{ detail.incident.lastRequestId }}</code></p>
        <p v-if="detail.incident.resolvedUtc" class="muted">
          {{ when(detail.incident.resolvedUtc) }} 結案：{{ RESOLVED_REASON_TEXT[detail.incident.resolvedReason ?? ""] ?? detail.incident.resolvedReason }}
        </p>
        <div class="actions">
          <button
            v-if="detail.incident.status !== 'resolved' && !detail.incident.vendorAckUtc"
            type="button"
            @click="ack(detail.incident)"
          >確認（停止重複提醒）</button>
          <span v-else-if="detail.incident.vendorAckUtc" class="muted">{{ when(detail.incident.vendorAckUtc) }} 已確認，不再重複提醒</span>
        </div>
        <p class="muted">「確認」只停止維運中心的重複提醒，不會改客戶系統裡的狀態。</p>
        <h3>歷程</h3>
        <div class="scroll-x">
          <table>
            <thead><tr><th>時間</th><th>變化</th><th>嚴重度</th><th>說明</th></tr></thead>
            <tbody>
              <tr v-for="(h, n) in detail.history" :key="n">
                <td>{{ when(h.createdUtc) }}</td>
                <td>{{ TRANSITION_TEXT[h.transition] ?? h.transition }}</td>
                <td>{{ SEVERITY_ICON[h.severity] }}</td>
                <td>{{ h.detail === "raised" ? "提高一級" : RESOLVED_REASON_TEXT[h.detail ?? ""] ?? h.detail ?? "" }}</td>
              </tr>
              <tr v-if="detail.history.length === 0"><td colspan="4" class="muted">沒有歷程</td></tr>
            </tbody>
          </table>
        </div>
      </template>
    </section>
  </div>
</template>
