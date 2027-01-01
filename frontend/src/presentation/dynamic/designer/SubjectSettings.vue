<script setup lang="ts">
import { useQueries } from '@tanstack/vue-query';
import { useQuasar } from 'quasar';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useDeniedKey } from 'src/application/dynamic/queries/denied-queries';
import { useDesignerMutation } from 'src/application/dynamic/queries/modules-queries';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { DesignerBlock, DesignerField } from 'src/domain/dynamic/types';
import { notifyApiError } from 'src/presentation/dynamic/designer/api-error';
import { departmentCandidates, personCandidates, subjectTargetKeys, type SubjectTargets } from 'src/presentation/dynamic/designer/subject-fields';
import { dynamicApi } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';

/**
 * 「資料範圍依據」：記錄屬於誰（人員）與哪個部門。本部門、本部門含下級與篩選「是我」都靠它。
 * 改了立即影響所有人看得到什麼，所以存前要確認；只有「權限設定」持有者能改，其他人唯讀。
 * 候選只是前端先列出可能成立的欄位，最終由後端驗證，錯誤照後端訊息顯示。
 */
const props = defineProps<{
  moduleKey: string;
  blocks: DesignerBlock[];
  personFieldId?: number | null;
  departmentFieldId?: number | null;
  canEdit: boolean;
}>();
const { t, locale } = useI18n();
const $q = useQuasar();

const person = ref<number | null>(props.personFieldId ?? null);
const department = ref<number | null>(props.departmentFieldId ?? null);
watch(() => [props.personFieldId, props.departmentFieldId], () => {
  person.value = props.personFieldId ?? null;
  department.value = props.departmentFieldId ?? null;
});
const dirty = computed(() => person.value !== (props.personFieldId ?? null) || department.value !== (props.departmentFieldId ?? null));

/** 已存的值之後被停用或不再成立時仍列出並標「已停用」，只能維持、不能新選。 */
function optionsOf(candidates: DesignerField[], current: number | null | undefined) {
  const opts = candidates.map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value), disable: false }));
  if (current != null && !opts.some((o) => o.value === current)) {
    const f = props.blocks.flatMap((b) => b.fields).find((x) => x.id === current);
    opts.push({ value: current, label: `${f ? resolveI18n(f.label, locale.value) : `#${current}`}${t('designer.subject.inactiveMark')}`, disable: true });
  }
  return opts;
}
// 參照欄位指向的模組要載入明細才知道它的人員依據是不是使用者欄位；載入中或失敗就不列（fail closed）。key 與 useModuleDetail 共用快取
const targetKeys = computed(() => subjectTargetKeys(props.blocks, props.moduleKey));
const isDenied = useDeniedKey();
const targetQueries = useQueries({
  queries: computed(() => targetKeys.value.map((key) => ({ queryKey: ['module', key], queryFn: () => dynamicApi.getModule(key), retry: false }))),
});
const targets = computed<SubjectTargets>(() => Object.fromEntries(targetKeys.value.map((key, i) => [key, isDenied(['module', key]) ? undefined : targetQueries.value[i]?.data])));
const personOptions = computed(() => optionsOf(personCandidates(props.blocks, props.moduleKey, targets.value), props.personFieldId));
const departmentOptions = computed(() => optionsOf(departmentCandidates(props.blocks), props.departmentFieldId));

const confirmOpen = ref(false);
const save = useDesignerMutation(
  () => dynamicApi.setModuleSubject(props.moduleKey, { personFieldId: person.value, departmentFieldId: department.value }),
  () => props.moduleKey,
);
function submit() {
  save.mutate(undefined, {
    onSuccess: () => {
      confirmOpen.value = false;
      $q.notify({ type: 'positive', message: t('designer.subject.saved') });
    },
    onError: (e) => {
      confirmOpen.value = false;
      notifyApiError((o) => $q.notify(o), e as unknown as ApiError, [], t('designer.saveFailed'));
    },
  });
}
</script>

<template>
  <div class="q-mt-md" data-testid="subject-settings">
    <div class="text-subtitle2">{{ t('designer.subject.title') }}</div>
    <div class="text-caption text-muted q-mb-sm">{{ t('designer.subject.hint') }}</div>
    <div class="row items-start q-col-gutter-md">
      <div class="col-12 col-sm-6 col-md-4">
        <q-select
          v-model="person" :options="personOptions" :label="t('designer.subject.person')" :disable="!canEdit" emit-value map-options clearable
          outlined dense data-testid="subject-person"
        />
      </div>
      <div class="col-12 col-sm-6 col-md-4">
        <q-select
          v-model="department" :options="departmentOptions" :label="t('designer.subject.department')" :disable="!canEdit" emit-value map-options clearable
          outlined dense data-testid="subject-department"
        />
      </div>
      <div v-if="canEdit" class="col-12 col-md-auto">
        <q-btn color="primary" no-caps :label="t('designer.save')" :disable="!dirty" :loading="save.isPending.value" data-testid="subject-save" @click="confirmOpen = true" />
      </div>
    </div>
    <div v-if="!canEdit" class="text-caption text-muted q-mt-xs" data-testid="subject-readonly">{{ t('designer.subject.readonly') }}</div>
    <q-dialog v-model="confirmOpen" persistent>
      <q-card style="min-width: min(26rem, 90vw)" data-testid="subject-confirm">
        <q-card-section class="text-subtitle1">{{ t('designer.subject.confirmTitle') }}</q-card-section>
        <q-card-section class="text-body2">{{ t('designer.subject.impact') }}</q-card-section>
        <q-card-actions align="right">
          <q-btn flat no-caps :label="t('dynamic.cancel')" data-testid="subject-confirm-cancel" @click="confirmOpen = false" />
          <q-btn color="primary" no-caps :label="t('designer.save')" :loading="save.isPending.value" data-testid="subject-confirm-ok" @click="submit" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </div>
</template>
