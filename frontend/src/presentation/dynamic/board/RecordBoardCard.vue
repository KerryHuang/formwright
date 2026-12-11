<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import type { DropTarget, RecordBoardCard } from 'src/domain/dynamic/record-board';
import type { SchemaField } from 'src/domain/dynamic/types';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { fieldColumn } from 'src/presentation/dynamic/list/field-column';
import { optionColor } from './board-text';
import RecordMoveMenu from './RecordMoveMenu.vue';

/**
 * 記錄看板的卡片（階段 5 設計 §6）：標題＋卡片欄位（值的格式與遮罩同清單），左緣用顏色欄位的選項顏色。
 * 點卡片開記錄；能移動的卡片右上角有「移到…」，桌機可拖（手機沒有拖拉，只用「移到…」）。
 */
const props = defineProps<{
  card: RecordBoardCard; fields: readonly SchemaField[]; colorField?: SchemaField; movable: boolean; phone: boolean; dragging?: boolean;
  targetsOf: () => DropTarget[]; labelOf: (key: string) => string; reasonText: (target: DropTarget) => string | null;
}>();
const emit = defineEmits<{ open: [id: number]; move: [columnKey: string]; dragStart: [event: PointerEvent] }>();
const { t, locale } = useI18n();

const rows = computed(() => props.fields.map((f) => {
  const col = fieldColumn(f, t, locale.value);
  const raw = typeof col.field === 'function' ? col.field(props.card.record) : undefined;
  return { key: f.key, label: resolveI18n(f.label, locale.value), value: raw === undefined || raw === null ? '' : String(raw) };
}).filter((x) => x.value !== ''));
const stripe = computed(() => {
  const f = props.colorField;
  const value = f ? props.card.record.values[f.key] : undefined;
  return f && value ? optionColor(f.options.find((o) => o.value === value)?.color) : undefined;
});
function onPointerDown(e: PointerEvent) {
  if (!props.movable || (e.target as Element | null)?.closest('.board-card-move')) return;
  emit('dragStart', e);
}
</script>

<template>
  <div
    class="record-card q-pa-sm rounded-borders" :class="{ 'is-locked': !movable, 'is-dragging': dragging, 'has-stripe': !!stripe }"
    :style="stripe ? { borderLeftColor: stripe } : undefined" :data-testid="`record-card-${card.record.id}`" @pointerdown="onPointerDown"
  >
    <div class="text-body2" :class="{ 'record-card-head': movable }">
      <button type="button" class="record-card-open" :data-testid="`record-card-open-${card.record.id}`" @click="emit('open', card.record.id)">
        <span class="record-card-title" data-testid="record-card-title">{{ card.record.title }}</span>
      </button>
    </div>
    <RecordMoveMenu
      v-if="movable" :title="card.record.title" :record-id="card.record.id" :phone="phone" :targets-of="targetsOf" :label-of="labelOf"
      :reason-text="reasonText" @move="emit('move', $event)"
    />
    <dl v-if="rows.length" class="record-card-fields text-caption q-mt-xs q-mb-none" data-testid="record-card-fields">
      <template v-for="r in rows" :key="r.key">
        <dt class="text-muted">{{ r.label }}</dt>
        <dd class="q-ma-none">{{ r.value }}</dd>
      </template>
    </dl>
  </div>
</template>

<style scoped>
.record-card {
  position: relative;
  user-select: none;
  -webkit-touch-callout: none;
  border: 1px solid var(--t-border);
  background: var(--t-panel);
}
.record-card.has-stripe { border-left-width: 4px; }
.record-card:has(.record-card-open:focus-visible) { outline: 2px solid var(--t-primary); outline-offset: 1px; }
.record-card-open {
  display: block;
  width: 100%;
  padding: 0;
  border: 0;
  background: none;
  color: inherit;
  font: inherit;
  text-align: left;
  cursor: pointer;
}
.record-card.is-locked:active, .record-card.is-locked:active .record-card-open { cursor: not-allowed; }
.record-card.is-dragging { opacity: 0.45; }
/* 右上角的「移到…」鈕是絕對定位：標題列要讓出它的寬，也至少要和它一樣高，只有一行標題的短卡片才包得住它 */
.record-card-head { padding-right: 28px; min-height: 24px; }
/* 觸控裝置的圓鈕放大到 44px（quasar-bridge.css） */
@media (pointer: coarse) {
  .record-card-head { padding-right: 44px; min-height: 40px; }
}
.record-card-open:focus-visible { outline: none; }
.record-card-open::after { content: ''; position: absolute; inset: 0; }
.record-card-title {
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
  overflow-wrap: anywhere;
}
.record-card-fields { display: grid; grid-template-columns: auto minmax(0, 1fr); column-gap: 8px; row-gap: 2px; }
.record-card-fields dd { overflow-wrap: anywhere; }
</style>
