<script setup lang="ts">
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { useQuasar } from 'quasar';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useHealthResults, useRunHealthCheck, useUpdateHealthCheck } from 'src/application/dynamic/queries/ops-queries';
import { checkName, formatHealthValue, formatTime, labelOr, statusLook, thresholdHint } from 'src/domain/ops/ops-format';
import type { HealthCheckConfig, HealthCheckUpdate, Setting } from 'src/domain/ops/ops-types';
import type { ApiError } from 'src/services/api/http';
import HealthTrendChart from './HealthTrendChart.vue';
import { useServerDraft } from './use-server-draft';

// 一個健康檢查一張卡（維運設計 §17.3 第 3 項）：狀態、數值、上次與下次時間、立即檢查；展開看趨勢與設定。
// 設定顯示出廠值與允許範圍，留空＝出廠值（送 null）；範圍與出廠值都從 API 取，前端不留門檻常數（鐵則 2）。
const props = defineProps<{ check: HealthCheckConfig }>();
const { t, te, locale } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();

const s = computed(() => props.check.state);
const demoSite = computed(() => s.value.status === 'notApplicable' && s.value.messageCode === 'demoSite');
const statusText = computed(() => (demoSite.value ? t('ops.health.demoSite') : labelOr(t, te, `ops.healthStatus.${s.value.status}`, s.value.status)));
const look = computed(() => statusLook(s.value.status));
const fmt = (v: number) => formatHealthValue(v, props.check.unit, t, locale.value);
const messageText = computed(() => (s.value.messageCode && !demoSite.value ? labelOr(t, te, `ops.health.message.${s.value.messageCode}`, s.value.messageCode) : ''));

const run = useRunHealthCheck();
function runNow() {
  run.mutate(props.check.code, {
    onSuccess: () => $q.notify({ type: 'positive', message: t('ops.health.ran') }),
    onError: (e) => {
      const err = e as unknown as ApiError;
      const key = `ops.health.errors.${err.code}`;
      $q.notify({ type: 'negative', message: err.code && te(key) ? t(key) : err.message || t('ops.saveFailed') });
    },
  });
}

const tab = ref<'trend' | 'settings'>('trend');
const expanded = ref(false);
const range = ref<24 | 168>(24);
const results = useHealthResults(() => props.check.code, range, () => expanded.value && tab.value === 'trend' && props.check.applicable);
const points = computed(() => (results.data.value?.items ?? []).map((p) => ({ time: new Date(p.checkedUtc).getTime(), value: p.value ?? null })));

// 設定草稿：數字欄用字串保留使用者正在打的內容，空白＝出廠值。
// 「啟用」另記是否跟隨出廠值：載入時照 API 的 isFactory；動了開關就是明確值，按「改回出廠值」才跟隨（審查修正 5，§17.15 偏離 9）
const fromSetting = (x?: Setting<number>) => (x && !x.isFactory ? String(x.value) : '');
const settingsOf = (c: HealthCheckConfig) => ({
  enabled: c.enabled.value, enabledFactory: c.enabled.isFactory, interval: fromSetting(c.intervalMinutes), warn: fromSetting(c.warn), critical: fromSetting(c.critical),
});
const { draft, conflict, saving, load, save: saveDraft } = useServerDraft({
  queryKey: ['ops-health-checks'],
  pick: (all: HealthCheckConfig[]) => {
    const found = all.find((c) => c.code === props.check.code);
    return found && settingsOf(found);
  },
  version: (all) => all.find((c) => c.code === props.check.code)?.version,
  current: () => settingsOf(props.check),
  blank: settingsOf(props.check),
});
const num = (v: string) => (v.trim() === '' ? null : Number(v));
const invalid = computed(() => [draft.value.interval, draft.value.warn, draft.value.critical].some((v) => v.trim() !== '' && !Number.isInteger(Number(v))));
const errors = ref<Record<string, string[]>>({});
const update = useUpdateHealthCheck();
async function save() {
  errors.value = {};
  try {
    const done = await saveDraft((sent, _now, version) => {
      const body: HealthCheckUpdate = { version, intervalMinutes: num(sent.interval) };
      // 跟隨出廠值送 null（日後出廠值改了跟著變），否則送明確值——即使和出廠值相同也保留這個意圖
      if (props.check.canDisable) body.enabled = sent.enabledFactory ? null : sent.enabled;
      if (props.check.warn) body.warn = num(sent.warn);
      if (props.check.critical) body.critical = num(sent.critical);
      return update.mutateAsync({ code: props.check.code, body });
    });
    if (done) $q.notify({ type: 'positive', message: t('ops.saved') });
  } catch (e) {
    const x = e as ApiError;
    errors.value = x.errors ?? {};
    if (!x.errors) notifyError(x, t('ops.saveFailed'));
  }
}
/** 取消、改用最新內容：丟掉草稿。 */
function reset() {
  errors.value = {};
  load();
}
const err = (k: string) => (errors.value[k] ?? []).join('；');
function setEnabled(v: boolean) {
  draft.value.enabled = v;
  draft.value.enabledFactory = false;
}
function followFactory() {
  draft.value.enabled = props.check.enabled.factory;
  draft.value.enabledFactory = true;
}
const onOff = (v: boolean) => t(v ? 'ops.health.on' : 'ops.health.off');
const factoryHint = (x: Setting<number> | undefined, value: string) => {
  if (!x) return '';
  const base = t('ops.health.factoryRange', { factory: fmt(x.factory), min: fmt(x.min ?? 0), max: fmt(x.max ?? 0) });
  const h = thresholdHint(num(value), props.check.unit, t, locale.value);
  return h ? `${h} · ${base}` : base;
};
const intervalHint = computed(() => {
  const x = props.check.intervalMinutes;
  return t('ops.health.intervalRange', { factory: x.factory, min: x.min ?? 0, max: x.max ?? 0 });
});
</script>

<template>
  <q-card flat bordered class="full-height" :data-testid="`health-card-${check.code}`">
    <q-card-section class="row no-wrap items-start q-gutter-sm">
      <q-icon :name="look.icon" :color="look.color" size="sm" />
      <div class="col" style="min-width: 0">
        <div class="text-subtitle2" style="overflow-wrap: anywhere">{{ checkName(t, te, check.code) }}</div>
        <div :data-testid="`health-status-${check.code}`">
          {{ statusText }}<span v-if="s.value !== undefined">：{{ fmt(s.value) }}</span>
          <span v-if="messageText" class="text-muted">（{{ messageText }}）</span>
          <q-badge v-if="s.fromMemory" color="info" class="q-ml-xs">{{ t('ops.health.fromMemory') }}</q-badge>
        </div>
        <router-link
          v-if="check.code === 'backup.freshness'" :to="{ path: '/system/ops', query: { tab: 'backup' } }" class="text-caption"
          :data-testid="`health-to-backup-${check.code}`"
        >{{ t('ops.health.toBackup') }}</router-link>
        <div class="text-caption text-muted">
          {{ t('ops.health.last') }} {{ formatTime(s.checkedUtc) }}<template v-if="s.nextDueUtc"> · {{ t('ops.health.next') }} {{ formatTime(s.nextDueUtc) }}</template>
        </div>
      </div>
      <q-btn
        v-if="check.applicable" flat dense no-caps color="primary" icon="play_arrow" :label="$q.screen.lt.sm ? undefined : t('ops.health.runNow')"
        :aria-label="t('ops.health.runNow')" :loading="run.isPending.value" :data-testid="`health-run-${check.code}`" @click="runNow"
      />
    </q-card-section>
    <q-card-section v-if="s.instances && s.instances.length > 1" class="q-pt-none" :data-testid="`health-instances-${check.code}`">
      <div class="text-caption text-muted">{{ t('ops.health.instances') }}</div>
      <div v-for="i in s.instances" :key="i.instanceId" class="text-caption" style="overflow-wrap: anywhere">
        {{ i.instanceId }}：{{ labelOr(t, te, `ops.healthStatus.${i.status}`, i.status) }}<template v-if="i.value !== undefined">（{{ fmt(i.value) }}）</template>
        · {{ formatTime(i.checkedUtc) }}
      </div>
    </q-card-section>
    <q-expansion-item v-if="check.applicable" v-model="expanded" dense :label="t('ops.health.more')" :data-testid="`health-expand-${check.code}`">
      <q-tabs v-model="tab" dense align="left" class="q-px-sm">
        <q-tab name="trend" :label="t('ops.health.trend')" />
        <q-tab name="settings" :label="t('ops.health.settings')" :data-testid="`health-settings-tab-${check.code}`" />
      </q-tabs>
      <div v-if="tab === 'trend'" class="q-pa-sm">
        <q-btn-toggle
          v-model="range" dense no-caps unelevated toggle-color="primary" class="q-mb-sm"
          :options="[{ value: 24, label: t('ops.health.last24h') }, { value: 168, label: t('ops.health.last7d') }]"
        />
        <div v-if="results.isError.value" class="text-negative" :data-testid="`health-trend-failed-${check.code}`">{{ t('ops.loadFailed') }}</div>
        <div v-else-if="!points.length" class="text-muted">{{ results.isFetching.value ? t('designer.loading') : t('ops.health.noData') }}</div>
        <HealthTrendChart v-else :points="points" :format="fmt" :label="checkName(t, te, check.code)" />
        <div v-if="results.data.value?.truncated" class="text-caption text-muted">{{ t('ops.health.truncated') }}</div>
      </div>
      <div v-else class="q-pa-sm column no-wrap q-gutter-y-sm">
        <div v-if="check.canDisable" class="row items-center q-gutter-x-sm">
          <q-toggle
            :model-value="draft.enabled" :label="t('ops.health.enabled')" :data-testid="`health-enabled-${check.code}`" @update:model-value="setEnabled"
          />
          <span class="text-caption text-muted" :data-testid="`health-enabled-source-${check.code}`">
            {{ t(draft.enabledFactory ? 'ops.health.enabledFactory' : 'ops.health.enabledCustom', { state: onOff(check.enabled.factory) }) }}
          </span>
          <q-btn
            v-if="!draft.enabledFactory" flat dense no-caps color="primary" :label="t('ops.health.followFactory')"
            :data-testid="`health-follow-factory-${check.code}`" @click="followFactory"
          />
        </div>
        <q-input
          v-model="draft.interval" type="number" dense outlined :label="t('ops.health.interval')" :placeholder="String(check.intervalMinutes.factory)"
          :hint="intervalHint" :error="!!err('intervalMinutes')" :error-message="err('intervalMinutes')" :data-testid="`health-interval-${check.code}`"
        />
        <q-input
          v-if="check.warn" v-model="draft.warn" type="number" dense outlined :label="t(check.direction === 'passFail' ? 'ops.health.busyStreak' : 'ops.health.warn')"
          :placeholder="String(check.warn.factory)" :hint="factoryHint(check.warn, draft.warn)" :error="!!err('warn')" :error-message="err('warn')"
          :data-testid="`health-warn-${check.code}`"
        />
        <q-input
          v-if="check.critical" v-model="draft.critical" type="number" dense outlined :label="t('ops.health.critical')"
          :placeholder="String(check.critical.factory)" :hint="factoryHint(check.critical, draft.critical)" :error="!!err('critical')"
          :error-message="err('critical')" :data-testid="`health-critical-${check.code}`"
        />
        <div class="text-caption text-muted">{{ t('ops.health.blankIsFactory') }}</div>
        <q-banner v-if="conflict" dense rounded class="bg-warning-soft" role="alert" :data-testid="`health-conflict-${check.code}`">
          {{ t('ops.draftConflict') }}
          <template #action>
            <q-btn flat dense no-caps color="primary" :label="t('ops.mail.useLatest')" :disable="saving" :data-testid="`health-use-latest-${check.code}`" @click="reset" />
          </template>
        </q-banner>
        <div class="row q-gutter-sm">
          <q-btn color="primary" dense no-caps :label="t('ops.save')" :disable="invalid" :loading="saving" :data-testid="`health-save-${check.code}`" @click="save" />
          <q-btn flat dense no-caps :label="t('ops.cancel')" @click="reset" />
        </div>
      </div>
    </q-expansion-item>
  </q-card>
</template>
