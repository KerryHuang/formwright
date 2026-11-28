<script lang="ts">
/** Material Icons offered for a module's menu entry; the first one is the default. */
export const MODULE_ICONS = [
  'apps', 'build', 'construction', 'precision_manufacturing', 'engineering', 'factory', 'warehouse', 'inventory_2',
  'local_shipping', 'shopping_cart', 'receipt_long', 'request_quote', 'payments', 'description', 'assignment',
  'fact_check', 'checklist', 'report_problem', 'event', 'schedule', 'people', 'business', 'support_agent', 'settings',
];
</script>

<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';

const props = defineProps<{ modelValue: string; label: string }>();
const emit = defineEmits<{ 'update:modelValue': [value: string] }>();
const { t } = useI18n();
const open = ref(false);
const nameOf = (code: string) => t(`designer.icons.${code}`);
// 清單外的舊圖示沒有白話名稱，只念標籤
const triggerAria = computed(() => (MODULE_ICONS.includes(props.modelValue) ? `${props.label}：${nameOf(props.modelValue)}` : props.label));
function pick(code: string) {
  open.value = false;
  emit('update:modelValue', code);
}
</script>

<template>
  <q-btn outline no-caps class="icon-trigger" :aria-label="triggerAria" aria-haspopup="dialog" :aria-expanded="open" data-testid="icon-select" @click="open = true">
    <q-icon :name="modelValue || MODULE_ICONS[0]" class="q-mr-sm" />
    <span>{{ label }}</span>
    <q-dialog v-if="$q.screen.lt.sm" v-model="open">
      <q-card>
        <q-card-section class="text-subtitle1">{{ label }}</q-card-section>
        <div class="icon-grid q-pa-sm" role="group" :aria-label="label" data-testid="icon-grid">
          <q-btn
            v-for="code in MODULE_ICONS" :key="code" flat class="icon-cell" :class="{ 'icon-cell--selected': code === modelValue }"
            :aria-label="nameOf(code)" :aria-pressed="code === modelValue" :data-testid="`icon-option-${code}`" @click.stop="pick(code)"
          >
            <q-icon :name="code" size="sm" />
            <q-tooltip>{{ nameOf(code) }}</q-tooltip>
          </q-btn>
        </div>
      </q-card>
    </q-dialog>
    <q-menu v-else v-model="open" no-parent-event>
        <div class="icon-grid q-pa-sm" role="group" :aria-label="label" data-testid="icon-grid">
          <q-btn
            v-for="code in MODULE_ICONS" :key="code" flat class="icon-cell" :class="{ 'icon-cell--selected': code === modelValue }"
            :aria-label="nameOf(code)" :aria-pressed="code === modelValue" :data-testid="`icon-option-${code}`" @click.stop="pick(code)"
          >
            <q-icon :name="code" size="sm" />
            <q-tooltip>{{ nameOf(code) }}</q-tooltip>
          </q-btn>
        </div>
    </q-menu>
  </q-btn>
</template>

<style scoped>
.icon-grid { display: grid; grid-template-columns: repeat(6, 44px); gap: 4px; justify-content: center; }
.icon-cell { width: 44px; height: 44px; border: 2px solid transparent; }
.icon-cell--selected { border-color: var(--q-primary); }
</style>
