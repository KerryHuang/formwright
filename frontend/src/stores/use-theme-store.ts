import { defineStore } from 'pinia';
import { Dark } from 'quasar';
import { computed, ref } from 'vue';
import { FACTORY_THEME, SIDEBAR_WIDTH, resolveTheme } from 'src/domain/theme/theme-model';
import type { MeTheme, ResolvedMode, ThemeBrand, ThemeChoice, ThemeDefaults } from 'src/domain/theme/theme-model';
import type { LogoVariant } from 'src/services/theme/brand-logo';
import { applyBrandStyle, isTopbarDark } from 'src/services/theme/brand-style';
import { readDemoChoice, readThemeCache, writeDemoChoice, writeThemeCache } from 'src/services/theme/theme-storage';

function systemPrefersDark(): boolean {
  try {
    return typeof window.matchMedia === 'function' && window.matchMedia('(prefers-color-scheme: dark)').matches;
  } catch {
    return false;
  }
}

/** 主題狀態：把解析結果寫到 <html data-style／data-mode> 並同步 Quasar Dark。 */
export const useThemeStore = defineStore('theme', () => {
  const choice = ref<ThemeChoice>({ mode: null, style: null });
  const defaults = ref<ThemeDefaults>({ ...FACTORY_THEME });
  const canSave = ref(true);
  const systemDark = ref(systemPrefersDark());
  /** 客戶的 Logo、主色與公司名稱；沒設就是 null，畫面維持表匠自己的標誌與各風格的主色。 */
  const brand = ref<ThemeBrand | null>(null);
  const siteName = ref<string | null>(null);
  /** 讀取失敗的 Logo（版本加種類）：同一版的那一張不再試；深色圖失敗退回淺色圖，淺色圖失敗才退回表匠標誌。 */
  const failedLogos = ref<string[]>([]);
  const logoKey = (variant: LogoVariant) => `${brand.value?.version}:${variant}`;
  const logoUsable = (variant: LogoVariant) =>
    !!(variant === 'dark' ? brand.value?.hasLogoDark : brand.value?.hasLogoLight) && !failedLogos.value.includes(logoKey(variant));
  const showLogo = computed(() => logoUsable('light'));
  const topbarDark = ref(false);
  /** 列印期間暫時強制淺色。 */
  const printing = ref(false);

  const effective = computed(() => resolveTheme(choice.value, defaults.value));
  const resolvedMode = computed<ResolvedMode>(() => {
    if (printing.value) return 'light';
    const m = effective.value.mode;
    return m === 'system' ? (systemDark.value ? 'dark' : 'light') : m;
  });
  const key = () => `${effective.value.style}:${resolvedMode.value}`;
  /** 在 apply() 寫完 DOM 之後才更新，所以 flush: 'sync' 的監看者（圖表）讀到的 token 一定是新的。 */
  const appliedKey = ref(key());
  const sidebarWidth = computed(() => SIDEBAR_WIDTH[effective.value.style]);

  /** 同步寫入 DOM，讀 appliedKey 的圖表才能立刻讀到新 token。 */
  function apply(persist: boolean) {
    const root = document.documentElement;
    root.setAttribute('data-style', effective.value.style);
    root.setAttribute('data-mode', resolvedMode.value);
    Dark.set(resolvedMode.value === 'dark');
    applyBrandStyle(brand.value?.primaryColor);
    // 列印時紙是白的，一律當淺底
    topbarDark.value = !printing.value && isTopbarDark(resolvedMode.value);
    appliedKey.value = key();
    if (persist) writeThemeCache({ ...effective.value, siteName: siteName.value, brand: brand.value });
  }

  function setDefaults(d: ThemeDefaults) {
    defaults.value = { mode: d.mode, style: d.style };
    brand.value = d.brand ?? null;
    siteName.value = d.siteName || null;
  }

  function logoFailed(variant: LogoVariant) {
    failedLogos.value.push(logoKey(variant));
  }

  let hydrated = false;
  function hydrate() {
    const cached = readThemeCache();
    if (cached) setDefaults(cached);
    systemDark.value = systemPrefersDark();
    apply(false);
    if (hydrated) return;
    hydrated = true;
    try {
      window.matchMedia?.('(prefers-color-scheme: dark)').addEventListener('change', (e) => {
        systemDark.value = e?.matches ?? systemPrefersDark();
        apply(false);
      });
    } catch {
      /* 舊瀏覽器沒有 addEventListener：不跟隨變化 */
    }
    window.addEventListener('beforeprint', () => { printing.value = true; apply(false); });
    window.addEventListener('afterprint', () => { printing.value = false; apply(false); });
  }

  function applyMe(t: MeTheme) {
    canSave.value = t.canSave;
    setDefaults({ mode: t.defaultMode, style: t.defaultStyle, siteName: t.siteName, brand: t.brand });
    choice.value = t.canSave ? { mode: t.mode, style: t.style } : readDemoChoice();
    apply(true);
  }

  function applyAnonymous(d: ThemeDefaults) {
    setDefaults(d);
    choice.value = readDemoChoice();
    apply(true);
  }

  function setChoice(c: ThemeChoice) {
    choice.value = { ...c };
    if (!canSave.value) writeDemoChoice(c);
    apply(true);
  }

  return { choice, defaults, canSave, brand, siteName, showLogo, topbarDark, effective, resolvedMode, appliedKey, sidebarWidth, logoUsable, logoFailed, hydrate, applyMe, applyAnonymous, setChoice };
});
