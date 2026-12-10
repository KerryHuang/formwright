<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import type { DropTarget } from 'src/domain/dynamic/record-board';
import MoveTargetList from 'src/presentation/tasks/board/MoveTargetList.vue';

/**
 * 記錄卡片的「移到…」（階段 5 設計 §6.4，沿用任務看板的 MoveTargetList）：桌機開 q-menu，手機（390，沒有拖拉）開底部全寬對話框。
 * 不能放的欄灰掉並寫原因；目前所在的欄也不能選。
 */
const props = defineProps<{
  title: string; recordId: number; phone: boolean;
  /** 開啟選單時才算，一屏上百張卡不會每張都先算。 */
  targetsOf: () => DropTarget[];
  labelOf: (key: string) => string;
  reasonText: (target: DropTarget) => string | null;
}>();
const emit = defineEmits<{ move: [columnKey: string] }>();
const { t } = useI18n();

const open = ref(false);
const targets = computed(() => (open.value ? props.targetsOf() : []));
const reasonOf = (key: string) => {
  const x = targets.value.find((x) => x.key === key);
  return x && !x.current && !x.droppable ? props.reasonText(x) : null;
};
function pick(key: string) {
  open.value = false;
  emit('move', key);
}
</script>

<template>
  <q-btn
    flat round dense size="sm" icon="drive_file_move" class="board-card-move" :aria-label="t('recordBoard.moveToFor', { title })"
    :title="t('recordBoard.moveTo')" :aria-haspopup="phone ? 'dialog' : 'menu'" :aria-expanded="open" :data-testid="`record-card-move-${recordId}`"
    @click="phone && (open = true)"
  >
    <q-menu v-if="!phone" v-model="open" anchor="bottom right" self="top right">
      <MoveTargetList :targets="targets.map((x) => ({ ...x, reason: null }))" :label-of="labelOf" :reason-of="reasonOf" @pick="pick" @close="open = false" />
    </q-menu>
    <q-dialog v-else v-model="open" position="bottom">
      <q-card class="full-width move-sheet" data-testid="record-move-sheet">
        <q-card-section class="text-subtitle1 ellipsis-2-lines">{{ t('recordBoard.moveToFor', { title }) }}</q-card-section>
        <MoveTargetList :targets="targets.map((x) => ({ ...x, reason: null }))" :label-of="labelOf" :reason-of="reasonOf" @pick="pick" @close="open = false" />
        <q-card-actions align="right"><q-btn v-close-popup flat no-caps :label="t('dynamic.cancel')" /></q-card-actions>
      </q-card>
    </q-dialog>
  </q-btn>
</template>

<style scoped>
.board-card-move { position: absolute; top: 4px; right: 4px; z-index: 1; }
.move-sheet { max-width: 100%; }
</style>
