<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { LineOptionItem, LineOptionPage } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { lineOptionCell } from './line-option-cell';

/**
 * 可手選追溯的多選挑選器（s3c K-07，設計 §14）：通用元件，不分模組。手機全螢幕、每列一張卡片附勾選框；
 * 平板表格顯示挑選欄位前 4 欄、桌機全部欄位；底部固定「帶入 N 筆」。已在明細裡的來源列不列出。開啟時讀完全部候選（逐頁）。
 * 已選列連同資料一起保留：改搜尋字後看不到的已選列照樣帶入，按鈕上的筆數就是實際帶入的筆數。
 * 伺服器說明不能挑（看不到挑選條件）時只顯示原因，先前讀到與已選的列都清掉。
 */
const props = defineProps<{ modelValue: boolean; url: string; source: string; excluded: string[] }>();
const emit = defineEmits<{ 'update:modelValue': [open: boolean]; pick: [items: LineOptionItem[]] }>();
const { t, locale } = useI18n();
const $q = useQuasar();

const PAGE_SIZE = 50;
const DEBOUNCE_MS = 300;
const page = ref<LineOptionPage>({ items: [], total: 0, columns: [] });
const loading = ref(false);
const failed = ref(false);
const keyword = ref('');
const chosen = ref<LineOptionItem[]>([]);
const chosenIds = computed(() => chosen.value.map((c) => c.id));
let seq = 0;
let timer: ReturnType<typeof setTimeout> | undefined;

async function load() {
  const mine = ++seq;
  loading.value = true;
  failed.value = false;
  try {
    const items: LineOptionItem[] = [];
    let first: LineOptionPage | undefined;
    // 逐頁讀到伺服器回報的總數（每頁上限同伺服器 50）；空頁就停
    for (let p = 1; ; p++) {
      const res = await dynamicApi.lineOptions(props.url, { keyword: keyword.value || undefined, page: p, size: PAGE_SIZE });
      if (res.reason) {
        if (mine === seq) {
          page.value = { items: [], total: 0, columns: [], reason: res.reason };
          chosen.value = [];
        }
        return;
      }
      first ??= res;
      items.push(...res.items);
      if (items.length >= res.total || !res.items.length) break;
    }
    if (mine === seq) page.value = { items, total: first?.total ?? 0, columns: first?.columns ?? [] };
  } catch {
    if (mine === seq) failed.value = true;
  } finally {
    if (mine === seq) loading.value = false;
  }
}
watch(() => props.modelValue, (open) => {
  if (!open) return;
  chosen.value = [];
  keyword.value = '';
  void load();
}, { immediate: true });
watch(keyword, () => {
  clearTimeout(timer);
  timer = setTimeout(() => void load(), DEBOUNCE_MS);
});

const rows = computed(() => page.value.items.filter((i) => !props.excluded.includes(i.id)));
const columns = computed(() => {
  const all = page.value.columns ?? [];
  return $q.screen.lt.md ? all.slice(0, 4) : all;
});
const allChosen = computed(() => rows.value.length > 0 && rows.value.every((r) => chosenIds.value.includes(r.id)));
function toggle(row: LineOptionItem) {
  chosen.value = chosenIds.value.includes(row.id) ? chosen.value.filter((x) => x.id !== row.id) : [...chosen.value, row];
}
// 全選／全不選只動目前列出的列，搜尋前選的其他列不受影響
function toggleAll() {
  const shown = rows.value.map((r) => r.id);
  const others = chosen.value.filter((c) => !shown.includes(c.id));
  chosen.value = allChosen.value ? others : [...others, ...rows.value];
}
function bring() {
  emit('pick', chosen.value.filter((c) => !props.excluded.includes(c.id)));
  emit('update:modelValue', false);
}
const columnLabel = (key: string) => resolveI18n(page.value.columns?.find((c) => c.key === key)?.label ?? {}, locale.value);
// 金額欄照記錄清單同一個格式化（s3c6 走查 r2）；沒有欄資訊的鍵照伺服器文字
const cellText = (row: LineOptionItem, key: string) => {
  const column = page.value.columns?.find((c) => c.key === key);
  return column ? lineOptionCell(row.fields[key], column, locale.value) : (row.fields[key] ?? '');
};
</script>

<template>
  <q-dialog :model-value="modelValue" :maximized="$q.screen.xs" @update:model-value="(v: boolean) => emit('update:modelValue', v)">
    <q-card class="column no-wrap" :class="{ 'line-pick-card': !$q.screen.xs }" data-testid="line-multi-pick">
      <q-card-section class="row items-center no-wrap q-pb-sm">
        <div class="text-h6 col ellipsis">{{ t('dynamic.linePick.title', { source }) }}</div>
        <q-btn flat round dense icon="close" :aria-label="t('dynamic.linePick.close')" @click="emit('update:modelValue', false)" />
      </q-card-section>
      <q-card-section class="q-py-none">
        <q-input v-model="keyword" dense outlined clearable :label="t('dynamic.reference.search')" data-testid="line-pick-search" />
      </q-card-section>
      <q-card-section class="col scroll q-pt-sm">
        <q-linear-progress v-if="loading" indeterminate class="q-mb-sm" />
        <div v-if="failed" class="text-negative">{{ t('dynamic.reference.restricted') }}</div>
        <div v-else-if="page.reason" class="text-muted line-pick-text" data-testid="line-pick-reason">{{ page.reason }}</div>
        <div v-else-if="!loading && !rows.length" class="text-muted" data-testid="line-pick-empty">{{ t('dynamic.linePick.none') }}</div>
        <template v-else-if="$q.screen.xs">
          <q-checkbox
            v-if="rows.length" :model-value="allChosen" dense class="q-mb-sm" :label="t('dynamic.linePick.selected', { n: chosen.length })"
            @update:model-value="toggleAll"
          />
          <q-card
            v-for="r in rows" :key="r.id" flat bordered class="q-mb-sm cursor-pointer" :data-testid="`line-pick-card-${r.id}`"
            @click="toggle(r)"
          >
            <q-card-section class="row no-wrap items-start q-gutter-sm">
              <q-checkbox :model-value="chosenIds.includes(r.id)" dense @update:model-value="toggle(r)" @click.stop />
              <div class="col line-pick-text">
                <div class="text-weight-medium">{{ r.label }}</div>
                <div v-for="(_, key) in r.fields" :key="key" class="text-caption">
                  <span class="text-muted">{{ columnLabel(String(key)) }}：</span>{{ cellText(r, String(key)) }}
                </div>
              </div>
            </q-card-section>
          </q-card>
        </template>
        <q-markup-table v-else flat dense separator="horizontal" class="line-pick-table">
          <thead>
            <tr>
              <th class="text-left"><q-checkbox :model-value="allChosen" dense @update:model-value="toggleAll" /></th>
              <th class="text-left">{{ source }}</th>
              <th v-for="c in columns" :key="c.key" class="text-left">{{ resolveI18n(c.label, locale) }}</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="r in rows" :key="r.id" class="cursor-pointer" :data-testid="`line-pick-row-${r.id}`" @click="toggle(r)">
              <td><q-checkbox :model-value="chosenIds.includes(r.id)" dense @update:model-value="toggle(r)" @click.stop /></td>
              <td class="line-pick-text">{{ r.label }}</td>
              <td v-for="c in columns" :key="c.key" class="line-pick-text">{{ lineOptionCell(r.fields[c.key], c, locale) }}</td>
            </tr>
          </tbody>
        </q-markup-table>
      </q-card-section>
      <q-separator />
      <q-card-actions align="right">
        <q-btn
          unelevated color="primary" :disable="!chosen.length" :label="t('dynamic.linePick.bring', { n: chosen.length })"
          data-testid="line-pick-bring" @click="bring"
        />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.line-pick-card { width: 100%; max-width: 1200px; max-height: 90vh; }
.line-pick-text { white-space: normal; overflow-wrap: anywhere; }
.line-pick-table { width: 100%; table-layout: auto; }
.line-pick-table :deep(th), .line-pick-table :deep(td) { white-space: normal; }
</style>
