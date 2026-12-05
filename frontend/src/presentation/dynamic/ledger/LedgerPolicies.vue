<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { useSaveLedgerPoliciesMutation } from 'src/application/dynamic/queries/ledger-queries';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import type { GuardSeverity, LedgerConfig, LedgerPoliciesBody } from 'src/domain/dynamic/events-ledger';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';

/** 餘額與佔用的政策值（s2g4 C-06）：結構由積木包宣告，這裡只開關排除條件、改守衛等級；改了就存。 */
const props = defineProps<{ moduleKey: string; ledger: LedgerConfig; readonly: boolean }>();
const { t, locale } = useI18n({ useScope: 'global' });
const $q = useQuasar();
const notifyError = useNotifyError();
const save = useSaveLedgerPoliciesMutation(() => props.moduleKey);

const excludes = computed(() => props.ledger.balance?.exclude ?? []);
const guard = computed(() => props.ledger.allocation?.guard.severity);
const severityOptions = computed(() => [
  { value: 'warn', label: t('ledger.guardWarn') },
  { value: 'block', label: t('ledger.guardBlock') },
]);

function submit(body: LedgerPoliciesBody) {
  save.mutate(body, {
    onSuccess: () => $q.notify({ type: 'positive', message: t('ledger.policiesSaved') }),
    onError: (e) => notifyError(e, t('designer.saveFailed')),
  });
}
</script>

<template>
  <div v-if="ledger.balance || ledger.allocation" class="column q-gutter-y-sm" data-testid="ledger-policies">
    <div class="text-subtitle1">{{ t('ledger.policies') }}</div>
    <template v-if="ledger.balance">
      <div class="text-caption text-muted">{{ t('ledger.balanceHint') }}</div>
      <div v-if="!excludes.length" class="text-muted">{{ t('ledger.noExclude') }}</div>
      <q-toggle
        v-for="x in excludes" :key="x.code" :model-value="x.active" :label="resolveI18n(x.name, locale)"
        :disable="readonly || save.isPending.value" :data-testid="`ledger-exclude-${x.code}`"
        @update:model-value="(v: boolean) => submit({ excludeActive: { [x.code]: v } })"
      />
    </template>
    <template v-if="ledger.allocation">
      <div class="text-caption text-muted">{{ t('ledger.allocationHint') }}</div>
      <q-select
        :model-value="guard" :options="severityOptions" :label="t('ledger.guardSeverity')" :hint="t('ledger.guardSeverityHint')"
        :disable="readonly || save.isPending.value" emit-value map-options outlined dense data-testid="ledger-guard-severity"
        @update:model-value="(v: GuardSeverity) => submit({ guardSeverity: v })"
      />
    </template>
  </div>
</template>
