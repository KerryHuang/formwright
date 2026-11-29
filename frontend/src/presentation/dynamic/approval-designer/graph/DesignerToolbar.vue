<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';

// 設計頁工具列（§10.2）：唯讀者只有「全圖」、節點清單、試算；手機只留圖示。
// 平板（`compact`）的次要按鈕（全圖、節點清單、試算、流程屬性、驗證）也只留圖示加滑鼠提示，儲存草稿與發布保留文字：820 寬英文版全部帶字時流程名稱被擠到只剩一個字。
// 結構編輯（fg3e）：整理排版與刪除只在 `structure`（平板以上、有編輯權）時出現，手機與唯讀不顯示（§10.5、U62）。
// 手機觸控（`collapsed`）：按鈕至少 44px，一列放不下；可編輯時列上只留錯誤數、儲存草稿、發布與「更多」，其餘收進「更多」選單。唯讀的按鈕少，不收合。
// 捨棄草稿只在「已發布過、而且有草稿」時出現；只有草稿、從未發布的流程沒有版本可回，改在更多選單提供「刪除流程」（U64）。
const props = defineProps<{
  readonly: boolean; phone: boolean; showFlowProps: boolean; undoable: boolean; redoable: boolean; dirty: boolean; busy: boolean;
  errorCount: number; canDiscard: boolean; canDelete: boolean; listOpen?: boolean; trialOpen?: boolean; structure?: boolean; removable?: boolean; compact?: boolean; collapsed?: boolean;
}>();
const emit = defineEmits<{ fit: []; flowProps: []; undo: []; redo: []; validate: []; save: []; publish: []; discard: []; deleteFlow: []; issues: []; nodeList: []; trial: []; relayout: []; remove: [] }>();
const { t } = useI18n();
const short = computed(() => props.phone || props.compact);
/** 只有圖示時給滑鼠提示（觸控與讀屏用 aria-label）。 */
const tip = (key: string) => (short.value ? t(key) : undefined);
const folded = computed(() => props.collapsed && !props.readonly);
/** 收合時列在「更多」選單裡的操作；testid 和列上的按鈕相同（同一時間只出現一處）。 */
const foldedItems = computed(() => (folded.value ? [
  { testid: 'tb-fit', icon: 'fit_screen', label: 'fit', run: () => emit('fit') },
  { testid: 'tb-nodelist', icon: 'format_list_numbered', label: 'nodeList', pressed: !!props.listOpen, run: () => emit('nodeList') },
  { testid: 'tb-trial', icon: 'play_circle_outline', label: 'trial', pressed: !!props.trialOpen, run: () => emit('trial') },
  ...(props.showFlowProps ? [{ testid: 'tb-flow-props', icon: 'tune', label: 'flowProps', run: () => emit('flowProps') }] : []),
  { testid: 'tb-undo', icon: 'undo', label: 'undo', disable: !props.undoable, run: () => emit('undo') },
  { testid: 'tb-redo', icon: 'redo', label: 'redo', disable: !props.redoable, run: () => emit('redo') },
  { testid: 'tb-validate', icon: 'rule', label: 'validate', disable: props.busy, run: () => emit('validate') },
] : []));
</script>

<template>
  <div class="row items-center no-wrap q-gutter-x-xs de-toolbar" :class="{ 'de-toolbar--collapsed': folded }" role="toolbar" :aria-label="t('approval.designer.graph.title')" data-testid="de-toolbar">
    <q-btn v-if="!folded" flat dense no-caps icon="fit_screen" :label="short ? undefined : t('approval.designer.graph.fit')" :title="tip('approval.designer.graph.fit')" :aria-label="t('approval.designer.graph.fit')" data-testid="tb-fit" @click="emit('fit')" />
    <q-btn
      v-if="!folded" flat dense no-caps icon="format_list_numbered" :label="short ? undefined : t('approval.designer.graph.nodeList')" :title="tip('approval.designer.graph.nodeList')" :aria-label="t('approval.designer.graph.nodeList')" :aria-pressed="listOpen ? 'true' : 'false'"
      :style="listOpen ? { background: 'var(--t-selected-bg)' } : undefined" data-testid="tb-nodelist" @click="emit('nodeList')"
    />
    <q-btn
      v-if="!folded" flat dense no-caps icon="play_circle_outline" :label="short ? undefined : t('approval.designer.graph.trial')" :title="tip('approval.designer.graph.trial')" :aria-label="t('approval.designer.graph.trial')" :aria-pressed="trialOpen ? 'true' : 'false'"
      :style="trialOpen ? { background: 'var(--t-selected-bg)' } : undefined" data-testid="tb-trial" @click="emit('trial')"
    />
    <slot name="after-fit" />
    <q-btn
      v-if="showFlowProps && !folded" flat dense no-caps icon="tune" :label="short ? undefined : t('approval.designer.graph.flowProps')" :title="tip('approval.designer.graph.flowProps')" :aria-label="t('approval.designer.graph.flowProps')"
      data-testid="tb-flow-props" @click="emit('flowProps')"
    />
    <template v-if="!readonly">
      <q-btn v-if="!folded" flat dense round icon="undo" :disable="!undoable" :aria-label="t('approval.designer.graph.undo')" data-testid="tb-undo" @click="emit('undo')" />
      <q-btn v-if="!folded" flat dense round icon="redo" :disable="!redoable" :aria-label="t('approval.designer.graph.redo')" data-testid="tb-redo" @click="emit('redo')" />
      <template v-if="structure">
        <q-btn flat dense round icon="delete_outline" :disable="!removable" :aria-label="t('approval.designer.graph.remove')" :title="t('approval.designer.graph.remove')" data-testid="tb-remove" @click="emit('remove')" />
        <q-btn flat dense round icon="account_tree" :aria-label="t('approval.designer.graph.relayout')" :title="t('approval.designer.graph.relayout')" data-testid="tb-relayout" @click="emit('relayout')" />
      </template>
      <q-btn v-if="!folded" flat dense no-caps icon="rule" :label="short ? undefined : t('approval.designer.graph.validate')" :title="tip('approval.designer.graph.validate')" :aria-label="t('approval.designer.graph.validate')" :disable="busy" data-testid="tb-validate" @click="emit('validate')" />
      <q-btn
        v-if="errorCount > 0" flat dense no-caps color="negative" icon="error" :label="String(errorCount)" :aria-label="t('approval.designer.graph.errorsBadge', { n: errorCount })"
        data-testid="tb-errors" @click="emit('issues')"
      />
      <q-btn
        :flat="!dirty" :unelevated="dirty" dense no-caps :color="dirty ? 'primary' : undefined" icon="save" :label="phone ? undefined : t('approval.designer.graph.saveDraft')"
        :aria-label="t('approval.designer.graph.saveDraft')" :disable="busy" data-testid="tb-save" @click="emit('save')"
      />
      <q-btn unelevated dense no-caps color="primary" icon="publish" :label="phone ? undefined : t('approval.designer.graph.publish')" :aria-label="t('approval.designer.graph.publish')" :disable="busy" data-testid="tb-publish" @click="emit('publish')" />
      <q-btn v-if="folded || canDiscard || canDelete" flat dense round icon="more_vert" :aria-label="t('approval.designer.graph.moreActions')" data-testid="tb-more">
        <q-menu>
          <q-list dense :class="{ 'de-folded-menu': folded }">
            <q-item
              v-for="item in foldedItems" :key="item.testid" v-close-popup clickable :disable="item.disable" :active="item.pressed"
              v-bind="item.pressed === undefined ? {} : { role: 'button', 'aria-pressed': item.pressed ? 'true' : 'false' }" :data-testid="item.testid" @click="item.run()"
            >
              <q-item-section avatar><q-icon :name="item.icon" /></q-item-section>
              <q-item-section>{{ t(`approval.designer.graph.${item.label}`) }}</q-item-section>
            </q-item>
            <q-separator v-if="foldedItems.length && (canDiscard || canDelete)" />
            <q-item v-if="canDiscard" v-close-popup clickable data-testid="tb-discard" @click="emit('discard')"><q-item-section>{{ t('approval.designer.graph.discard') }}</q-item-section></q-item>
            <q-item v-if="canDelete" v-close-popup clickable data-testid="tb-delete" @click="emit('deleteFlow')"><q-item-section class="text-negative">{{ t('approval.designer.graph.deleteFlow') }}</q-item-section></q-item>
          </q-list>
        </q-menu>
      </q-btn>
    </template>
    <slot />
  </div>
</template>

<style scoped>
/* 收合只用在手機觸控：圖示按鈕沒有文字，寬度也要撐到 44px（高度由主題的觸控規則給） */
.de-toolbar--collapsed .q-btn { min-width: 44px; min-height: 44px; }
/* 收合時的「更多」選單用手指點：dense 清單的列也撐到 44px */
.de-folded-menu .q-item { min-height: 44px; }
</style>
