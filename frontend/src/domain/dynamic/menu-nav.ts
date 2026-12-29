import { resolveI18n } from './i18n-text';
import { localeSource } from './locale-source';
import type { MenuItem, Me } from './types';

export interface MenuGroup {
  /** The zh-TW section text: the same section from different apps forms one group. undefined = unsectioned. */
  key: string | undefined;
  /** Display title in the current locale, taken from the group's first module. */
  title: string | undefined;
  items: MenuItem[];
  /** The trailing group of modules whose app is closed (read-only). */
  closed?: boolean;
}

/**
 * Unsectioned items form the leading group (title undefined); sections follow by their zh-TW text in every locale,
 * so the order does not jump when switching language; /menu order holds inside a group.
 * Items of closed apps are pulled out into one trailing group so they never mix with writable modules.
 */
export function groupMenu(items: MenuItem[], locale: string): MenuGroup[] {
  const groups = new Map<string | undefined, MenuItem[]>();
  const closed: MenuItem[] = [];
  for (const m of items) {
    if (m.closed) { closed.push(m); continue; }
    // 分組鍵：繁中，沒有繁中就用已安裝語系順序第一個有值的（必填語系可能不含繁中）
    const key = m.section?.['zh-TW'] || localeSource().installedLocales().map((l) => m.section?.[l]).find((v) => !!v) || undefined;
    const g = groups.get(key);
    if (g) g.push(m); else groups.set(key, [m]);
  }
  const open: MenuGroup[] = [...groups.entries()]
    .map(([key, list]) => ({ key, title: key === undefined ? undefined : resolveI18n(list[0]!.section, locale), items: list }))
    .sort((a, b) => (a.key === undefined ? -1 : b.key === undefined ? 1 : a.key.localeCompare(b.key)));
  return closed.length ? [...open, { key: undefined, title: undefined, items: closed, closed: true }] : open;
}

/**
 * 模組鍵 → 要加在名稱旁的積木包名稱（目前語系）。整份選單（不限分組）裡解析後的名稱相同的項目有兩個以上時，
 * 其中屬於積木包的才有小字；沒有同名、或不屬於任何積木包的不在結果裡。
 */
export function appNameHints(items: Pick<MenuItem, 'key' | 'name' | 'appName'>[], locale: string): Map<string, string> {
  const named = items.map((m) => ({ m, name: resolveI18n(m.name, locale) }));
  const count = new Map<string, number>();
  for (const { name } of named) count.set(name, (count.get(name) ?? 0) + 1);
  return new Map(named.flatMap(({ m, name }) => (count.get(name)! > 1 && m.appName ? [[m.key, resolveI18n(m.appName, locale)] as const] : [])));
}

export interface SystemLink {
  to: string;
  /** i18n key */
  label: string;
  icon: string;
  testid: string;
}

/** 系統管理 entries the signed-in user may see (the side menu). */
export function systemLinks(me: Pick<Me, 'isSystemAdmin' | 'designer' | 'periodLocks' | 'organizationAdmin'> | undefined): SystemLink[] {
  if (!me) return [];
  const links: SystemLink[] = [];
  if (me.isSystemAdmin) {
    links.push(
      { to: '/system/users', label: 'menu.users', icon: 'person', testid: 'users-menu' },
      { to: '/system/groups', label: 'menu.groups', icon: 'groups', testid: 'groups-menu' },
      { to: '/system/organization', label: 'menu.organization', icon: 'account_tree', testid: 'organization-menu' },
      { to: '/system/work-calendar', label: 'menu.workCalendar', icon: 'calendar_month', testid: 'work-calendar-menu' },
      { to: '/system/dashboards', label: 'menu.dashboardsAdmin', icon: 'space_dashboard', testid: 'dashboards-admin-menu' },
      { to: '/system/appearance', label: 'theme.adminMenu', icon: 'palette', testid: 'appearance-menu' },
      { to: '/system/policies', label: 'policies.menu', icon: 'tune', testid: 'policies-menu' },
      { to: '/system/locales', label: 'menu.locales', icon: 'translate', testid: 'locales-menu' },
      { to: '/system/mail', label: 'menu.mail', icon: 'mail', testid: 'mail-menu' },
      { to: '/system/data-feeds', label: 'menu.dataFeeds', icon: 'sync', testid: 'data-feeds-menu' },
      { to: '/system/plans', label: 'menu.plans', icon: 'event_repeat', testid: 'plans-menu' },
      { to: '/system/period-locks', label: 'menu.periodLocks', icon: 'event_busy', testid: 'period-locks-menu' },
      { to: '/system/ops', label: 'menu.ops', icon: 'monitor_heart', testid: 'ops-menu' },
      { to: '/system/audit', label: 'menu.audit', icon: 'fact_check', testid: 'audit-menu' },
      { to: '/system/ai-access', label: 'menu.aiAccess', icon: 'smart_toy', testid: 'ai-access-menu' },
    );
  }
  else {
    // 非管理員的「組織管理」持有者（HRM 設計 §7.3）：看得到組織與工作日曆
    if (me.organizationAdmin) {
      links.push(
        { to: '/system/organization', label: 'menu.organization', icon: 'account_tree', testid: 'organization-menu' },
        { to: '/system/work-calendar', label: 'menu.workCalendar', icon: 'calendar_month', testid: 'work-calendar-menu' },
      );
    }
    // 非管理員有鎖定或解鎖授權時，系統管理看得到這一項（s3b §12.2）
    if (me.periodLocks) links.push({ to: '/system/period-locks', label: 'menu.periodLocks', icon: 'event_busy', testid: 'period-locks-menu' });
  }
  if (me.isSystemAdmin && me.designer.read)
    links.push({ to: '/system/apps', label: 'menu.apps', icon: 'inventory_2', testid: 'apps-menu' });
  if (me.designer.read) {
    links.push(
      { to: '/system/dynamic-modules', label: 'menu.dynamicModules', icon: 'design_services', testid: 'designer-menu' },
      { to: '/system/conversions', label: 'menu.conversions', icon: 'swap_horiz', testid: 'conversions-menu' },
      { to: '/system/demo-data', label: 'menu.demoData', icon: 'dataset', testid: 'demo-data-menu' },
    );
  }
  return links;
}
