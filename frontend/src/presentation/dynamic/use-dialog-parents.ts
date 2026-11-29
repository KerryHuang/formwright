import { useQuasar } from 'quasar';
import { computed, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { clearChildren } from 'src/domain/dynamic/parent-filter';
import type { SchemaField } from 'src/domain/dynamic/types';
import { notifyParentCleared } from './details/detail-rows';

/**
 * 上層過濾用在只畫部分欄位的對話框（轉換、簽核可修改欄位）：上層欄位也畫在對話框裡就跟著它，改值清空下層；
 * 沒畫就用 `storedValue` 給的值；兩者都沒有時前端不知道上層，挑選框改列全部可讀記錄，存檔時由後端擋。
 */
export function useDialogParents(
  fields: () => SchemaField[], values: Record<string, unknown>, setValue: (key: string, value: unknown) => void,
  storedValue?: (key: string) => unknown,
) {
  const $q = useQuasar();
  const { t, locale } = useI18n();
  const drawn = computed(() => new Set(fields().map((f) => f.key)));
  const bound = computed(() => fields().map((field) => {
    const parent = field.reference?.parent;
    if (!parent) return { field };
    if (drawn.value.has(parent.field)) return { field, parentValue: values[parent.field] };
    if (storedValue) return { field, parentValue: storedValue(parent.field) };
    return { field: { ...field, reference: { ...field.reference!, parent: undefined, pickUrl: undefined } } };
  }));

  const watched = computed(() => [...new Set(fields().flatMap((f) => {
    const key = f.reference?.parent?.field;
    return key && drawn.value.has(key) ? [key] : [];
  }))]);
  const snapshot = () => Object.fromEntries(watched.value.map((k) => [k, JSON.stringify(values[k] ?? null)]));
  let last = snapshot();
  watch(() => JSON.stringify(snapshot()), () => {
    const now = snapshot();
    // a field that has just been drawn is not a change
    const changed = Object.keys(now).filter((k) => k in last && now[k] !== last[k]);
    last = now;
    if (!changed.length) return;
    const { patch, cleared } = clearChildren(fields(), { ...values }, changed, (f) => !f.config.readOnly);
    for (const [key, value] of Object.entries(patch)) if (drawn.value.has(key)) setValue(key, value);
    last = snapshot();
    notifyParentCleared($q.notify, cleared, locale.value, t);
  });
  return bound;
}
