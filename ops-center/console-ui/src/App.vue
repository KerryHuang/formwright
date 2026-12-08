<script setup lang="ts">
import { onMounted, ref } from "vue";
import { api, setUnauthorizedHandler } from "./api";
import LoginView from "./views/LoginView.vue";
import OverviewTab from "./views/OverviewTab.vue";
import ProbesTab from "./views/ProbesTab.vue";
import SettingsTab from "./views/SettingsTab.vue";

type Tab = "overview" | "probes" | "settings";
const TABS: { id: Tab; label: string; path: string }[] = [
  { id: "overview", label: "總覽", path: "/" },
  { id: "probes", label: "探測", path: "/probes" },
  { id: "settings", label: "設定", path: "/settings" },
];

const authed = ref<boolean | null>(null);
const tab = ref<Tab>("overview");
const probeId = ref<string | null>(null);

function fromLocation(): void {
  const p = location.pathname;
  const m = /^\/probes\/([a-z0-9-]+)$/.exec(p);
  probeId.value = m ? m[1]! : null;
  tab.value = p.startsWith("/probes") ? "probes" : p.startsWith("/settings") ? "settings" : "overview";
}

function go(path: string): void {
  history.pushState(null, "", path);
  fromLocation();
}

setUnauthorizedHandler(() => {
  authed.value = false;
});

async function check(): Promise<void> {
  try {
    await api("GET", "/api/sessions", undefined, { quiet401: true });
    authed.value = true;
  } catch {
    authed.value = false;
  }
}

async function logout(): Promise<void> {
  try {
    await api("POST", "/api/logout", {});
  } finally {
    authed.value = false;
  }
}

onMounted(() => {
  fromLocation();
  window.addEventListener("popstate", fromLocation);
  void check();
});
</script>

<template>
  <div class="shell">
    <header class="top">
      <h1>Formwright 維運中心</h1>
      <button v-if="authed" class="ghost" type="button" @click="logout">登出</button>
    </header>
    <p v-if="authed === null" class="muted pad">載入中…</p>
    <LoginView v-else-if="!authed" @done="authed = true" />
    <template v-else>
      <nav class="tabs" aria-label="分頁">
        <a
          v-for="t in TABS"
          :key="t.id"
          :href="t.path"
          :class="{ active: tab === t.id }"
          @click.prevent="go(t.path)"
        >{{ t.label }}</a>
      </nav>
      <main class="pad">
        <OverviewTab v-if="tab === 'overview'" />
        <ProbesTab v-else-if="tab === 'probes'" :selected="probeId" @select="(id: string | null) => go(id ? `/probes/${id}` : '/probes')" />
        <SettingsTab v-else @logged-out="authed = false" />
      </main>
    </template>
  </div>
</template>
