<script setup lang="ts">
import { useRoute } from 'vue-router';
import AppUpgradePage from './AppUpgradePage.vue';

// 停在同一條路由、只換應用程式代號時 vue-router 會沿用元件；更新頁的勾選、群組對應與輸入都屬於某一個應用程式，所以整頁重建（#598）
const route = useRoute();
</script>

<template>
  <AppUpgradePage :key="String(route.params.key)" />
</template>
