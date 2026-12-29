<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { DEFAULT_CARD_OPTIONS, type CardOptions, type DashboardCard } from 'src/domain/dynamic/dashboard-types';
import { compactI18n } from 'src/domain/dynamic/i18n-text';
import { REPORT_RANGE_DEFAULT_N, type ReportColumn, type ReportViz } from 'src/domain/dynamic/report-types';
import type { I18nText } from 'src/domain/dynamic/types';
import I18nTextInput from 'src/presentation/dynamic/designer/I18nTextInput.vue';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useMaxTopN } from 'src/presentation/reports/use-max-top-n';

/**
 * 卡片設定：標題（多語、選填，名稱多語設計 §10.1；沒填時顯示報表名稱，reportName 是父元件依目前語系解析好的字串）、呈現方式與 spec §4 的卡片選項。排序依據只能選這張卡片目前查得到的欄（columns），
 * 查不到（無權限、載入失敗，或在管理畫面沒有預覽）時不提供排序。
 */
const props = defineProps<{
  card: DashboardCard | null; columns: ReportColumn[]; reportName?: string;
  /** 這張卡片的報表開了各層小計：前 N 名與累計占比不適用，停用並說明原因（s3b3 §5.4）。 */
  hasSubtotals?: boolean;
  /** 可連結的儀表板（觀看者看得到的）。 */
  dashboards: { id: number; name: string }[];
}>();
const emit = defineEmits<{ close: []; save: [change: { title: I18nText | null; viz: ReportViz; options: CardOptions }] }>();
const { t } = useI18n();
const identity = useIdentityStore();
// 前 N 名的 N 上限讀政策 report.maxTopN，不在畫面寫死
const maxTopN = useMaxTopN();

const VIZS: ReportViz[] = ['table', 'indicator', 'line', 'bar', 'donut'];
const RANGES = ['today', 'thisWeek', 'lastWeek', 'thisMonth', 'lastMonth', 'thisYear', 'lastYear', 'lastDays', 'lastWeeks', 'lastMonths'];

const title = ref<I18nText>({});
const viz = ref<ReportViz>('bar');
const rangeKind = ref<string | null>(null);
const rangeN = ref<number | null>(30);
const topN = ref<number | null>(null);
const sortKey = ref<string | null>(null);
const sortDesc = ref(true);
const cumulative = ref(false);
const comparePeriods = ref<number | null>(null);
const link = ref<number | null>(null);

watch(() => props.card, (c) => {
  if (!c) return;
  title.value = { ...(c.title ?? {}) };
  viz.value = c.viz;
  rangeKind.value = c.options.range?.kind ?? null;
  rangeN.value = c.options.range?.n ?? REPORT_RANGE_DEFAULT_N;
  topN.value = c.options.topN ?? null;
  sortKey.value = c.options.sortKey ?? null;
  sortDesc.value = c.options.sortDesc;
  cumulative.value = c.options.cumulative;
  comparePeriods.value = c.options.comparePeriods ?? null;
  link.value = c.options.linkDashboardId ?? null;
}, { immediate: true });

const sortable = computed(() => props.columns.filter((c) => c.role === 'group' || c.role === 'measure'));
const needsN = computed(() => rangeKind.value !== null && rangeKind.value.startsWith('last') && rangeKind.value !== 'lastWeek' && rangeKind.value !== 'lastMonth' && rangeKind.value !== 'lastYear');
const intOrNull = (v: number | null) => (v === null || v === undefined || Number.isNaN(Number(v)) ? null : Math.trunc(Number(v)));

function submit() {
  const options: CardOptions = {
    ...DEFAULT_CARD_OPTIONS,
    range: rangeKind.value ? { kind: rangeKind.value, n: needsN.value ? intOrNull(rangeN.value) : null } : null,
    topN: props.hasSubtotals ? null : intOrNull(topN.value),
    sortKey: sortKey.value, sortDesc: sortDesc.value,
    cumulative: viz.value === 'bar' && !props.hasSubtotals && cumulative.value,
    comparePeriods: viz.value === 'indicator' ? intOrNull(comparePeriods.value) : null,
    linkDashboardId: link.value,
  };
  emit('save', { title: compactI18n(title.value) ?? null, viz: viz.value, options });
}
</script>

<template>
  <q-dialog :model-value="card !== null" @update:model-value="emit('close')">
    <q-card v-if="card" style="width: 520px; max-width: 95vw">
      <q-card-section class="text-h6">{{ t('dashboards.options.title') }}</q-card-section>
      <q-card-section class="column q-gutter-y-sm" style="max-height: 70vh; overflow: auto">
        <I18nTextInput
          v-model="title" optional :maxlength="identity.nameLimits?.dashboardCardTitle" :label="t('dashboards.options.cardTitle')"
          :hint="reportName ? t('dashboards.options.cardTitleHint', { name: reportName }) : undefined" data-testid="opt-title"
        />
        <q-select
          v-model="viz" :options="VIZS" :option-label="(v: string) => t(`reports.designer.vizName.${v}`)" emit-value map-options
          outlined dense :label="t('dashboards.options.viz')" data-testid="opt-viz"
        />
        <q-select
          v-model="rangeKind" :options="RANGES" :option-label="(v: string) => t(`reports.designer.range.${v}`)" emit-value map-options clearable
          outlined dense :label="t('dashboards.options.range')" :hint="t('dashboards.options.rangeHint')" data-testid="opt-range"
        />
        <q-input v-if="needsN" v-model.number="rangeN" type="number" min="1" outlined dense :label="t('reports.designer.rangeN')" data-testid="opt-range-n" />
        <q-input
          v-model.number="topN" type="number" min="1" :max="maxTopN" outlined dense clearable :disable="hasSubtotals" :label="t('dashboards.options.topN')"
          :hint="hasSubtotals ? t('dashboards.options.subtotalsDisabled') : maxTopN ? t('dashboards.options.topNHint', { max: maxTopN }) : t('dashboards.options.topNHintNoMax')" data-testid="opt-topn"
        />
        <template v-if="sortable.length">
          <q-select
            v-model="sortKey" :options="sortable" option-value="key" option-label="label" emit-value map-options clearable
            outlined dense :label="t('dashboards.options.sort')" data-testid="opt-sort"
          />
          <q-toggle v-if="sortKey" v-model="sortDesc" dense :label="t('dashboards.options.sortDesc')" data-testid="opt-sort-desc" />
        </template>
        <q-toggle v-if="viz === 'bar'" v-model="cumulative" dense :disable="hasSubtotals" :label="t('dashboards.options.cumulative')" data-testid="opt-cumulative" />
        <div v-if="viz === 'bar' && hasSubtotals" class="text-caption text-muted" data-testid="opt-subtotals-reason">{{ t('dashboards.options.subtotalsDisabled') }}</div>
        <q-input
          v-if="viz === 'indicator'" v-model.number="comparePeriods" type="number" min="1" :max="identity.nameLimits?.comparePeriods" outlined dense clearable
          :label="t('dashboards.options.compare')" :hint="identity.nameLimits ? t('dashboards.options.compareHint', { max: identity.nameLimits.comparePeriods }) : t('dashboards.options.compareHintNoMax')" data-testid="opt-compare"
        />
        <q-select
          v-model="link" :options="dashboards" option-value="id" option-label="name" emit-value map-options clearable
          outlined dense :label="t('dashboards.options.link')" data-testid="opt-link"
        />
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat :label="t('reports.cancel')" data-testid="opt-cancel" @click="emit('close')" />
        <q-btn color="primary" :label="t('reports.save')" data-testid="opt-save" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
