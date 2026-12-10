<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { columnOf, dropTarget, type DropTarget, type RecordBoard, type RecordBoardCard, type RecordBoardColumn } from 'src/domain/dynamic/record-board';
import type { ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { useCardDrag } from 'src/presentation/tasks/board/use-card-drag';
import { columnLabel, dropReasonText, optionColor } from './board-text';
import RecordBoardCardView from './RecordBoardCard.vue';

/**
 * 記錄看板（階段 5 設計 §6）：欄寬固定 280px，欄多時在看板區內橫捲，頁面本身不橫捲。
 * 哪些欄能放下照後端回的 droppable 與 transitions（D-04）；拖拉中能放的欄虛線外框、不能放的欄淡紅底並寫原因，淺深色都靠 theme token。
 * 手機（phone）不拖拉，卡片用「移到…」。放下或選了欄只 emit move，送出與錯誤處理在頁面。
 */
const props = defineProps<{ schema: ModuleSchema; board: RecordBoard; phone: boolean; loadingColumns: ReadonlySet<string> }>();
const emit = defineEmits<{ open: [id: number]; move: [card: RecordBoardCard, fromKey: string, toKey: string]; loadMore: [columnKey: string] }>();
const { t, locale } = useI18n();

const fieldsById = computed(() => new Map(props.schema.blocks.flatMap((b) => b.fields).map((f) => [f.id, f] as const)));
const cardFields = computed(() => props.board.cardFields.map((id) => fieldsById.value.get(id)).filter((f): f is SchemaField => !!f));
const colorField = computed(() => (props.board.colorBy ? fieldsById.value.get(props.board.colorBy) : undefined));
const groupField = computed(() => fieldsById.value.get(props.board.groupBy));

const labelOf = (key: string) => {
  const c = props.board.columns.find((x) => x.key === key);
  return c ? columnLabel(c, t) : key;
};
const reasonText = (x: DropTarget) => dropReasonText(x, t);
const movable = (card: RecordBoardCard, column: RecordBoardColumn) => props.board.canEdit && card.canMove && column.kind !== 'other';
const targetsOf = (card: RecordBoardCard, fromKey: string) => () =>
  props.board.columns.map((c) => dropTarget(card, fromKey, c, props.board.transitions));

const root = ref<HTMLElement | null>(null);
const drag = useCardDrag({
  enabled: () => !props.phone && props.board.canEdit,
  touchRoot: root,
  onDrop: (cardId, key) => {
    const from = columnOf(props.board, cardId);
    const card = props.board.columns.flatMap((c) => c.cards).find((c) => c.record.id === cardId);
    if (card && from && from !== key) emit('move', card, from, key);
  },
});
/** 拖拉中每一欄能不能放：只在開始拖時算一次，指標移動只改 over。 */
const dragging = computed(() => {
  const s = drag.state.value;
  if (!s) return null;
  const from = columnOf(props.board, s.cardId);
  const card = props.board.columns.flatMap((c) => c.cards).find((c) => c.record.id === s.cardId);
  if (!from || !card) return null;
  return { cardId: s.cardId, targets: new Map(props.board.columns.map((c) => [c.key, dropTarget(card, from, c, props.board.transitions)] as const)) };
});
/** 手機（390）一次一欄全寬，上方欄名頁籤切欄（§6.8）；選的欄不在了（換設定、重新查詢）就回第一欄。 */
const activeKey = ref<string>();
const shownColumns = computed(() => {
  if (!props.phone) return props.board.columns;
  const active = props.board.columns.find((c) => c.key === activeKey.value) ?? props.board.columns[0];
  return active ? [active] : [];
});
const dropOf = (key: string) => {
  const x = dragging.value?.targets.get(key);
  return x && !x.current ? x : null;
};
</script>

<template>
  <div class="column no-wrap record-board-wrap" :aria-label="t('recordBoard.region', { name: resolveI18n(schema.name, locale) })" role="region" data-testid="record-board">
    <div v-if="board.truncated && board.truncatedMessage" class="text-warning q-mb-sm" data-testid="record-board-truncated">{{ board.truncatedMessage }}</div>
    <div v-if="board.canEdit && !phone && groupField" class="text-caption text-muted q-mb-xs" data-testid="record-board-hint">
      {{ t('recordBoard.dragHint', { field: resolveI18n(groupField.label, locale) }) }}
    </div>
    <q-tabs
      v-if="phone && board.columns.length" :model-value="shownColumns[0]?.key" dense no-caps outside-arrows mobile-arrows align="left" active-color="primary"
      class="q-mb-sm" data-testid="record-board-tabs" @update:model-value="(k: string) => (activeKey = k)"
    >
      <q-tab v-for="c in board.columns" :key="c.key" :name="c.key" :data-testid="`record-board-tab-${c.key}`">
        <span class="row items-center no-wrap" style="gap: 4px">{{ labelOf(c.key) }}<q-badge color="primary" rounded :label="c.total" /></span>
      </q-tab>
    </q-tabs>
    <div ref="root" class="record-board" :class="{ 'is-phone': phone }" data-testid="record-board-columns">
      <section
        v-for="c in shownColumns" :key="c.key" class="record-board-column column no-wrap rounded-borders"
        :class="{ 'drop-ok': dropOf(c.key)?.droppable, 'drop-blocked': dropOf(c.key) && !dropOf(c.key)!.droppable, 'drop-over': drag.state.value?.overKey === c.key }"
        :data-board-column="c.key" :data-testid="`record-board-column-${c.key}`" :aria-label="labelOf(c.key)"
      >
        <header class="row items-center no-wrap q-pa-sm record-board-column__head" :style="optionColor(c.color) ? { borderTopColor: optionColor(c.color) } : undefined">
          <div class="text-subtitle2 ellipsis col" :class="{ 'text-muted': c.kind !== 'value' }" data-testid="record-board-column-label">{{ labelOf(c.key) }}</div>
          <q-badge v-if="c.inactive" outline color="secondary" class="q-mr-xs" :label="t('recordBoard.column.inactive')" />
          <q-badge color="primary" rounded role="img" :label="c.total" :aria-label="t('recordBoard.column.total', { n: c.total })" data-testid="record-board-column-total" />
        </header>
        <div v-if="c.kind === 'other'" class="text-caption text-muted q-px-sm q-pb-xs">{{ t('recordBoard.column.otherHint') }}</div>
        <div v-if="dropOf(c.key) && !dropOf(c.key)!.droppable" class="drop-reason text-caption q-px-sm q-pb-xs" aria-hidden="true" data-testid="record-board-drop-reason">
          {{ reasonText(dropOf(c.key)!) }}
        </div>
        <div class="record-board-cards q-px-sm q-pb-sm">
          <div v-if="!c.cards.length" class="text-caption text-muted q-pa-sm" data-testid="record-board-column-empty">{{ t('recordBoard.column.empty') }}</div>
          <RecordBoardCardView
            v-for="card in c.cards" :key="card.record.id" :card="card" :fields="cardFields" :color-field="colorField" :movable="movable(card, c)" :phone="phone"
            :dragging="dragging?.cardId === card.record.id" :targets-of="targetsOf(card, c.key)" :label-of="labelOf" :reason-text="reasonText"
            @open="emit('open', $event)" @move="(key) => emit('move', card, c.key, key)" @drag-start="(e) => drag.start(e, card.record.id)"
          />
          <q-btn
            v-if="c.next" flat dense no-caps color="primary" :label="t('recordBoard.loadMore')" :loading="loadingColumns.has(c.key)"
            :data-testid="`record-board-load-more-${c.key}`" @click="emit('loadMore', c.key)"
          />
        </div>
      </section>
    </div>
  </div>
</template>

<style scoped>
.record-board-wrap { min-width: 0; max-width: 100%; }
/* 欄寬 280px（畫面呈現，§6.2）；欄多時只在看板區內橫捲，頁面不橫捲 */
.record-board { display: flex; flex-wrap: nowrap; gap: 12px; overflow-x: auto; align-items: flex-start; padding-bottom: 8px; max-width: 100%; }
.record-board-column { flex: 0 0 280px; width: 280px; border: 1px solid var(--t-border); background: var(--t-bg); }
.record-board.is-phone .record-board-column { flex: 1 1 100%; width: auto; min-width: 0; }
.record-board-column__head { border-top: 3px solid transparent; border-top-left-radius: inherit; border-top-right-radius: inherit; }
.record-board-column.drop-ok { border-style: dashed; border-color: var(--t-primary); }
.record-board-column.drop-ok.drop-over { background: var(--t-info-soft); border-style: solid; }
.record-board-column.drop-blocked { background: var(--t-negative-soft); border-style: dashed; border-color: var(--q-negative); cursor: not-allowed; }
.drop-reason { color: var(--q-negative); }
.record-board-cards { display: flex; flex-direction: column; flex-wrap: nowrap; gap: 8px; }
</style>
