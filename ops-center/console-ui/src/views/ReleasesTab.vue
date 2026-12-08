<script setup lang="ts">
// 版本（設計 §8.1、§13.2 o3b）：發版登記寫進來的版本清單；發版那一步失敗時在這裡補登，改「含安全修正」或撤回。
import { onMounted, ref } from "vue";
import { api, ApiError, type Release } from "../api";
import { when } from "../text";

const list = ref<Release[] | null>(null);
const message = ref("");
const showForm = ref(false);
const form = ref({ version: "", security: false, notesUrl: "" });

function errText(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.code === "invalidInput") return `欄位不合格：${String(e.detail.field ?? "")}（版本只收正式版，例如 1.3.0；說明網址要 https）`;
    if (e.code === "duplicate") return "這個版本已經登記過";
    return `失敗（${e.code}）`;
  }
  return "連線失敗";
}

async function load(): Promise<void> {
  try {
    list.value = await api<Release[]>("GET", "/api/releases");
  } catch (e) {
    message.value = errText(e);
  }
}

async function create(): Promise<void> {
  message.value = "";
  try {
    await api("POST", "/api/releases", {
      version: form.value.version.trim(),
      security: form.value.security,
      notesUrl: form.value.notesUrl.trim() === "" ? null : form.value.notesUrl.trim(),
    });
    form.value = { version: "", security: false, notesUrl: "" };
    showForm.value = false;
    await load();
  } catch (e) {
    message.value = errText(e);
  }
}

async function patch(r: Release, body: Partial<Pick<Release, "security" | "withdrawn">>, ask?: string): Promise<void> {
  if (ask && !confirm(ask)) return;
  message.value = "";
  try {
    await api("PATCH", `/api/releases/${r.version}`, body);
    await load();
  } catch (e) {
    message.value = errText(e);
  }
}

onMounted(load);
</script>

<template>
  <section>
    <div class="row-head">
      <h2>版本</h2>
      <button type="button" @click="showForm = !showForm">{{ showForm ? "取消" : "補登" }}</button>
    </div>
    <p class="muted">發版時由 GitHub Actions 自動登記；地端產品查到的「新版本」就是這份清單裡沒撤回的正式版。</p>
    <p v-if="message" class="error" role="alert">{{ message }}</p>
    <form v-if="showForm" class="card form" @submit.prevent="create">
      <label>版本（正式版，例如 1.3.0）<input v-model="form.version" required pattern="[0-9]+\.[0-9]+\.[0-9]+" /></label>
      <label class="check"><input v-model="form.security" type="checkbox" />含安全修正</label>
      <label>說明網址（選填，https）<input v-model="form.notesUrl" type="url" placeholder="https://…" /></label>
      <button type="submit">登記</button>
    </form>
    <p v-if="!list" class="muted">載入中…</p>
    <p v-else-if="list.length === 0" class="muted">還沒有登記任何版本。</p>
    <ul v-else class="probe-list">
      <li v-for="r in list" :key="r.version" class="card probe">
        <span class="title">{{ r.version }}</span>
        <span class="badge" :class="r.withdrawn ? 'off' : r.security ? 'down' : 'up'">{{ r.withdrawn ? "已撤回" : r.security ? "含安全修正" : "一般" }}</span>
        <span class="url">發布 {{ when(r.publishedUtc) }}<template v-if="r.notesUrl">　<a :href="r.notesUrl" target="_blank" rel="noopener noreferrer">說明</a></template></span>
        <div class="actions">
          <button type="button" class="ghost" @click="patch(r, { security: !r.security })">{{ r.security ? "取消安全修正標記" : "標為含安全修正" }}</button>
          <button
            type="button"
            class="ghost"
            :class="{ danger: !r.withdrawn }"
            @click="patch(r, { withdrawn: !r.withdrawn }, r.withdrawn ? undefined : `撤回 ${r.version}？地端產品不會再把它當成新版本。`)"
          >{{ r.withdrawn ? "取消撤回" : "撤回" }}</button>
        </div>
      </li>
    </ul>
  </section>
</template>
