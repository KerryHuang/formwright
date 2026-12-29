<template>
  <q-layout view="hHh Lpr lFf">
    <q-header elevated>
      <q-toolbar>
        <!-- 手機與平板（Quasar md 斷點以下）與流程圖設計頁：開關覆蓋式抽屜；筆電以上：選單常駐，切換縮成圖示列 -->
        <q-btn
          flat dense round icon="menu" class="q-mr-xs" :aria-label="t('menu.toggle')"
          :aria-expanded="miniToggle ? !miniPref : drawerOpen" data-testid="menu-toggle" @click="toggleMenu"
        />
        <q-toolbar-title><router-link to="/" class="brand-link" data-testid="brand" :aria-label="brandName" :title="brandName">
            <template v-if="theme.showLogo"><CompanyLogo class="header-logo" :dark="theme.topbarDark" /><span v-if="theme.siteName" class="company-name ellipsis">{{ theme.siteName }}</span></template>
            <template v-else><BrandMark /><span class="brand-name">{{ BRAND_NAME }}</span></template>
          </router-link></q-toolbar-title>
        <span class="q-mr-sm gt-xs" data-testid="current-user">{{ me?.displayName }}</span>
        <q-btn
          flat dense no-caps class="q-mr-sm" icon="palette" :label="$q.screen.gt.xs ? t('theme.title') : undefined" :aria-label="t('theme.title')"
          data-testid="theme-open" @click="themeOpen = true"
        />
        <NotificationBell />
        <LocaleSwitcher class="q-mr-sm" :allow-preview="me?.isSystemAdmin === true" />
        <q-btn
          v-if="!identity.isDemoAccount" flat dense no-caps class="q-mr-sm" icon="shield" :label="$q.screen.lt.sm ? undefined : t('accountSecurity.title')"
          :aria-label="t('accountSecurity.title')" to="/account/security" data-testid="account-security-link"
        >
          <q-tooltip v-if="$q.screen.lt.sm">{{ t('accountSecurity.title') }}</q-tooltip>
        </q-btn>
        <q-btn
          v-if="showAiEntry" flat dense no-caps class="q-mr-sm" icon="smart_toy" :label="$q.screen.lt.sm ? undefined : t('aiTokens.entry')"
          :aria-label="t('aiTokens.entry')" to="/account/ai-tokens" data-testid="ai-tokens-link"
        >
          <q-tooltip v-if="$q.screen.lt.sm">{{ t('aiTokens.entry') }}</q-tooltip>
        </q-btn>
        <span v-if="logoutError" class="q-mr-sm bg-negative text-white q-px-sm rounded-borders" data-testid="logout-error">{{ t('auth.logoutFailed') }}</span>
        <q-btn flat dense no-caps :label="t('auth.logout')" :loading="logoutMutation.isPending.value" data-testid="logout" @click="logout" />
      </q-toolbar>
      <AppBreadcrumb v-if="theme.effective.style === 'enterprise'" :menu="menu ?? []" />
      <div v-if="designing" class="designing-banner" data-testid="designing-banner">{{ t('designer.designingBanner') }}</div>
      <!-- 單據頁的固定標題列貼在頁首正下方：頁首高度（換行、縮放、麵包屑）一變就更新變數，不寫死 px -->
      <q-resize-observer @resize="onHeaderResize" />
    </q-header>

    <q-drawer v-model="drawerOpen" :show-if-above="!collapseDrawer" :no-swipe-open="collapseDrawer" bordered :width="theme.sidebarWidth" :breakpoint="1024" :mini="mini">
      <q-list @click="closeWhenOverlay">
        <q-item clickable exact to="/" data-testid="home-menu">
          <q-item-section avatar><q-icon name="home" /></q-item-section>
          <q-item-section>{{ t('menu.home') }}</q-item-section>
          <q-tooltip v-if="mini" v-bind="TIP">{{ t('menu.home') }}</q-tooltip>
        </q-item>
        <q-item clickable to="/tasks" v-bind="navActive('/tasks')" data-testid="my-tasks-menu">
          <q-item-section avatar><q-icon name="task_alt" /></q-item-section>
          <q-item-section>{{ t('menu.myTasks') }}</q-item-section>
          <q-tooltip v-if="mini" v-bind="TIP">{{ t('menu.myTasks') }}</q-tooltip>
        </q-item>
        <q-item clickable to="/approvals" v-bind="navActive('/approvals')" data-testid="approvals-menu">
          <q-item-section avatar><q-icon name="fact_check" /></q-item-section>
          <q-item-section>{{ t('menu.approvals') }}</q-item-section>
          <q-tooltip v-if="mini" v-bind="TIP">{{ t('menu.approvals') }}</q-tooltip>
        </q-item>

        <template v-for="g in menuGroups" :key="g.closed ? '__closed' : (g.key ?? '')">
          <q-item-label header :data-testid="g.closed ? 'closed-apps-group' : undefined">{{ g.closed ? t('menu.closedApps') : (g.title ?? t('menu.custom')) }}</q-item-label>
          <q-item
            v-for="m in g.items"
            :key="m.key"
            clickable
            :to="`/dynamic/${m.key}`"
            v-bind="navActive(`/dynamic/${m.key}`)"
          >
            <q-item-section avatar><q-icon :name="m.icon || 'apps'" /></q-item-section>
            <q-item-section>
              <q-item-label>{{ resolveI18n(m.name, locale) }}</q-item-label>
              <!-- 同名模組用積木包名稱區分 -->
              <q-item-label v-if="menuHints.has(m.key)" caption>{{ menuHints.get(m.key) }}</q-item-label>
            </q-item-section>
            <q-tooltip v-if="mini" v-bind="TIP">{{ resolveI18n(m.name, locale) }}</q-tooltip>
          </q-item>
        </template>

        <q-separator class="q-my-sm" />
        <q-item-label header>{{ t('menu.reports') }}</q-item-label>
        <q-item clickable to="/dashboards" v-bind="navActive('/dashboards')" data-testid="dashboards-menu">
          <q-item-section avatar><q-icon name="dashboard" /></q-item-section>
          <q-item-section>{{ t('menu.dashboards') }}</q-item-section>
          <q-tooltip v-if="mini" v-bind="TIP">{{ t('menu.dashboards') }}</q-tooltip>
        </q-item>
        <q-item clickable to="/reports" v-bind="navActive('/reports')" data-testid="reports-menu">
          <q-item-section avatar><q-icon name="bar_chart" /></q-item-section>
          <q-item-section>{{ t('menu.myReports') }}</q-item-section>
          <q-tooltip v-if="mini" v-bind="TIP">{{ t('menu.myReports') }}</q-tooltip>
        </q-item>

        <template v-if="links.length">
          <q-separator class="q-my-sm" />
          <q-item-label header>{{ t('menu.system') }}</q-item-label>
          <q-item v-for="l in links" :key="l.to" clickable :to="l.to" v-bind="navActive(l.to)" :data-testid="l.testid">
            <q-item-section avatar><q-icon :name="l.icon" /></q-item-section>
            <q-item-section>{{ t(l.label) }}</q-item-section>
            <q-tooltip v-if="mini" v-bind="TIP">{{ t(l.label) }}</q-tooltip>
          </q-item>
        </template>
      </q-list>
    </q-drawer>

    <q-page-container>
      <!-- 強制雙因素的寬限期間（帳號安全設計 §8.7）：每頁頂端提示到期日（營運時區）與「現在啟用」 -->
      <q-banner v-if="graceUntil" dense class="bg-warning-soft" data-testid="two-factor-grace">
        {{ t('twoFactor.graceBanner', { date: graceUntil }) }}
        <template #action>
          <q-btn flat dense no-caps color="primary" :label="t('twoFactor.enableNow')" to="/account/security" data-testid="two-factor-grace-enable" />
        </template>
      </q-banner>
      <!-- keyed by user: a new session remounts the page, so it refetches and re-initialises -->
      <router-view :key="identity.userId" />
    </q-page-container>

    <ThemeDialog v-model="themeOpen" />
  </q-layout>
</template>

<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute, useRouter } from 'vue-router';
import { useLogout } from 'src/application/dynamic/queries/auth-queries';
import { useMyMcp, useMyMcpTokens } from 'src/application/dynamic/queries/mcp-queries';
import { useMenu } from 'src/application/dynamic/queries/modules-queries';
import { useMe, useUsers } from 'src/application/dynamic/queries/permissions-queries';
import { useBusinessTimeWatch } from 'src/application/dynamic/queries/use-business-time-watch';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { BRAND_NAME } from 'src/domain/brand';
import { appNameHints, groupMenu, systemLinks } from 'src/domain/dynamic/menu-nav';
import { formatTime } from 'src/domain/ops/ops-format';
import LocaleSwitcher from 'src/presentation/locale/LocaleSwitcher.vue';
import NotificationBell from 'src/presentation/notifications/NotificationBell.vue';
import AppBreadcrumb from 'src/presentation/theme/AppBreadcrumb.vue';
import BrandMark from 'src/presentation/brand/BrandMark.vue';
import CompanyLogo from 'src/presentation/brand/CompanyLogo.vue';
import ThemeDialog from 'src/presentation/theme/ThemeDialog.vue';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useThemeStore } from 'src/stores/use-theme-store';

const { t, locale } = useI18n();
const identity = useIdentityStore();
const theme = useThemeStore();
const themeOpen = ref(false);
/** 有客戶 Logo 時頁首換成公司名稱（沒填就是「公司 Logo」），表匠退到登入頁小字（U-03）；沒有就維持表匠。 */
const brandName = computed(() => (theme.showLogo ? theme.siteName || t('auth.companyLogo') : BRAND_NAME));
const $q = useQuasar();
// 寬螢幕常駐（show-if-above 啟動時展開）；手機與平板是覆蓋式抽屜，預設收合
const drawerOpen = ref(false);
const overlayMode = computed(() => $q.screen.lt.md);
/** 覆蓋式抽屜擋住內容：點選單內任何項目（含目前所在頁，路由不會變）、點遮罩、按 Esc 都關閉。 */
function closeWhenOverlay() { if (overlayMode.value) drawerOpen.value = false; }
function onEscape(e: KeyboardEvent) { if (e.key === 'Escape' && overlayMode.value && drawerOpen.value) drawerOpen.value = false; }
onMounted(() => window.addEventListener('keydown', onEscape));
onBeforeUnmount(() => window.removeEventListener('keydown', onEscape));
const onHeaderResize = (size: { height: number }) => document.documentElement.style.setProperty('--app-header-h', `${size.height}px`);
onBeforeUnmount(() => document.documentElement.style.removeProperty('--app-header-h'));
const router = useRouter();
// 路由 meta `collapseDrawer`（流程圖設計頁）：選單預設收起、可再打開，滑動不會拉出選單（平板的畫布手勢不被搶）；換到沒有這個 meta 的路由恢復原行為。
const collapseDrawer = computed(() => router.currentRoute.value.meta.collapseDrawer === true);
watch(collapseDrawer, (c) => { drawerOpen.value = c ? false : !overlayMode.value; });
// 筆電以上可把常駐選單縮成圖示列（滑過顯示名稱）；偏好記在瀏覽器。覆蓋式抽屜與流程圖設計頁不縮，沿用開關抽屜。
const MINI_KEY = 'menu.mini';
const TIP = { anchor: 'center right', self: 'center left' } as const;
function readMiniPref() { try { return localStorage.getItem(MINI_KEY) === '1'; } catch { return false; } }
const miniPref = ref(readMiniPref());
watch(miniPref, (v) => { try { localStorage.setItem(MINI_KEY, v ? '1' : '0'); } catch { /* 無痕或被封鎖時略過：只是便利功能 */ } });
const miniToggle = computed(() => !overlayMode.value && !collapseDrawer.value);
const mini = computed(() => miniToggle.value && miniPref.value);
function toggleMenu() { if (miniToggle.value) miniPref.value = !miniPref.value; else drawerOpen.value = !drawerOpen.value; }
// 路由 meta `designing`：正在改系統設計，頁首下方加墨色頂條提示
const designing = computed(() => router.currentRoute.value.meta.designing === true);
const logoutMutation = useLogout();
useBusinessTimeWatch();

const { data: menu } = useMenu();
const menuGroups = computed(() => groupMenu(menu.value ?? [], locale.value));
const menuHints = computed(() => appNameHints(menu.value ?? [], locale.value));
const { data: me } = useMe();
const links = computed(() => systemLinks(me.value));
const graceUntil = computed(() => {
  const tf = me.value?.twoFactor;
  return tf?.required && !tf.enabled && tf.graceUntil ? formatTime(tf.graceUntil) : '';
});
// 「AI 存取權杖」入口（MCP 設計 §13.5）：能用就顯示；不能用的原因是管理員關閉、不在可用對象、政策有誤時，只有已經有權杖的人才顯示
// （要能進去看與撤銷）；Demo 站（demoSite、accountBlocked）固定顯示，頁面會說明為什麼不開放。
const mcp = useMyMcp();
const mcpReason = computed(() => mcp.data.value?.reason ?? null);
const needsTokenCheck = computed(() => mcp.data.value?.canUse === false && ['disabled', 'notAllowed', 'policyInvalid'].includes(mcpReason.value ?? ''));
const { data: ownTokens } = useMyMcpTokens(needsTokenCheck);
const showAiEntry = computed(() => mcp.data.value?.canUse === true || ['demoSite', 'accountBlocked'].includes(mcpReason.value ?? '')
  || (needsTokenCheck.value && (ownTokens.value?.length ?? 0) > 0));
const route = useRoute();
/** 明細、新增、編輯與單張報表是和列表並列的路由，vue-router 不會把列表項目算作用中；改用網址前綴判斷，沿用主題的選中樣式。 */
const navActive = (to: string) => ({
  active: route.path === to || route.path.startsWith(`${to}/`),
  activeClass: 'q-router-link--active',
});
const { data: users } = useUsers();
watch(me, (m) => {
  if (!m) return;
  identity.setDemoAccount(m.isDemoAccount === true);
  identity.setNameLimits(m.limits);
}, { immediate: true });
watch(users, (list) => { if (list) identity.setUsers(list); }, { immediate: true });

const logoutError = ref(false);
function logout() {
  logoutError.value = false;
  logoutMutation.mutate(undefined, {
    onSuccess: () => { void router.replace('/login'); },
    onError: () => { logoutError.value = true; },
  });
}
</script>

<style scoped>
.designing-banner {
  background: var(--t-sidebar-bg);
  color: var(--t-sidebar-fg);
  text-align: center;
  font-weight: 700;
  padding: 2px 8px;
}
.brand-link {
  color: inherit;
  text-decoration: none;
  display: flex;
  align-items: center;
  height: 100%;
  width: fit-content;
  min-width: 44px;
  min-height: 44px;
  justify-content: center;
  gap: 0.4em;
  max-width: 100%;
}
/* 剩餘寬度不夠時先縮公司名稱，再等比縮小 Logo，不裁掉 */
.header-logo {
  height: 28px;
  max-width: 180px;
  min-width: 0;
}
.company-name {
  min-width: 0;
  flex-shrink: 1000;
}
@media (max-width: 599px) {
  .header-logo {
    max-width: 120px;
  }
  .company-name {
    display: none;
  }
}
/* 縮成圖示列：Quasar 用 display:none 藏文字，項目就沒有可讀名稱；改成視覺隱藏，螢幕報讀仍唸得到 */
:global(.q-drawer--mini .q-item__section--main) {
  display: block !important;
  position: absolute !important;
  width: 1px;
  height: 1px;
  overflow: hidden;
  clip-path: inset(50%);
  white-space: nowrap;
}
:global(.q-drawer--mini .q-item__section--main .q-item__label) {
  display: block !important;
}
/* #76：頂列按鈕變多後 820 以下放不下品牌字，只留 mark（連結仍有 aria-label 與 title） */
@media (max-width: 1023px) {
  .brand-name {
    display: none;
  }
}
</style>
