import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/vue-query';
import { computed, watch } from 'vue';
import { useRoute } from 'vue-router';
import type { Me } from 'src/domain/dynamic/types';
import type { MeTheme, SiteThemeInput, ThemeChoice, ThemeDefaults } from 'src/domain/theme/theme-model';
import { dynamicApi } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import type { LogoVariant } from 'src/services/theme/brand-logo';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useThemeStore } from 'src/stores/use-theme-store';

const MY_THEME = ['my-theme'];

/**
 * 讓 <html> 的主題跟著登入狀態：已登入用 /me（與 useMe 共用快取）；未登入且在 public 路由用 GET /theme。
 * Quasar SPA 在 auth guard 跑完前就會 mount，起始路由沒有 meta.public，所以 guard 還在等 /me 時兩個查詢都不會送。
 */
export function useThemeSync() {
  const identity = useIdentityStore();
  const theme = useThemeStore();
  const route = useRoute();
  const qc = useQueryClient();

  const loggedIn = computed(() => !!identity.userId);
  const me = useQuery({ queryKey: computed(() => ['me', identity.userId]), queryFn: dynamicApi.getMe, enabled: loggedIn });
  watch(
    () => me.data.value,
    (d) => {
      // 正在送儲存時略過：在途的舊資料會蓋掉剛選的值；儲存結束時會自己寫回 me.theme。
      if (d && loggedIn.value && qc.isMutating({ mutationKey: MY_THEME }) === 0) theme.applyMe(d.theme);
    },
    { immediate: true },
  );

  const anonymous = computed(() => !identity.userId && route.meta.public === true);
  const defaults = useQuery({ queryKey: ['theme-defaults'], queryFn: dynamicApi.getThemeDefaults, enabled: anonymous });
  // 失敗什麼都不做：留在快取或出廠值。同時監看 anonymous，登出後即使資料沒變也重新套用。
  watch(
    [() => defaults.data.value, anonymous],
    ([d, anon]) => { if (d && anon) theme.applyAnonymous(d); },
    { immediate: true },
  );
}

interface SelectVars { choice: ThemeChoice; onError: () => void }

/**
 * 個人選擇外觀：立刻生效，背景依序儲存。Demo 站（canSave 為 false）只寫瀏覽器。
 * 連選多次時只有佇列最後一個請求結束才收尾：成功以伺服器回應為準，失敗回到最後一次確定成功的設定。
 */
export function useSelectTheme(): (choice: ThemeChoice, onError: () => void) => void {
  const theme = useThemeStore();
  const identity = useIdentityStore();
  const qc = useQueryClient();
  let confirmed: ThemeChoice | null = null;

  const m = useMutation<MeTheme, ApiError, SelectVars>({
    mutationKey: MY_THEME,
    scope: { id: 'my-theme' },
    mutationFn: (v) => dynamicApi.saveMyTheme(v.choice),
    onMutate: async (v) => {
      confirmed ??= { ...theme.choice };
      await qc.cancelQueries({ queryKey: ['me', identity.userId] });
      theme.setChoice(v.choice);
    },
    onSuccess: (res) => { confirmed = { mode: res.mode, style: res.style }; },
    onError: (_e, v) => v.onError(),
    // onSettled 執行時這個 mutation 仍是 pending，所以「最後一個」是 isMutating === 1
    onSettled: (res, error) => {
      if (qc.isMutating({ mutationKey: MY_THEME }) !== 1) return;
      if (error) {
        if (confirmed) theme.setChoice(confirmed);
      } else if (res) {
        qc.setQueryData<Me>(['me', identity.userId], (old) => (old ? { ...old, theme: res } : old));
      }
      confirmed = null;
    },
  });

  return (choice, onError) => {
    if (!theme.canSave) {
      theme.setChoice(choice);
      return;
    }
    m.mutate({ choice, onError });
  };
}

/** 全站外觀目前的值（外觀預設頁編輯用）；和匿名用的 theme-defaults 分開，登入後才看得到公司名稱。 */
const SITE_THEME = ['site-theme-defaults'];
export const useSiteTheme = () => useQuery({ queryKey: SITE_THEME, queryFn: dynamicApi.getThemeDefaults });

/** 儲存與上傳、移除 Logo 改的是同一組設定，回應也都是整組：排成一列依序送，先送的回應才不會晚到蓋掉後送的。 */
const SITE_THEME_SCOPE = { id: 'site-theme' };

/**
 * 先用回應更新已確認的值：之後重新取得 /me 即使失敗，畫面與失敗還原都不會停在舊設定。
 * 儲存前就在路上的讀取要先取消，否則晚回來的舊值會蓋掉這裡寫的。
 */
async function applySaved(qc: QueryClient, res: ThemeDefaults) {
  await Promise.all([qc.cancelQueries({ queryKey: SITE_THEME }), qc.cancelQueries({ queryKey: ['me'] })]);
  qc.setQueryData<ThemeDefaults>(SITE_THEME, res);
  qc.setQueriesData<Me>({ queryKey: ['me'] }, (old) => old && {
    ...old,
    theme: {
      ...old.theme, defaultMode: res.mode, defaultStyle: res.style, siteName: res.siteName, brand: res.brand,
      effectiveMode: old.theme.mode ?? res.mode, effectiveStyle: old.theme.style ?? res.style,
    },
  });
  await qc.invalidateQueries({ queryKey: ['me'] });
}

/** 管理員存全站預設；其他已開著的畫面不推送，下次取得 /me 時生效。 */
export function useSaveSiteTheme() {
  const qc = useQueryClient();
  return useMutation<ThemeDefaults, ApiError, SiteThemeInput>({
    scope: SITE_THEME_SCOPE,
    mutationFn: (d) => dynamicApi.saveSiteTheme(d),
    onSuccess: (res) => applySaved(qc, res),
  });
}

/** 上傳或移除（file 為 null）一張 Logo；選了檔就生效，不等「儲存」。 */
export function useSaveBrandLogo() {
  const qc = useQueryClient();
  return useMutation<ThemeDefaults, ApiError, { variant: LogoVariant; file: File | null }>({
    scope: SITE_THEME_SCOPE,
    mutationFn: ({ variant, file }) => (file ? dynamicApi.uploadBrandLogo(variant, file) : dynamicApi.removeBrandLogo(variant)),
    onSuccess: (res) => applySaved(qc, res),
  });
}
