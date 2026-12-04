<script setup lang="ts">
/** 手機版的記錄卡片（列表頁與反向關聯分頁共用）：標題列放標題與流程狀態，下面是欄名與值。各處的 testid 由呼叫端指定。 */
import StatusChip from 'src/presentation/dynamic/components/StatusChip.vue';
import UrlValue from 'src/presentation/dynamic/components/UrlValue.vue';
import type { CardColumn } from 'src/presentation/dynamic/list/field-column';

defineProps<{
  title: string;
  codeTitle: boolean;
  status: { label: string; color?: string | undefined } | undefined;
  columns: CardColumn[];
  /** 值要顯示成連結的欄名。 */
  urlColumns: Set<string>;
  testid: string;
  headerTestid: string;
  titleTestid?: string;
  statusTestid?: string;
  fieldsTestid: string;
}>();
const emit = defineEmits<{ open: [] }>();
</script>

<template>
  <q-card
    flat bordered class="cursor-pointer card-clickable" tabindex="0" role="link" :aria-label="title" :data-testid="testid"
    @click="emit('open')" @keydown.enter.self.prevent="emit('open')" @keydown.space.self.prevent="emit('open')"
  >
    <q-card-section class="row items-start no-wrap q-gutter-x-sm q-py-sm" :data-testid="headerTestid">
      <div class="col text-subtitle2" :class="{ code: codeTitle }" style="min-width: 0; overflow-wrap: anywhere" :data-testid="titleTestid">{{ title }}</div>
      <!-- 狀態文字可能很長：限寬、可縮小、可斷行，不把卡片撐出畫面 -->
      <div v-if="status" style="max-width: 50%; min-width: 0; overflow-wrap: anywhere" :data-testid="statusTestid">
        <StatusChip v-bind="status" />
      </div>
    </q-card-section>
    <q-list dense :data-testid="fieldsTestid">
      <q-item v-for="c in columns" :key="c.name">
        <q-item-section>
          <q-item-label caption>{{ c.label }}</q-item-label>
          <q-item-label :class="c.classes" style="overflow-wrap: anywhere">
            <UrlValue v-if="urlColumns.has(c.name)" :value="c.value" />
            <template v-else>{{ c.value }}</template>
          </q-item-label>
        </q-item-section>
      </q-item>
    </q-list>
  </q-card>
</template>
