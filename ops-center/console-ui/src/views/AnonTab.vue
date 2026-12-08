<script setup lang="ts">
// 匿名回報（設計 §13.2 o3b）：跨安裝聚合的錯誤指紋。字串都來自公開端點（可能是攻擊者塞的），只以文字插值顯示（§14）。
import { onMounted, ref, watch } from "vue";
import { api, ApiError, type AnonDetail, type AnonItem } from "../api";
import { LABEL_TEXT, SOURCE_TEXT } from "../text";

const props = defineProps<{ selected: string | null }>();
const emit = defineEmits<{ select: [fp: string | null] }>();

const filter = ref({ label: "customer", source: "", version: "" });
const list = ref<AnonItem[] | null>(null);
const detail = ref<AnonDetail | null>(null);
const message = ref("");

const hour = (h: string) => h.slice(0, 13).replace("T", " ") + " 時（UTC）";

function errText(e: unknown): string {
  if (e instanceof ApiError) return e.code === "invalidInput" ? `篩選條件不合格：${String(e.detail.field ?? "")}` : `失敗（${e.code}）`;
  return "連線失敗";
}

async function load(): Promise<void> {
  message.value = "";
  list.value = null;
  const q = new URLSearchParams({ label: filter.value.label });
  if (filter.value.source) q.set("source", filter.value.source);
  if (filter.value.version.trim()) q.set("version", filter.value.version.trim());
  try {
    list.value = await api<AnonItem[]>("GET", `/api/anon?${q}`);
  } catch (e) {
    list.value = [];
    message.value = errText(e);
  }
}

async function loadDetail(fp: string | null): Promise<void> {
  detail.value = null;
  if (!fp) return;
  try {
    detail.value = await api<AnonDetail>("GET", `/api/anon/${fp}`);
  } catch (e) {
    message.value = errText(e);
  }
}

onMounted(load);
watch(() => props.selected, loadDetail, { immediate: true });
</script>

<template>
  <div class="split" :class="{ open: !!selected }">
    <section class="list-pane">
      <div class="row-head"><h2>匿名回報</h2></div>
      <form class="card filters" @submit.prevent="load">
        <label>標籤
          <select v-model="filter.label">
            <option v-for="(t, k) in LABEL_TEXT" :key="k" :value="k">{{ t }}</option>
          </select>
        </label>
        <label>來源
          <select v-model="filter.source">
            <option value="">全部</option>
            <option value="server">伺服器</option>
            <option value="client">前端</option>
          </select>
        </label>
        <label>版本<input v-model="filter.version" placeholder="例如 1.2.0" maxlength="50" /></label>
        <button type="submit">篩選</button>
      </form>
      <p v-if="message" class="error" role="alert">{{ message }}</p>
      <p v-if="!list" class="muted">載入中…</p>
      <p v-else-if="list.length === 0" class="muted">沒有符合的匿名回報。</p>
      <ul v-else class="probe-list">
        <li v-for="a in list" :key="a.fingerprint" class="card probe" :class="{ selected: selected === a.fingerprint }">
          <button type="button" class="link title wrap" @click="emit('select', a.fingerprint)">{{ a.exceptionType }}</button>
          <span class="badge">{{ SOURCE_TEXT[a.source] ?? a.source }}</span>
          <span class="url">{{ a.route ?? "（無路由）" }}</span>
          <dl class="facts">
            <div><dt>受影響安裝</dt><dd>{{ a.installs }} 套</dd></div>
            <div><dt>總次數</dt><dd>{{ a.totalCount.toLocaleString("zh-TW") }}</dd></div>
            <div class="minor"><dt>版本</dt><dd>{{ a.firstVersion }} → {{ a.lastVersion }}</dd></div>
            <div class="minor"><dt>首次</dt><dd>{{ hour(a.firstSeenHour) }}</dd></div>
            <div><dt>最近</dt><dd>{{ hour(a.lastSeenHour) }}</dd></div>
          </dl>
        </li>
      </ul>
    </section>
    <section v-if="selected" class="detail-pane card">
      <div class="row-head">
        <h2 class="wrap">{{ detail?.exceptionType ?? selected }}</h2>
        <button type="button" class="ghost" @click="emit('select', null)">關閉</button>
      </div>
      <p v-if="!detail" class="muted">載入中…</p>
      <template v-else>
        <p class="muted wrap">指紋 {{ detail.fingerprint }}（v{{ detail.fingerprintVersion }}）　{{ SOURCE_TEXT[detail.source] }}　{{ detail.route ?? "（無路由）" }}</p>
        <p class="muted">客戶安裝 {{ detail.installs }} 套、{{ detail.totalCount.toLocaleString("zh-TW") }} 次；首見 {{ hour(detail.firstSeenHour) }}</p>
        <h3>呼叫框</h3>
        <pre v-if="detail.frames.length" class="frames">{{ detail.frames.join("\n") }}</pre>
        <p v-else class="muted">沒有呼叫框</p>
        <h3>各版本（客戶安裝）</h3>
        <div class="scroll-x">
          <table>
            <thead><tr><th>版本</th><th>安裝數</th><th>次數</th></tr></thead>
            <tbody>
              <tr v-for="v in detail.versions" :key="v.version"><td>{{ v.version }}</td><td>{{ v.installs }}</td><td>{{ v.total }}</td></tr>
              <tr v-if="detail.versions.length === 0"><td colspan="3" class="muted">沒有客戶安裝回報（只有示範或開發）</td></tr>
            </tbody>
          </table>
        </div>
        <h3>各標籤</h3>
        <div class="scroll-x">
          <table>
            <thead><tr><th>標籤</th><th>安裝數</th><th>次數</th></tr></thead>
            <tbody>
              <tr v-for="l in detail.labels" :key="l.label"><td>{{ LABEL_TEXT[l.label] ?? l.label }}</td><td>{{ l.installs }}</td><td>{{ l.totalCount }}</td></tr>
            </tbody>
          </table>
        </div>
      </template>
    </section>
  </div>
</template>
