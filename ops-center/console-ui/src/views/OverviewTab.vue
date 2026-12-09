<script setup lang="ts">
import { onMounted, ref } from "vue";
import { api, type Overview } from "../api";
import { when, WARNING_TEXT } from "../text";

const data = ref<Overview | null>(null);
const error = ref("");

onMounted(async () => {
  try {
    data.value = await api<Overview>("GET", "/api/overview");
  } catch {
    error.value = "讀取總覽失敗";
  }
});
</script>

<template>
  <p v-if="error" class="error">{{ error }}</p>
  <p v-else-if="!data" class="muted">載入中…</p>
  <template v-else>
    <ul v-if="data.warnings.length" class="warnings">
      <li v-for="w in data.warnings" :key="w">⚠️ {{ WARNING_TEXT[w] ?? w }}</li>
    </ul>
    <div class="cards">
      <section class="card">
        <h3>探測目標</h3>
        <p class="big">{{ data.probes.up }} <small>正常</small></p>
        <p :class="{ bad: data.probes.down > 0 }">掛掉 {{ data.probes.down }}</p>
        <p class="muted">未判定 {{ data.probes.unknown }}　停用 {{ data.probes.disabled }}　共 {{ data.probes.total }} 個啟用中</p>
      </section>
      <section class="card">
        <h3>雲端實例</h3>
        <p class="big">{{ data.instances.ok }} <small>推送正常</small></p>
        <p :class="{ bad: data.instances.stale > 0 }">推送中斷 {{ data.instances.stale }}</p>
        <p class="muted">還沒推過 {{ data.instances.unknown }}　共 {{ data.instances.total }} 個　<a href="/instances">看實例</a></p>
      </section>
      <section class="card">
        <h3>未結事件</h3>
        <p class="big" :class="{ bad: data.openIncidents.critical > 0 }">{{ data.openIncidents.critical }} <small>嚴重</small></p>
        <p>警告 {{ data.openIncidents.warning }}　資訊 {{ data.openIncidents.info }}</p>
        <p class="muted"><a href="/incidents">看事件</a></p>
      </section>
      <section v-for="c in data.channels" :key="c.channel" class="card">
        <h3>{{ c.channel === "telegram" ? "Telegram" : "Email" }} 通道</h3>
        <p :class="{ bad: c.consecutiveFailures > 0 }">連續失敗 {{ c.consecutiveFailures }} 次</p>
        <p class="muted">最近成功：{{ when(c.lastSuccessUtc) }}</p>
        <p class="muted">最近失敗：{{ when(c.lastFailureUtc) }}</p>
      </section>
      <section class="card">
        <h3>匿名新指紋（24 小時）</h3>
        <p class="big" :class="{ bad: data.anonNew24h > 0 }">{{ data.anonNew24h }} <small>個</small></p>
        <p class="muted"><a href="/anon">看匿名回報</a>（只算客戶安裝）</p>
      </section>
      <section class="card">
        <h3>今日 D1 寫入（估計）</h3>
        <p class="big">{{ data.writesTodayEstimate.toLocaleString("zh-TW") }} <small>列</small></p>
        <p class="muted">免費額度每日 {{ data.writesDailyQuota.toLocaleString("zh-TW") }} 列，帳號共用；實際以 Cloudflare 後台為準</p>
      </section>
    </div>
  </template>
</template>
