<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRecordAmendments } from 'src/application/dynamic/queries/records-queries';
import type { AmendmentFieldText, RecordAmendment } from 'src/domain/dynamic/types';
import { formatLocalMinute } from 'src/presentation/format-minute';

/** 變更紀錄區塊（s2f §4.7）：每次變更一張卡片，依序號由舊到新；各寬度都用卡片，不用會橫捲的表格。 */
const props = defineProps<{ recordId: number }>();
const { t, locale } = useI18n();
const recordId = computed(() => props.recordId);
const query = useRecordAmendments(recordId, locale, ref(true));
const items = computed(() => [...(query.data.value ?? [])].sort((a, b) => a.seq - b.seq));

const timeText = (s: string | null) => (s ? formatLocalMinute(s) : '');
const change = (f: AmendmentFieldText) => (f.masked ? t('dynamic.amend.masked') : `${f.oldText ?? ''} → ${f.newText ?? ''}`);
const empty = (a: RecordAmendment) => !!a.closedTime && (!a.diff || (!a.diff.header.length && !a.diff.lines.length));
</script>

<template>
  <q-card flat bordered class="q-mt-md" data-testid="record-amendments">
    <q-card-section class="text-subtitle1">{{ t('dynamic.amend.title') }}</q-card-section>
    <div v-if="query.isError.value" class="q-px-md q-pb-md text-negative">{{ t('dynamic.loadFailed') }}</div>
    <div v-else class="q-px-md q-pb-md column no-wrap q-gutter-y-sm">
      <q-card v-for="a in items" :key="a.seq" flat bordered data-testid="amendment-card">
        <q-card-section class="q-py-sm" style="overflow-wrap: anywhere">
          <div class="row items-center q-gutter-x-sm">
            <span class="text-weight-medium" data-testid="amendment-title">{{ t('dynamic.amend.card', { n: a.seq }) }}</span>
            <q-badge v-if="!a.closedTime" outline color="accent" :label="t('dynamic.amend.open')" />
            <q-badge v-else-if="a.closedByCancel" outline color="muted" :label="t('dynamic.amend.cancelledEnd')" />
          </div>
          <div v-if="a.reason">{{ t('dynamic.amend.reasonBanner', { reason: a.reason }) }}</div>
          <div class="text-caption text-muted">{{ t('dynamic.amend.opened', { user: a.openedUserName, time: timeText(a.openedTime) }) }}</div>
          <div v-if="a.closedTime && !a.closedByCancel" class="text-caption text-muted">
            {{ t('dynamic.amend.closed', { user: a.closedUserName ?? '', time: timeText(a.closedTime) }) }}
          </div>
          <template v-if="a.diff">
            <div v-if="a.diff.header.length" class="q-mt-xs">
              <div class="text-caption text-muted">{{ t('dynamic.amend.header') }}</div>
              <div v-for="f in a.diff.header" :key="f.fieldKey">{{ f.fieldLabel }}：{{ change(f) }}</div>
            </div>
            <div v-for="l in a.diff.lines" :key="`${l.moduleKey}-${l.rowId}`" class="q-mt-xs" :data-testid="`amendment-line-${l.kind}`">
              <div>
                <span class="text-weight-medium">{{ l.title || `#${l.seq}` }}</span>
                <q-badge v-if="l.kind === 'added'" outline color="positive" class="q-ml-xs" :label="t('dynamic.amend.added')" />
                <q-badge v-else-if="l.kind === 'removed'" outline color="negative" class="q-ml-xs" :label="t('dynamic.amend.removed')" />
              </div>
              <div v-for="f in l.fields" :key="f.fieldKey" class="q-pl-md">{{ f.fieldLabel }}：{{ change(f) }}</div>
            </div>
            <div v-if="a.diff.notifyGroupsEmpty" class="text-caption text-warning q-mt-xs" data-testid="amendment-groups-empty">
              {{ t('dynamic.amend.groupsEmpty') }}
            </div>
          </template>
          <div v-if="empty(a)" class="text-caption text-muted q-mt-xs">{{ t('dynamic.amend.noChanges') }}</div>
        </q-card-section>
      </q-card>
    </div>
  </q-card>
</template>
