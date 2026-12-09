<script setup lang="ts">
import { onMounted, ref } from "vue";
import { api, setUnauthorizedHandler } from "./api";
import { performLogout } from "./logout";
import LoginView from "./views/LoginView.vue";
import OverviewTab from "./views/OverviewTab.vue";
import AnonTab from "./views/AnonTab.vue";
import IncidentsTab from "./views/IncidentsTab.vue";
import InstancesTab from "./views/InstancesTab.vue";
import ProbesTab from "./views/ProbesTab.vue";
import ReleasesTab from "./views/ReleasesTab.vue";
import SettingsTab from "./views/SettingsTab.vue";

type Tab = "overview" | "probes" | "instances" | "incidents" | "anon" | "releases" | "settings";
const TABS: { id: Tab; label: string; path: string }[] = [
  { id: "overview", label: "總覽", path: "/" },
  { id: "probes", label: "探測", path: "/probes" },
  { id: "instances", label: "實例", path: "/instances" },
  { id: "incidents", label: "事件", path: "/incidents" },
  { id: "anon", label: "匿名回報", path: "/anon" },
  { id: "releases", label: "版本", path: "/releases" },
  { id: "settings", label: "設定", path: "/settings" },
];

const authed = ref<boolean | null>(null);
const tab = ref<Tab>("overview");
const probeId = ref<string | null>(null);
const anonFp = ref<string | null>(null);
const instanceId = ref<string | null>(null);
const incidentKey = ref<string | null>(null);
const incidentInstance = ref<string | null>(null);

function fromLocation(): void {
  const p = location.pathname;
  const m = /^\/probes\/([a-z0-9-]+)$/.exec(p);
  probeId.value = m ? m[1]! : null;
  const a = /^\/anon\/([0-9a-f]{16})$/.exec(p);
  anonFp.value = a ? a[1]! : null;
  const i = /^\/instances\/([a-z0-9-]+)$/.exec(p);
  instanceId.value = i ? i[1]! : null;
  // 推播裡的控制台連結是 /incidents/<實例>/<指紋>（§6.5）
  const e = /^\/incidents\/([a-z0-9-]+\/[0-9a-f]{16})$/.exec(p);
  incidentKey.value = e ? e[1]! : null;
  const f = new URLSearchParams(location.search).get("instance");
  incidentInstance.value = f && /^[a-z0-9][a-z0-9-]{0,39}$/.test(f) ? f : null;
  tab.value = TABS.slice(1).find((t) => p === t.path || p.startsWith(`${t.path}/`))?.id ?? "overview";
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

const logoutFailed = ref(false);
const loggingOut = ref(false);

async function logout(): Promise<void> {
  loggingOut.value = true;
  logoutFailed.value = false;
  const result = await performLogout(() => api("POST", "/api/logout", {}, { quiet401: true }));
  loggingOut.value = false;
  if (result === "done") authed.value = false;
  else logoutFailed.value = true;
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
      <button v-if="authed" class="ghost" type="button" :disabled="loggingOut" @click="logout">{{ logoutFailed ? "重試登出" : "登出" }}</button>
    </header>
    <p v-if="authed && logoutFailed" class="error pad" role="alert">登出未完成：伺服器沒有確認撤銷，這台裝置仍是登入狀態。請按「重試登出」。</p>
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
        <InstancesTab
          v-else-if="tab === 'instances'"
          :selected="instanceId"
          @select="(id: string | null) => go(id ? `/instances/${id}` : '/instances')"
          @incidents="(id: string) => go(`/incidents?instance=${id}`)"
        />
        <IncidentsTab
          v-else-if="tab === 'incidents'"
          :selected="incidentKey"
          :instance="incidentInstance"
          @select="(key: string | null) => go(key ? `/incidents/${key}` : '/incidents')"
        />
        <AnonTab v-else-if="tab === 'anon'" :selected="anonFp" @select="(fp: string | null) => go(fp ? `/anon/${fp}` : '/anon')" />
        <ReleasesTab v-else-if="tab === 'releases'" />
        <SettingsTab v-else @logged-out="authed = false" />
      </main>
    </template>
  </div>
</template>
