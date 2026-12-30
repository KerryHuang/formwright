<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import type { ModuleSchema } from 'src/domain/dynamic/types';

/** 列表工具列的「更多」選單（階段 5 設計 §8.2、U-17）：不常用的動作放這裡；沒有可用項目時整個不顯示。 */
const props = defineProps<{ schema: ModuleSchema }>();
const { t } = useI18n();
const items = computed(() => [
  ...(props.schema.permissions.delete
    ? [{ key: 'deleted', icon: 'restore_from_trash', label: t('dynamic.deletedRecords.title'), to: `/dynamic/${props.schema.key}/deleted` }] : []),
]);
</script>

<template>
  <q-btn v-if="items.length" outline icon="more_horiz" :aria-label="t('common.moreActions')" data-testid="list-more">
    <q-tooltip>{{ t('common.moreActions') }}</q-tooltip>
    <q-menu>
      <q-list>
        <q-item v-for="i in items" :key="i.key" v-close-popup clickable :to="i.to" :data-testid="`list-more-${i.key}`">
          <q-item-section avatar><q-icon :name="i.icon" /></q-item-section>
          <q-item-section>{{ i.label }}</q-item-section>
        </q-item>
      </q-list>
    </q-menu>
  </q-btn>
</template>
