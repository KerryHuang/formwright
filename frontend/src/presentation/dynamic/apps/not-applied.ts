import { useI18n } from 'vue-i18n';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { I18nText } from 'src/domain/dynamic/types';
import { joinList } from 'src/i18n/translate';
import type { GroupMapNotApplied } from 'src/services/api/dynamic-api';

/** 「不會套用的項目」的一行字：調整群組對應、開啟與更新積木包共用。 */
export function useNotApplied() {
  const { t, locale } = useI18n();
  const name = (n: I18nText) => resolveI18n(n, locale.value);
  const scopeName = (s: string) => t(`designer.permissions.scope${s[0]!.toUpperCase()}${s.slice(1)}`);
  const grant = (a: string) => t(`apps.upgrade.effect.${a}`);
  const path = (module: I18nText, field?: I18nText | null) =>
    (field ? t('apps.detail.groupMap.fieldPath', { module: name(module), field: name(field) }) : name(module));
  function notAppliedLine(n: GroupMapNotApplied) {
    const reason = t(`apps.detail.groupMap.reason.${n.reason}`);
    if (n.kind === 'access') {
      return t('apps.detail.groupMap.refusedAccess', {
        module: name(n.moduleName), actions: joinList((n.actions ?? []).map(grant)),
        scope: n.wanted ? scopeName(n.wanted) : joinList((n.scopes ?? []).map(scopeName)), reason,
      });
    }
    const field = path(n.moduleName, n.name);
    return t('apps.detail.groupMap.refusedItem', { item: n.wanted ? t('apps.detail.groupMap.fieldSet', { field, after: grant(n.wanted) }) : field, reason });
  }
  return { scopeName, grant, path, notAppliedLine };
}
