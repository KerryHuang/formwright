<script setup lang="ts">
import type { QTableColumn } from 'quasar';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute } from 'vue-router';
import { useAvailabilityReport } from 'src/application/dynamic/queries/availability-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { availabilityQuery, type AvailabilityRow } from 'src/domain/dynamic/availability';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { isForbidden, type ApiError } from 'src/services/api/http';

/** 可用量報表（s2g4 C-06，D-48）：佔用帳模組依全部維度列出現量、不計入、已佔用、可用；數字全由伺服器算。 */
const route = useRoute();
const { t, locale } = useI18n();
const moduleKey = computed(() => String(route.params.moduleKey));
/** 篩選（審查 S2，§9.7）：品項與品項主檔上的分類等；條件送伺服器，合計也由伺服器算。 */
const picked = ref<Record<string, string | null>>({});
/** 換報表模組時清掉上一個模組的條件（複審 N3）：同一個頁面元件會被重用，舊的欄位 Id 送給新模組會被拒。 */
watch(moduleKey, () => { picked.value = {}; });
const report = useAvailabilityReport(moduleKey, computed(() => availabilityQuery(picked.value)));
const filters = computed(() => report.data.value?.filters ?? []);
const totals = computed(() => report.data.value?.totals ?? null);
const optionsOf = (f: { options: { value: string; title?: string | null }[] }) =>
  f.options.map((o) => ({ label: o.title ?? t('ledger.availabilityNoAccess'), value: o.value }));
function pick(key: string, value: string | null) { picked.value = { ...picked.value, [key]: value }; }
const forbidden = computed(() => isForbidden(report.error.value));

const withUnit = (n: number, unit?: string | null) => `${n.toLocaleString(locale.value)}${unit ? ` ${unit}` : ''}`;
const num = (n: number, row: AvailabilityRow) => withUnit(n, row.unit);
/** 合計的一格：單位不同時伺服器不給數字（複審 N4），整列改顯示提示。 */
const total = (n: number | null | undefined) => withUnit(n ?? 0, totals.value?.unit);
const columns = computed<QTableColumn<AvailabilityRow>[]>(() => [
  ...(report.data.value?.dimLabels ?? []).map((label, i) => ({
    name: `dim${i}`, label: resolveI18n(label, locale.value), align: 'left' as const,
    field: (r: AvailabilityRow) => { const d = r.dims[i]; return !d ? t('ledger.availabilityAll') : d.title ?? t('ledger.availabilityNoAccess'); },
  })),
  { name: 'onHand', label: t('ledger.onHand'), align: 'right', field: (r) => num(r.onHand, r) },
  { name: 'excluded', label: t('ledger.excluded'), align: 'right', field: (r) => num(r.excluded, r) },
  { name: 'allocated', label: t('ledger.allocated'), align: 'right', field: (r) => num(r.allocated, r) },
  { name: 'available', label: t('ledger.availableCol'), align: 'right', field: (r) => num(r.available, r) },
]);
const rowKey = (r: AvailabilityRow) => r.dims.map((d) => d?.id ?? '').join('-');
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <template v-else>
      <div class="row items-center q-mb-md" style="gap: 8px">
        <q-btn flat round dense icon="arrow_back" :aria-label="t('reports.back')" :to="`/dynamic/${moduleKey}`" />
        <div class="text-h6" style="overflow-wrap: anywhere">
          {{ t('ledger.availabilityTitle', { name: report.data.value ? resolveI18n(report.data.value.name, locale) : '' }) }}
        </div>
      </div>
      <div class="text-caption text-muted q-mb-md">{{ t('ledger.availabilityHint') }}</div>
      <div v-if="filters.length" class="row q-col-gutter-sm q-mb-md" data-testid="availability-filters">
        <div v-for="f in filters" :key="f.key" class="col-12 col-sm-6 col-md-3">
          <q-select
            dense outlined clearable emit-value map-options :label="resolveI18n(f.label, locale)" :options="optionsOf(f)"
            :model-value="picked[f.key] ?? null" :data-testid="`availability-filter-${f.key}`" @update:model-value="(v) => pick(f.key, v)"
          />
        </div>
      </div>
      <div v-if="report.isError.value" class="text-negative" data-testid="availability-error">
        {{ (report.error.value as ApiError | null)?.message ?? t('dynamic.loadFailed') }}
      </div>
      <q-table
        v-else flat bordered :row-key="rowKey" :rows="report.data.value?.rows ?? []" :columns="columns" :loading="report.isFetching.value"
        :rows-per-page-options="[0]" hide-pagination :no-data-label="t('ledger.availabilityEmpty')" :grid="$q.screen.lt.sm"
        data-testid="availability-table"
      >
        <template #item="{ row, cols }">
          <div class="col-12 q-py-xs">
            <q-card flat bordered :data-testid="`availability-card-${rowKey(row)}`">
              <q-card-section class="text-subtitle2 q-py-sm" style="overflow-wrap: anywhere">
                {{ cols.filter((c: { name: string }) => c.name.startsWith('dim')).map((c: { value: string }) => c.value).join(' · ') }}
              </q-card-section>
              <q-list dense>
                <q-item v-for="c in cols.filter((x: { name: string }) => !x.name.startsWith('dim'))" :key="c.name">
                  <q-item-section><q-item-label caption>{{ c.label }}</q-item-label></q-item-section>
                  <q-item-section side><q-item-label>{{ c.value }}</q-item-label></q-item-section>
                </q-item>
              </q-list>
            </q-card>
          </div>
        </template>
      </q-table>
      <div v-if="totals && !report.isError.value" class="row items-center q-mt-sm text-body2" style="gap: 4px 16px; flex-wrap: wrap" data-testid="availability-totals">
        <span class="text-weight-medium">{{ t('ledger.availabilityTotal') }}</span>
        <span v-if="totals.mixedUnits" class="text-muted" data-testid="availability-totals-mixed">{{ t('ledger.availabilityMixedUnits') }}</span>
        <template v-else>
          <span>{{ t('ledger.onHand') }} {{ total(totals.onHand) }}</span>
          <span>{{ t('ledger.excluded') }} {{ total(totals.excluded) }}</span>
          <span>{{ t('ledger.allocated') }} {{ total(totals.allocated) }}</span>
          <span>{{ t('ledger.availableCol') }} {{ total(totals.available) }}</span>
        </template>
      </div>
    </template>
  </q-page>
</template>
