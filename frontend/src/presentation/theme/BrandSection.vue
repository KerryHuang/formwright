<script setup lang="ts">
import { useFileTooBig } from 'src/components/framework/useFileTooBig';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useSaveBrandLogo } from 'src/application/dynamic/queries/theme-queries';
import { COLOR_PICKER_START, isHexColor } from 'src/domain/theme/brand-color';
import type { ThemeBrand } from 'src/domain/theme/theme-model';
import type { ApiError } from 'src/services/api/http';
import { brandLogoUrl, type LogoVariant } from 'src/services/theme/brand-logo';
import { brandCombinations } from 'src/services/theme/brand-style';
import { useIdentityStore } from 'src/stores/use-identity-store';
import ThemeSample from './ThemeSample.vue';

/** 公司識別（階段 5 設計 §11.1）：公司名稱與主色跟著「儲存」送出；Logo 選了檔就上傳生效。 */
const props = defineProps<{ brand?: ThemeBrand | null; readonly: boolean; disabled: boolean }>();
const siteName = defineModel<string>('siteName', { required: true });
const primaryColor = defineModel<string>('primaryColor', { required: true });

const { t } = useI18n();
const identity = useIdentityStore();
const save = useSaveBrandLogo();

const LOGOS: { variant: LogoVariant; label: string }[] = [
  { variant: 'light', label: 'theme.logoLight' },
  { variant: 'dark', label: 'theme.logoDark' },
];
const hasLogo = (v: LogoVariant) => (v === 'light' ? props.brand?.hasLogoLight : props.brand?.hasLogoDark) === true;
const fileTooBig = useFileTooBig();
const logoHint = computed(() => {
  const l = identity.nameLimits;
  return l ? t('theme.logoHint', { size: `${l.brandLogoBytes / 1024} KB`, px: l.brandLogoEdge }) : '';
});

const siteNameHint = computed(() => (identity.nameLimits ? t('theme.siteNameHint', { max: identity.nameLimits.siteName }) : ''));

const ADJUSTED = { lighter: 'theme.adjustedLighter', darker: 'theme.adjustedDarker', both: 'theme.adjustedBoth' };

const picker = ref<HTMLInputElement | null>(null);
const picking = ref<LogoVariant>('light');
const logoError = ref<{ variant: LogoVariant; message: string } | null>(null);

function pick(variant: LogoVariant) {
  picking.value = variant;
  picker.value?.click();
}
function onPick(e: Event) {
  const input = e.target as HTMLInputElement;
  const file = input.files?.[0];
  input.value = ''; // 同一個檔再選一次也要觸發
  if (!file) return;
  const tooBig = fileTooBig(file, identity.nameLimits?.brandLogoBytes);
  if (tooBig) logoError.value = { variant: picking.value, message: tooBig };
  else run(picking.value, file);
}
function run(variant: LogoVariant, file: File | null) {
  logoError.value = null;
  save.mutate({ variant, file }, {
    onError: (e: ApiError) => {
      logoError.value = { variant, message: Object.values(e.errors ?? {})[0]?.[0] ?? e.message ?? t('theme.logoFailed') };
    },
  });
}
const busy = (v: LogoVariant) => save.isPending.value && save.variables.value?.variant === v;

const colorInvalid = computed(() => primaryColor.value.trim() !== '' && !isHexColor(primaryColor.value.trim()));
const preview = computed(() => brandCombinations(primaryColor.value.trim()) ?? []);
</script>

<template>
  <section class="q-mt-lg" data-testid="brand-section">
    <div class="text-subtitle2 q-mb-xs">{{ t('theme.brandTitle') }}</div>
    <q-input
      v-model="siteName" class="brand-field" dense outlined :maxlength="identity.nameLimits?.siteName" counter
      :label="t('theme.siteName')" :readonly="readonly" data-testid="appearance-site-name"
    />
    <!-- 說明較長會折行：不用欄位的 hint（只留一行高，會蓋到下面） -->
    <div class="brand-field text-caption text-muted">{{ siteNameHint }}</div>

    <div class="row q-col-gutter-md q-mt-md">
      <div v-for="l in LOGOS" :key="l.variant" class="col-12 col-sm-6 col-lg-4" :data-testid="`brand-logo-${l.variant}`">
        <div class="text-caption text-muted q-mb-xs">{{ t(l.label) }}</div>
        <div class="logo-frame row items-center justify-center" data-style="airy" :data-mode="l.variant">
          <img v-if="brand && hasLogo(l.variant)" :src="brandLogoUrl(l.variant, brand)" :alt="t(l.label)" class="logo-image">
          <span v-else class="text-muted text-caption">{{ t('theme.logoNone') }}</span>
        </div>
        <div v-if="!readonly" class="row q-gutter-sm q-mt-xs">
          <q-btn
            outline dense no-caps color="primary" class="q-px-sm" :label="t(hasLogo(l.variant) ? 'theme.logoReplace' : 'theme.logoUpload')"
            :loading="busy(l.variant)" :disable="disabled || save.isPending.value" :data-testid="`brand-logo-pick-${l.variant}`" @click="pick(l.variant)"
          />
          <q-btn
            v-if="hasLogo(l.variant)" flat dense no-caps color="negative" class="q-px-sm" :label="t('theme.logoRemove')"
            :disable="disabled || save.isPending.value" :data-testid="`brand-logo-remove-${l.variant}`" @click="run(l.variant, null)"
          />
        </div>
        <div v-if="logoError?.variant === l.variant" class="text-negative q-mt-xs" role="alert" data-testid="brand-logo-error">{{ logoError.message }}</div>
      </div>
    </div>
    <input ref="picker" type="file" accept=".png,.jpg,.jpeg,.webp" hidden data-testid="brand-logo-file" @change="onPick">
    <div class="text-caption text-muted q-mt-xs">{{ logoHint }}</div>
    <div v-if="brand?.hasLogoDark && !brand.hasLogoLight" class="text-warning q-mt-xs" data-testid="brand-logo-need-light">{{ t('theme.logoNeedLight') }}</div>

    <q-input
      v-model="primaryColor" class="brand-field q-mt-md" dense outlined :clearable="!readonly" :readonly="readonly" :disable="disabled && !readonly"
      :label="t('theme.brandColor')" :hint="t('theme.brandColorHint')" :error="colorInvalid" :error-message="t('theme.brandColorInvalid')"
      data-testid="brand-color" @clear="primaryColor = ''"
    >
      <template #prepend>
        <input
          type="color" class="color-swatch" :value="isHexColor(primaryColor.trim()) ? primaryColor.trim() : COLOR_PICKER_START" :disabled="readonly || disabled"
          :aria-label="t('theme.brandColorPick')" data-testid="brand-color-picker" @input="(e) => (primaryColor = (e.target as HTMLInputElement).value.toUpperCase())"
        >
      </template>
    </q-input>

    <div v-if="preview.length" class="preview-grid q-mt-md" data-testid="brand-preview">
      <div v-for="c in preview" :key="`${c.style}-${c.mode}`" :data-testid="`brand-preview-${c.style}-${c.mode}`">
        <ThemeSample :sample-style="c.style" :mode="c.mode" :tokens="c" />
        <div class="text-caption">{{ t('theme.previewName', { style: t(`theme.styles.${c.style}.name`), mode: t(`theme.modes.${c.mode}`) }) }}</div>
        <div v-if="c.adjusted" class="text-caption text-muted">{{ t(ADJUSTED[c.adjusted]) }}</div>
      </div>
    </div>
  </section>
</template>

<style scoped>
.brand-field { max-width: 480px; }
.logo-frame {
  height: 72px;
  padding: 8px 12px;
  background: var(--t-panel);
  color: var(--t-text);
  border: 1px solid var(--t-border);
  border-radius: 6px;
}
.logo-image { max-width: 100%; max-height: 100%; object-fit: contain; }
.color-swatch { width: 32px; height: 28px; padding: 0; border: 0; background: none; cursor: pointer; }
.preview-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(140px, 1fr)); gap: 12px; }
</style>
