<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useDataFeeds, useRunDataFeed } from 'src/application/dynamic/queries/data-feed-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import type { DataFeed } from 'src/domain/dynamic/data-feed-types';
import { formatTime } from 'src/domain/ops/ops-format';
import { isForbidden } from 'src/services/api/http';

// 資料自動更新（tx1a §7.3、§11.1）：每個外部資料來源一張卡——啟用與否、上次執行時間與結果、略過原因、「立即執行」（有目標模組編輯權才有）。
// 清單只列看得到目標模組的來源；啟用與時間在政策頁（逐模組）設定。
const { t, te } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const feeds = useDataFeeds();
const run = useRunDataFeed();
const list = computed(() => feeds.data.value ?? []);
const forbidden = computed(() => isForbidden(feeds.error.value));

const RESULT_COLOR: Record<string, string> = { succeeded: 'positive', failed: 'negative', skipped: 'muted' };

const providerName = (p: string) => (te(`dataFeeds.providers.${p}`) ? t(`dataFeeds.providers.${p}`) : p);
const pickName = (p: string) => (te(`policies.choices.${p}`) ? t(`policies.choices.${p}`) : p);

async function runNow(feed: DataFeed) {
  try {
    const done = await run.mutateAsync(feed.key);
    $q.notify({ type: done.result === 'failed' ? 'warning' : 'positive', message: t(`dataFeeds.result.${done.result ?? 'succeeded'}`) });
  } catch (e) {
    notifyError(e);
  }
}
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <div v-else-if="feeds.isError.value" class="text-negative">{{ t('ops.loadFailed') }}</div>
    <div v-else-if="!feeds.data.value" class="text-muted">{{ t('designer.loading') }}</div>
    <div v-else class="column no-wrap q-gutter-y-md data-feeds-page">
      <div class="text-h6">{{ t('dataFeeds.title') }}</div>
      <div class="text-caption text-muted">{{ t('dataFeeds.hint') }}</div>
      <q-banner dense class="bg-info-soft" data-testid="data-feeds-terms">{{ t('dataFeeds.terms') }}</q-banner>
      <div v-if="!list.length" class="text-muted" data-testid="data-feeds-empty">{{ t('dataFeeds.empty') }}</div>
      <q-card v-for="feed in list" :key="feed.key" flat bordered :data-testid="`data-feed-${feed.key}`">
        <q-card-section class="column q-gutter-y-xs">
          <div class="row items-center q-gutter-sm">
            <div class="text-subtitle1 ellipsis">{{ feed.moduleName }}</div>
            <q-badge :color="feed.enabled ? 'positive' : 'muted'" :data-testid="`data-feed-enabled-${feed.key}`">
              {{ feed.enabled ? t('dataFeeds.enabled') : t('dataFeeds.disabled') }}
            </q-badge>
          </div>
          <div class="text-caption text-muted">
            {{ providerName(feed.provider) }} · {{ t('dataFeeds.schedule', { hour: feed.runHour }) }} · {{ pickName(feed.pick) }}
          </div>
        </q-card-section>
        <q-separator />
        <q-card-section class="column q-gutter-y-xs">
          <div v-if="!feed.result" class="text-muted" :data-testid="`data-feed-never-${feed.key}`">{{ t('dataFeeds.neverRun') }}</div>
          <template v-else>
            <div class="row items-center q-gutter-sm">
              <q-badge :color="RESULT_COLOR[feed.result] ?? 'muted'" :data-testid="`data-feed-result-${feed.key}`">
                {{ t(`dataFeeds.result.${feed.result}`) }}
              </q-badge>
              <span class="text-caption">{{ t('dataFeeds.lastRun', { time: formatTime(feed.lastStartedUtc) }) }}</span>
            </div>
            <div :data-testid="`data-feed-counts-${feed.key}`">{{ t('dataFeeds.counts', { written: feed.written, skipped: feed.skipped }) }}</div>
            <div v-if="feed.error" class="text-negative wrap-anywhere" :data-testid="`data-feed-error-${feed.key}`">{{ feed.error }}</div>
            <div v-if="feed.consecutiveFailures > 1" class="text-caption text-negative">
              {{ t('dataFeeds.consecutive', { n: feed.consecutiveFailures }) }}
            </div>
            <ul v-if="feed.skipReasons.length" class="q-my-none q-pl-md text-caption wrap-anywhere" :data-testid="`data-feed-reasons-${feed.key}`">
              <li v-for="(r, i) in feed.skipReasons" :key="i">{{ r }}</li>
            </ul>
            <div v-if="feed.skipped > feed.skipReasons.length" class="text-caption text-muted">
              {{ t('dataFeeds.moreReasons', { n: feed.skipped - feed.skipReasons.length }) }}
            </div>
          </template>
        </q-card-section>
        <q-card-actions v-if="feed.canRun" align="right">
          <q-btn
            flat no-caps color="primary" icon="play_arrow" :label="t('dataFeeds.runNow')" :loading="run.isPending.value && run.variables.value === feed.key"
            :disable="run.isPending.value" :data-testid="`data-feed-run-${feed.key}`" @click="runNow(feed)"
          />
        </q-card-actions>
      </q-card>
    </div>
  </q-page>
</template>

<style scoped>
.data-feeds-page {
  max-width: 900px;
}
.wrap-anywhere {
  overflow-wrap: anywhere;
}
</style>
