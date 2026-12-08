<script setup lang="ts">
import { ref } from "vue";
import { api, ApiError } from "../api";
import { loginErrorText } from "../text";

const emit = defineEmits<{ done: [] }>();
const sent = ref<null | "telegram" | "email">(null);
const code = ref("");
const busy = ref(false);
const message = ref("");

function fail(e: unknown): void {
  message.value = e instanceof ApiError ? loginErrorText(e.code, e.retryAfter) : "連線失敗，請稍後再試";
}

async function requestCode(): Promise<void> {
  busy.value = true;
  message.value = "";
  try {
    const r = await api<{ sent: "telegram" | "email" }>("POST", "/api/login/code", {});
    sent.value = r.sent;
    code.value = "";
  } catch (e) {
    fail(e);
  } finally {
    busy.value = false;
  }
}

async function verify(): Promise<void> {
  busy.value = true;
  message.value = "";
  try {
    await api("POST", "/api/login/verify", { code: code.value });
    emit("done");
  } catch (e) {
    fail(e);
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <section class="login card">
    <h2>登入</h2>
    <p class="muted">按下按鈕後，登入碼會送到廠商的 Telegram。</p>
    <button type="button" :disabled="busy" @click="requestCode">{{ sent ? "重新送登入碼" : "送登入碼" }}</button>
    <form v-if="sent" class="code-form" @submit.prevent="verify">
      <p class="muted">登入碼已送到{{ sent === "telegram" ? " Telegram" : "廠商信箱" }}，請輸入 8 碼（例如 ABCD-EFGH）。</p>
      <input
        v-model="code"
        aria-label="登入碼"
        autocomplete="one-time-code"
        autocapitalize="characters"
        spellcheck="false"
        maxlength="12"
        placeholder="XXXX-XXXX"
      />
      <button type="submit" :disabled="busy || !code.trim()">登入</button>
    </form>
    <p v-if="message" class="error" role="alert">{{ message }}</p>
  </section>
</template>
