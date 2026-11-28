<script setup lang="ts">
import { useI18n } from 'vue-i18n';
import { useDesignerCodesStore } from 'src/stores/use-designer-codes-store';

const { t } = useI18n();
const codes = useDesignerCodesStore();
</script>

<template>
  <q-toggle v-model="codes.show" dense :label="t('designer.showCodes')" data-testid="show-codes" />
</template>
