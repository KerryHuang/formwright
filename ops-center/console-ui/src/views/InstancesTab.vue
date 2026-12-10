<script setup lang="ts">
import { onMounted, ref, watch } from "vue";
import { api, ApiError, type Instance, type InstanceDetail } from "../api";
import { keepShownKey, type ShownKey } from "../newKey";
import { KEY_STATE_TEXT, PUSH_STATE_TEXT, since, STATE_TEXT, when } from "../text";

const props = defineProps<{ selected: string | null }>();
const emit = defineEmits<{ select: [id: string | null]; incidents: [id: string] }>();

const list = ref<Instance[] | null>(null);
const detail = ref<InstanceDetail | null>(null);
const message = ref("");
const form = ref({ id: "", name: "" });
const showForm = ref(false);
/** 新增金鑰的回應：原值只顯示這一次（§5.3）。關掉詳細、換實例、或撤銷的正是這把才清掉（keepShownKey）。 */
const newKey = ref<ShownKey | null>(null);

function errText(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.code === "invalidInput") return `欄位不合格：${String(e.detail.field ?? "")}`;
    if (e.code === "duplicate") return "代碼已存在";
    if (e.code === "sealingNotConfigured") return "維運中心還沒設定金鑰密封用的 KEY_SEALING_KEY，不能新增金鑰（見部署文件）";
    return `失敗（${e.code}）`;
  }
  return "連線失敗";
}

async function load(): Promise<void> {
  try {
    list.value = await api<Instance[]>("GET", "/api/instances");
  } catch (e) {
    message.value = errText(e);
  }
}

async function loadDetail(id: string | null): Promise<void> {
  detail.value = null;
  newKey.value = keepShownKey(newKey.value, { selected: id });
  if (!id) return;
  try {
    detail.value = await api<InstanceDetail>("GET", `/api/instances/${id}`);
  } catch (e) {
    message.value = errText(e);
  }
}

async function create(): Promise<void> {
  message.value = "";
  try {
    await api("POST", "/api/instances", { id: form.value.id.trim(), name: form.value.name });
    form.value = { id: "", name: "" };
    showForm.value = false;
    await load();
  } catch (e) {
    message.value = errText(e);
  }
}

async function patch(i: Instance, body: Record<string, unknown>): Promise<void> {
  message.value = "";
  try {
    await api("PATCH", `/api/instances/${i.id}`, body);
    await load();
    if (props.selected === i.id) await loadDetail(i.id);
  } catch (e) {
    message.value = errText(e);
  }
}

async function rename(i: Instance): Promise<void> {
  const v = prompt("實例名稱", i.name);
  if (v === null) return;
  await patch(i, { name: v });
}

async function addKey(id: string): Promise<void> {
  const hasActive = detail.value?.keys.some((k) => k.state === "active");
  if (hasActive && !confirm("新增金鑰後，目前使用中的金鑰轉為輪替中，到期後停用。要繼續嗎？")) return;
  message.value = "";
  try {
    const created = await api<{ keyId: string; key: string }>("POST", `/api/instances/${id}/keys`);
    newKey.value = { instanceId: id, ...created };
    await loadDetail(id);
  } catch (e) {
    message.value = errText(e);
  }
}

async function revoke(id: string, keyId: string): Promise<void> {
  if (!confirm(`撤銷金鑰 ${keyId}？立即生效，用這把金鑰的推送會被拒收。`)) return;
  message.value = "";
  try {
    await api("POST", `/api/instances/${id}/keys/${keyId}/revoke`);
    newKey.value = keepShownKey(newKey.value, { revoked: keyId });
    await loadDetail(id);
  } catch (e) {
    message.value = errText(e);
  }
}

async function copy(text: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(text);
  } catch {
    message.value = "複製失敗，請手動選取";
  }
}

onMounted(load);
watch(() => props.selected, loadDetail, { immediate: true });
</script>

<template>
  <div class="split" :class="{ open: !!selected }">
    <section class="list-pane">
      <div class="row-head">
        <h2>雲端實例</h2>
        <button type="button" @click="showForm = !showForm">{{ showForm ? "取消" : "新增" }}</button>
      </div>
      <p v-if="message" class="error" role="alert">{{ message }}</p>
      <form v-if="showForm" class="card form" @submit.prevent="create">
        <label>代碼（小寫英數與連字號，例 c-001）<input v-model="form.id" required pattern="[a-z0-9][a-z0-9-]{0,39}" /></label>
        <label>名稱<input v-model="form.name" required maxlength="60" /></label>
        <button type="submit">建立</button>
      </form>
      <p v-if="!list" class="muted">載入中…</p>
      <p v-else-if="list.length === 0" class="muted">還沒有雲端實例。</p>
      <ul v-else class="probe-list">
        <li v-for="i in list" :key="i.id" class="card probe" :class="{ selected: selected === i.id }">
          <button type="button" class="link title wrap" @click="emit('select', i.id)">{{ i.name }}</button>
          <span class="badge" :class="i.pushState === 'ok' ? 'up' : i.pushState === 'stale' ? 'down' : 'unknown'">{{ PUSH_STATE_TEXT[i.pushState] }}</span>
          <span class="url">{{ i.id }}{{ i.muted ? "　🔕 靜音" : "" }}</span>
          <dl class="facts">
            <div><dt>版本</dt><dd class="wrap">{{ i.version ?? "—" }}</dd></div>
            <div><dt>最後推送</dt><dd>{{ since(i.lastPushUtc) }}</dd></div>
            <div><dt>探測</dt><dd>{{ i.probeState ? STATE_TEXT[i.probeState] : "沒有關聯" }}</dd></div>
            <div><dt>未結事件</dt><dd :class="{ bad: i.openIncidents > 0 }">{{ i.openIncidents }}</dd></div>
          </dl>
          <div class="actions">
            <button type="button" class="ghost" @click="emit('incidents', i.id)">看事件</button>
            <button type="button" class="ghost" @click="rename(i)">改名</button>
            <button type="button" class="ghost" @click="patch(i, { muted: !i.muted })">{{ i.muted ? "取消靜音" : "靜音" }}</button>
          </div>
        </li>
      </ul>
    </section>
    <section v-if="selected" class="detail-pane card">
      <div class="row-head">
        <h2 class="wrap">{{ detail?.instance.name ?? selected }}</h2>
        <button type="button" class="ghost" @click="emit('select', null)">關閉</button>
      </div>
      <p v-if="!detail" class="muted">載入中…</p>
      <template v-else>
        <p class="muted">
          推送：{{ PUSH_STATE_TEXT[detail.instance.pushState] }}（{{ when(detail.instance.pushStateSinceUtc) }} 起）；
          最後推送 {{ when(detail.instance.lastPushUtc) }}
        </p>
        <p class="muted wrap">版本 {{ detail.instance.version ?? "—" }}　commit {{ detail.instance.commit ?? "—" }}　資料庫 {{ detail.instance.database ?? "—" }}</p>
        <p class="muted">靜音時照常收件與記錄，只是不推播。</p>

        <div class="row-head">
          <h3>推送金鑰</h3>
          <button type="button" @click="addKey(detail.instance.id)">新增金鑰</button>
        </div>
        <div v-if="newKey" class="notice" role="status">
          <p>新金鑰只顯示這一次，請放進這個實例的部署設定（<code>OpsCenter__PushKeyId</code>、<code>OpsCenter__PushKey</code>）後重新部署。</p>
          <p>金鑰編號：<code>{{ newKey.keyId }}</code></p>
          <p>金鑰：<code>{{ newKey.key }}</code></p>
          <div class="actions">
            <button type="button" class="ghost" @click="copy(newKey.key)">複製金鑰</button>
            <button type="button" class="ghost" @click="newKey = null">我已保存</button>
          </div>
        </div>
        <p v-if="detail.keys.length === 0" class="muted">還沒有金鑰；這個實例的推送會被拒收。</p>
        <ul v-else class="plain">
          <li v-for="k in detail.keys" :key="k.keyId">
            <div class="row-head">
              <code>{{ k.keyId }}</code>
              <span class="badge" :class="k.state === 'active' ? 'up' : k.state === 'revoked' ? 'off' : 'unknown'">{{ KEY_STATE_TEXT[k.state] }}</span>
            </div>
            <p class="muted">
              建立 {{ when(k.createdUtc) }}；最後使用 {{ when(k.lastUsedUtc) }}
              <template v-if="k.state === 'retiring'">；{{ when(k.retireAfterUtc) }} 到期</template>
              <template v-if="k.state === 'revoked'">；{{ when(k.revokedUtc) }} 撤銷</template>
            </p>
            <div v-if="k.state !== 'revoked'" class="actions">
              <button type="button" class="ghost danger" @click="revoke(detail.instance.id, k.keyId)">撤銷</button>
            </div>
          </li>
        </ul>

        <h3>關聯的探測目標</h3>
        <p v-if="detail.probes.length === 0" class="muted">沒有。到「探測」分頁把目標關聯到這個實例，整台掛掉時就不會再多推一則「推送中斷」。</p>
        <ul v-else class="plain">
          <li v-for="p in detail.probes" :key="p.id">{{ p.name }}：{{ p.enabled ? STATE_TEXT[p.state] : "停用" }}</li>
        </ul>
      </template>
    </section>
  </div>
</template>
