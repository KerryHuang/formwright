<script setup lang="ts">
import { computed, ref, toRef } from 'vue';
import { useI18n } from 'vue-i18n';
import { useStructureExplode } from 'src/application/dynamic/queries/records-queries';
import { indentOf, levelMark, parseQty, statusKey } from 'src/domain/dynamic/structure';

// 多層展開（s4p2 K-02）：核心通用畫面，業務詞來自模組名稱與記錄標題。每列是一張卡片（任何寬度都不橫捲），
// 層次用 L1、L2… 標記，縮排最多 3 階。數量空白用表頭的底數、日期空白用今天（伺服器決定）。
const props = defineProps<{ recordId: number; moduleKey: string; structures: string[] }>();
const { t, locale } = useI18n();
const code = ref(props.structures[0] ?? '');
const qtyText = ref<string>('');
const date = ref<string>('');
const qty = computed(() => parseQty(qtyText.value) ?? null);
const qtyInvalid = computed(() => parseQty(qtyText.value) === undefined);
const open = ref(false);
const query = useStructureExplode(code, toRef(props, 'recordId'), qty, computed(() => date.value || null), computed(() => open.value && !!code.value && !qtyInvalid.value));
const result = computed(() => query.data.value);
const fmt = (n: number) => n.toLocaleString(locale.value, { maximumFractionDigits: 6 });
</script>

<template>
  <q-expansion-item
    v-model="open" class="q-mt-md" header-class="text-subtitle1" icon="account_tree" :label="t('structures.title')" data-testid="record-structures"
  >
    <div class="q-pa-sm">
      <div class="row q-col-gutter-sm q-mb-sm">
        <div class="col-12 col-sm-4">
          <q-input
            v-model="qtyText" dense outlined inputmode="decimal" :label="t('structures.qty')" :hint="result ? t('structures.qtyHint', { qty: fmt(result.qty) }) : undefined"
            :error="qtyInvalid" :error-message="t('structures.qtyInvalid')" data-testid="structures-qty"
          />
        </div>
        <div class="col-12 col-sm-4">
          <q-input v-model="date" dense outlined type="date" stack-label :label="t('structures.date')" :hint="t('structures.dateHint')" data-testid="structures-date" />
        </div>
      </div>
      <q-inner-loading :showing="query.isFetching.value" />
      <div v-if="query.error.value" class="text-negative" data-testid="structures-error">{{ (query.error.value as { message?: string }).message ?? t('structures.failed') }}</div>
      <div v-else-if="result && !result.rows.length" class="text-muted" data-testid="structures-empty">{{ t('structures.empty') }}</div>
      <q-list v-else-if="result" bordered separator class="rounded-borders" data-testid="structures-rows">
        <q-item v-for="(row, i) in result.rows" :key="i" :data-testid="`structures-row-${i}`">
          <q-item-section :style="{ paddingLeft: `${indentOf(row.level) * 16}px`, minWidth: 0 }">
            <q-item-label style="overflow-wrap: anywhere">
              <q-badge outline color="primary" class="q-mr-xs" :label="levelMark(row.level)" :aria-label="t('structures.level', { level: row.level })" />
              <router-link v-if="row.headerId" :to="`/dynamic/${moduleKey}/${row.headerId}`">{{ row.componentTitle }}</router-link>
              <span v-else>{{ row.componentTitle }}</span>
              <span v-if="row.label" class="text-caption text-muted q-ml-xs">{{ row.label }}</span>
            </q-item-label>
            <q-item-label v-if="statusKey(row.status)" caption class="text-warning" :data-testid="`structures-status-${i}`">{{ t(statusKey(row.status)!) }}</q-item-label>
          </q-item-section>
          <q-item-section side class="text-right">
            <q-item-label>{{ fmt(row.qty) }}</q-item-label>
            <q-item-label v-if="row.unit" caption>{{ row.unit }}</q-item-label>
          </q-item-section>
        </q-item>
      </q-list>
    </div>
  </q-expansion-item>
</template>
