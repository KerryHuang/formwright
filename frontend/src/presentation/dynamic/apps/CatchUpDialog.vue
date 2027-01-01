<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useCatchUpRecord } from 'src/application/dynamic/queries/ledger-queries';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { dynamicApi, type AppIntegrationInfo, type CatchUpCandidates } from 'src/services/api/dynamic-api';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { newIdempotencyKey } from 'src/services/api/idempotency';
import LoadFailed from './LoadFailed.vue';
import { useAppActions } from './use-app-actions';
import { useSessionToast } from 'src/stores/session-notices';

/** 一個整合的補連動（s2e §4.14）：列出能補的單據（伺服器判斷資格與權限），逐筆補；執行走記錄頁同一支 API。 */
const props = defineProps<{ appKey: string; integration: AppIntegrationInfo }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const toast = useSessionToast();
const { fail } = useAppActions();
const catchUp = useCatchUpRecord();
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);

const active = computed(() => props.integration.status === 'Active');
const event = ref(props.integration.catchUp[0]!.event);
const events = computed(() => props.integration.catchUp.map((e) => ({ label: name(e.name), value: e.event })));
const items = ref<CatchUpCandidates['items']>([]);
const next = ref<number | null>(null);
const loading = ref(false);
const loadFailed = ref(false);
// 失敗後「重新載入」從同一頁再試：第一頁失敗時還沒有下一頁可按
let failedAt: number | undefined;
let seq = 0;

async function load(after?: number) {
  const mine = ++seq;
  loading.value = true;
  loadFailed.value = false;
  try {
    const r = await dynamicApi.getCatchUpCandidates(props.appKey, props.integration.code, event.value, after);
    if (mine !== seq) return;
    items.value = after === undefined ? r.items : [...items.value, ...r.items];
    next.value = r.hasMore ? r.next ?? null : null;
  } catch (e) {
    if (mine !== seq) return;
    loadFailed.value = true;
    if (isForbidden(e)) [items.value, next.value, after] = [[], null, undefined]; // 被拒：先前載到的單據也不能再看
    failedAt = after;
    fail(e, t('dynamic.loadFailed'));
  } finally {
    if (mine === seq) loading.value = false;
  }
}
function choose(value: string) {
  event.value = value;
  items.value = [];
  next.value = null;
  void load();
}
if (active.value) void load();

// 同一筆同一事件重試沿用同一把 Idempotency-Key（回應遺失時後端回放結果），422 才換
const keys = new Map<string, string>();
const running = ref<number | null>(null);
async function run(id: number) {
  const scope = `${id}:${event.value}`;
  const ran = event.value;
  if (!keys.has(scope)) keys.set(scope, newIdempotencyKey());
  running.value = id;
  try {
    await catchUp.mutateAsync({ id, event: ran, idempotencyKey: keys.get(scope)! });
    if (event.value === ran) items.value = items.value.filter((x) => x.id !== id);
    toast({ type: 'positive', message: t('dynamic.catchUp.done', { name: events.value.find((e) => e.value === ran)?.label ?? ran }) });
  } catch (e) {
    if ((e as ApiError).status === 422) keys.delete(scope);
    fail(e, t('common.serverError'));
  } finally {
    running.value = null;
  }
}
</script>

<template>
  <q-dialog :model-value="true" @update:model-value="emit('close')">
    <q-card class="catch-up column no-wrap" data-testid="catch-up-dialog">
      <q-card-section class="text-subtitle1">{{ t('dynamic.catchUp.button', { name: name(integration.name) }) }}</q-card-section>
      <q-card-section v-if="!active" class="q-pt-none" data-testid="catch-up-inactive">{{ t('apps.detail.catchUp.inactive') }}</q-card-section>
      <q-card-section v-else class="catch-up__list scroll q-pt-none">
        <p>{{ t('dynamic.catchUp.confirm') }}</p>
        <q-select v-if="events.length > 1" dense outlined emit-value map-options class="q-mb-sm" :options="events" :model-value="event"
          :label="t('apps.detail.catchUp.event')" :disable="running !== null" data-testid="catch-up-event" @update:model-value="choose" />
        <div v-for="c in items" :key="c.id" class="catch-up__row" data-testid="catch-up-candidate">
          <span class="catch-up__title">{{ c.title || `#${c.id}` }}</span>
          <q-btn outline dense no-caps color="primary" :label="t('dynamic.catchUp.run')" :aria-label="`${t('dynamic.catchUp.run')} ${c.title || `#${c.id}`}`"
            :loading="running === c.id" :disable="running !== null" @click="run(c.id)" />
        </div>
        <div v-if="loading" class="text-center"><q-spinner /></div>
        <LoadFailed v-else-if="loadFailed" data-testid="catch-up-failed" @retry="load(failedAt)" />
        <div v-else-if="!items.length && next === null" class="text-muted" data-testid="catch-up-empty">{{ t('apps.detail.catchUp.empty') }}</div>
        <q-btn v-if="next !== null && !loading && !loadFailed" flat no-caps color="primary" :label="t('apps.detail.catchUp.more')" data-testid="catch-up-more" @click="load(next)" />
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('apps.upgrade.close')" data-testid="catch-up-close" @click="emit('close')" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.catch-up { width: 100%; max-width: 560px; max-height: 80vh; }
.catch-up__list { flex: 1 1 auto; min-height: 0; }
.catch-up__row { display: flex; align-items: center; gap: 0.5rem; padding: 0.25rem 0; border-bottom: 1px solid var(--t-border); }
.catch-up__title { flex: 1 1 auto; min-width: 0; overflow-wrap: anywhere; }
</style>
