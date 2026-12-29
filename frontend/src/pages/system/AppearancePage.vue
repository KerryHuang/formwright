<script setup lang="ts">
import { Notify } from 'quasar';
import { computed, ref, watch, type Ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useSaveSiteTheme, useSiteTheme } from 'src/application/dynamic/queries/theme-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { isHexColor } from 'src/domain/theme/brand-color';
import type { ThemeMode, ThemeStyle } from 'src/domain/theme/theme-model';
import BrandSection from 'src/presentation/theme/BrandSection.vue';
import ThemeChooser from 'src/presentation/theme/ThemeChooser.vue';

const { t } = useI18n();
const me = useMe();
const save = useSaveSiteTheme();

/**
 * 全站設定影響所有人，所以用草稿、按「儲存」才送出，不像個人設定選了就存。
 * saved 是伺服器最近一次給的值；它更新時（背景重抓、儲存或上傳的回應），還沒編輯的欄位跟著換，編輯中的留著。
 */
function useDraft<T extends Record<string, string>>(server: () => T | null, clean: (key: keyof T, value: string) => string = (_key, v) => v) {
  const saved = ref(null) as Ref<T | null>;
  const draft = ref(null) as Ref<T | null>;
  /** 真的改過的欄位（已整理過空白與大小寫）；沒改的不送，才不會把別人剛改的值寫回舊的。 */
  const changes = () => {
    const out: Partial<T> = {};
    if (!saved.value || !draft.value) return out;
    for (const key of Object.keys(draft.value) as (keyof T)[]) {
      const value = clean(key, draft.value[key]) as T[keyof T];
      if (value !== saved.value[key]) out[key] = value;
    }
    return out;
  };
  watch(server, (next) => {
    if (!next) return;
    const merged = { ...next };
    for (const key of Object.keys(changes()) as (keyof T)[]) {
      if (clean(key, draft.value![key]) !== next[key]) merged[key] = draft.value![key];
    }
    saved.value = next;
    draft.value = merged;
  }, { immediate: true });
  return { saved, draft, changes };
}

const error = ref('');
const { saved, draft } = useDraft<{ mode: ThemeMode; style: ThemeStyle }>(() => {
  const th = me.data.value?.theme;
  return th ? { mode: th.defaultMode, style: th.defaultStyle } : null;
});

const readOnly = computed(() => me.data.value?.theme.canSave === false);

// 公司識別（階段 5 設計 §11）：公司名稱（帳號安全設計 §12 的站台名稱，不分語系）、Logo、主色。載入前是 null，不送出，才不會清掉原值
const site = useSiteTheme();
const { draft: identityDraft, changes: identityChanges } = useDraft<{ siteName: string; primaryColor: string }>(
  () => (site.data.value ? { siteName: site.data.value.siteName ?? '', primaryColor: site.data.value.brand?.primaryColor ?? '' } : null),
  (key, value) => (key === 'primaryColor' ? value.trim().toUpperCase() : value.trim()),
);

function submit() {
  if (!draft.value) return;
  const company = identityChanges();
  if (company.primaryColor && !isHexColor(company.primaryColor)) return; // 欄位下方已經顯示格式錯誤
  error.value = '';
  save.mutate({ mode: draft.value.mode, style: draft.value.style, ...company }, {
    onSuccess: () => {
      Notify.create({ type: 'positive', message: t('theme.adminSaved') });
    },
    onError: () => {
      error.value = t('theme.saveFailed');
      if (saved.value) draft.value = { ...saved.value };
    },
  });
}
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="me.data.value && !me.data.value.isSystemAdmin" />
    <template v-else-if="draft">
      <div class="text-h6 q-mb-xs">{{ t('theme.adminTitle') }}</div>
      <div class="text-muted q-mb-md">{{ t('theme.adminHint') }}</div>
      <q-banner v-if="readOnly" dense class="bg-info-soft q-mb-md" data-testid="appearance-demo-readonly">
        {{ t('theme.adminDemoReadOnly') }}
      </q-banner>
      <ThemeChooser
        :mode="draft.mode" :selected-style="draft.style" :defaults="draft" :allow-follow="false" :disabled="readOnly || save.isPending.value"
        @update:mode="(v) => v && (draft = { ...draft!, mode: v })" @update:style="(v) => v && (draft = { ...draft!, style: v })"
      />
      <BrandSection
        v-if="identityDraft" v-model:site-name="identityDraft.siteName" v-model:primary-color="identityDraft.primaryColor"
        :brand="site.data.value?.brand" :readonly="readOnly" :disabled="save.isPending.value"
      />
      <section v-else-if="site.isError.value" class="q-mt-lg" data-testid="brand-load-error">
        <div class="text-subtitle2 q-mb-xs">{{ t('theme.brandTitle') }}</div>
        <div class="text-negative" role="alert">{{ t('theme.brandLoadFailed') }}</div>
        <q-btn
          class="q-mt-xs q-px-sm" outline dense no-caps color="primary" :label="t('auth.retry')"
          :loading="site.isFetching.value" data-testid="brand-load-retry" @click="site.refetch()"
        />
      </section>
      <div v-if="error" class="text-negative q-mt-md" data-testid="appearance-error">{{ error }}</div>
      <q-btn
        v-if="!readOnly" class="q-mt-md" color="primary" unelevated no-caps :label="t('theme.adminSave')"
        :loading="save.isPending.value" data-testid="appearance-save" @click="submit"
      />
    </template>
    <!-- 放在 draft 之後：已有資料時，背景重取失敗不能蓋掉整頁 -->
    <div v-else-if="me.isError.value" class="text-negative" data-testid="appearance-load-error">{{ t('theme.adminLoadFailed') }}</div>
  </q-page>
</template>
