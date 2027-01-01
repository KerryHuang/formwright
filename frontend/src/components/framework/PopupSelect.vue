<script setup lang="ts">
import { useQuery, useQueryClient } from '@tanstack/vue-query';
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { withForbidden } from 'src/application/dynamic/queries/denied-queries';
import { joinList } from 'src/i18n/translate';
import type { LightItem, ReferenceInfo } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';

type Key = string | number;
const PAGE_SIZE = 10;
const DEBOUNCE_MS = 300;

const props = defineProps<{
  modelValue: Key | Key[] | null | undefined;
  lightUrl: string;
  valueKind: 'number' | 'string';
  /** The record's reference info for the current single value; used only while its key still matches the value. */
  reference?: ReferenceInfo;
  /** 已知的標題（鍵為值的字串）；還沒開過挑選視窗時，已存的值靠這個顯示標題。 */
  knownTitles?: Record<string, string>;
  /** 查過、確定看不到的值（鍵為值的字串）：名稱、候選列與點選都遮掉，讀到新值才恢復（#634）。 */
  unreadable?: Record<string, 'missing' | 'restricted'>;
  multiple?: boolean;
  label?: string;
  error?: string;
  readonly?: boolean;
  required?: boolean;
  /** 有值時挑選視窗只顯示這句話（例如上層欄位還沒選）：不列候選、不查詢。 */
  blocked?: string;
  /** 畫面上另有欄名元素時，用它的 id 當輸入框名稱。 */
  ariaLabelledby?: string;
  /** 可手選的明細追溯：沒有候選時說明只列符合挑選條件的來源明細。 */
  linePick?: boolean;
}>();
const emit = defineEmits<{
  'update:modelValue': [value: Key | Key[] | null];
  /** 單選時挑到的項目，呼叫端要顯示標題（例如明細卡片摘要）時用。 */
  picked: [item: LightItem];
}>();
const { t } = useI18n();

const open = ref(false);
const keywordInput = ref('');
const keyword = ref('');
const page = ref(1);
const picked = ref<Key[]>([]);
const titles = ref(new Map<string, string>());

let timer: ReturnType<typeof setTimeout> | undefined;
watch(keywordInput, (v) => {
  clearTimeout(timer);
  timer = setTimeout(() => { keyword.value = v; page.value = 1; }, DEBOUNCE_MS);
});
onBeforeUnmount(() => clearTimeout(timer));

// 換頁、改關鍵字時沿用上一份清單；來源網址變了（上層改值）就不沿用，免得列出別人的候選
const { data: light, isError, forbidden } = withForbidden(['light', computed(() => props.lightUrl), keyword, page], (o, keepPrevious) => useQuery({
  ...o,
  queryFn: () => dynamicApi.light(props.lightUrl, { keyword: keyword.value, page: page.value, size: PAGE_SIZE }),
  enabled: computed(() => open.value && !props.blocked),
  placeholderData: keepPrevious,
}), 2);
const data = computed(() => (forbidden.value ? undefined : light.value));
watch(() => props.lightUrl, () => { page.value = 1; });
/** 看不到的那幾筆：上層查過的，加上單據自己帶的參照狀態。 */
const masked = computed(() => ({ ...(props.reference && props.reference.state !== 'ok' ? { [props.reference.key]: props.reference.state } : {}), ...props.unreadable }));
const items = computed(() => (props.blocked ? [] : (data.value?.items ?? []).filter((i) => !masked.value[i.key])));
const pageCount = computed(() => Math.max(1, Math.ceil((data.value?.total ?? 0) / PAGE_SIZE)));
watch(items, (list) => list.forEach((i) => titles.value.set(i.key, i.title)));
// 哪幾筆看不到一有變動，先前讀到的名稱與候選清單就都不算數：丟掉重讀，不讓舊清單把名稱放回來
const qc = useQueryClient();
watch(masked, (now, before) => {
  const changed = [...new Set([...Object.keys(now), ...Object.keys(before)])].filter((key) => now[key] !== before[key]);
  if (!changed.length) return;
  changed.forEach((key) => titles.value.delete(key));
  void qc.resetQueries({ queryKey: ['light', props.lightUrl] });
}, { flush: 'sync' });

const toValue = (key: string): Key => (props.valueKind === 'number' ? Number(key) : key);
const current = computed<Key[]>(() => [props.modelValue ?? []].flat());
// 候選清單被拒、或確定那一筆看不到，先前瀏覽或挑選時記住的名稱就不能再用
watch(forbidden, (no) => { if (no) titles.value.clear(); }, { flush: 'sync' });
const titleOf = (v: Key) => {
  const state = masked.value[String(v)];
  if (state) return t(`dynamic.reference.${state}`);
  return titles.value.get(String(v)) ?? props.knownTitles?.[String(v)] ?? (forbidden.value ? t('dynamic.reference.restricted') : String(v));
};
const display = computed(() => {
  if (props.multiple) return joinList(current.value.map(titleOf));
  const v = current.value[0];
  if (v === undefined) return '';
  const info = props.reference;
  if (info && info.key === String(v)) {
    // 已存的值之後被停用：照常顯示並標「已停用」，挑選清單只列啟用的（前端畫面通則）
    if (info.title) return info.inactive ? t('dynamic.reference.inactive', { name: info.title }) : info.title;
  }
  return titleOf(v);
});

function show() {
  if (props.readonly) return;
  picked.value = [...current.value];
  open.value = true;
}
function choose(item: LightItem) {
  titles.value.set(item.key, item.title);
  if (!props.multiple) {
    emit('picked', item);
    emit('update:modelValue', toValue(item.key));
    open.value = false;
    return;
  }
  const v = toValue(item.key);
  picked.value = picked.value.includes(v) ? picked.value.filter((x) => x !== v) : [...picked.value, v];
}
function confirm() {
  emit('update:modelValue', picked.value);
  open.value = false;
}
function clear() {
  emit('update:modelValue', props.multiple ? [] : null);
  open.value = false;
}
const isPicked = (item: LightItem) => (props.multiple ? picked.value : current.value).map(String).includes(item.key);
</script>

<template>
  <q-input
    :model-value="display" :label="required ? `${label} *` : label" :error="!!error" :error-message="error"
    readonly outlined dense :class="{ 'cursor-pointer popup-select--editable': !readonly }" :aria-labelledby="ariaLabelledby" data-testid="popup-input" @click="show"
  >
    <template #append>
      <q-icon v-if="!readonly" name="search" />
    </template>
  </q-input>
  <q-dialog v-model="open">
    <q-card style="min-width: 360px" data-testid="popup-dialog">
      <q-card-section v-if="blocked" class="text-muted" data-testid="popup-blocked">{{ blocked }}</q-card-section>
      <q-card-section v-else>
        <q-input v-model="keywordInput" :placeholder="t('dynamic.reference.search')" outlined dense autofocus data-testid="popup-keyword" />
      </q-card-section>
      <q-list separator style="max-height: 50vh; overflow: auto">
        <q-item v-for="i in items" :key="i.key" v-ripple clickable :active="isPicked(i)" data-testid="popup-item" @click="choose(i)">
          <q-item-section :style="i.depth ? { paddingLeft: `${Math.min(i.depth, 9) * 16}px` } : undefined">{{ i.title }}</q-item-section>
          <q-item-section v-if="isPicked(i)" side><q-icon name="check" /></q-item-section>
        </q-item>
        <q-item v-if="!items.length && !blocked">
          <q-item-section class="text-muted" data-testid="popup-empty">{{ data?.reason ? data.reason : isError ? t('dynamic.reference.restricted') : linePick ? t('dynamic.reference.lineEmpty') : t('dynamic.reference.empty') }}</q-item-section>
        </q-item>
      </q-list>
      <q-card-section v-if="pageCount > 1 && !blocked" class="flex flex-center">
        <q-pagination v-model="page" :max="pageCount" :max-pages="5" direction-links dense />
      </q-card-section>
      <q-card-actions align="between">
        <q-btn flat :label="t('dynamic.reference.clear')" data-testid="popup-clear" @click="clear" />
        <q-btn v-if="multiple" color="primary" :label="t('dynamic.reference.confirm')" data-testid="popup-confirm" @click="confirm" />
        <q-btn v-else flat :label="t('dynamic.cancel')" @click="open = false" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
