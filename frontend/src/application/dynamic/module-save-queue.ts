import type { QueryClient } from '@tanstack/vue-query';
import type { I18nText, ModuleDetail } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';

export type ModulePatch = { name?: I18nText; titleFieldId?: number; titleTemplate?: string; icon?: string; section?: I18nText; tasksEnabled?: boolean };
/** `savedAt`：存檔成功當下的模組快取版本；還沒成功是 undefined。 */
type Save = { key: string; loaded: ModuleDetail; patch: ModulePatch; savedAt?: string };

// 跟著 QueryClient 而不是頁面元件：離頁再進來時，新的存檔仍排在還沒送完的後面，舊值不會晚到蓋回新值
const stores = new WeakMap<QueryClient, { saves: Save[]; queues: Map<string, Promise<unknown>> }>();
const overlay = (base: ModuleDetail, list: Save[]): ModuleDetail => list.reduce((m, s) => ({ ...m, ...s.patch }), base);

/** 模組設定存檔：每次送整個模組，所以用最新已知值組內容，而不是只看查詢快取；同一模組一次送一個。 */
export function moduleSaveQueue(qc: QueryClient) {
  const store = stores.get(qc) ?? { saves: [], queues: new Map<string, Promise<unknown>>() };
  stores.set(qc, store);
  const version = (key: string) => {
    const state = qc.getQueryState(['module', key]);
    return `${state?.dataUpdateCount}:${state?.dataUpdatedAt}`;
  };
  // 排隊中、送出中，以及成功後模組還沒重抓回來的；重抓回來後以伺服器為準，別處的修改不被舊的暫存值蓋掉
  const live = (s: Save) => s.savedAt === undefined || s.savedAt === version(s.key);

  async function send(save: Save) {
    const upToThis = store.saves.slice(0, store.saves.indexOf(save) + 1).filter((s) => s.key === save.key && live(s));
    const m = overlay(qc.getQueryData<ModuleDetail>(['module', save.key]) ?? save.loaded, upToThis);
    try {
      await dynamicApi.updateModule(save.key, {
        name: m.name, icon: m.icon, section: m.section, titleFieldId: m.titleFieldId, titleTemplate: m.titleTemplate, tasksEnabled: m.tasksEnabled,
      });
    } catch (e) {
      store.saves = store.saves.filter((s) => s !== save); // 沒存成功的值不能帶進下一次存檔
      throw e;
    }
    save.savedAt = version(save.key);
  }

  return {
    latest: (key: string, base: ModuleDetail) => overlay(base, store.saves.filter((s) => s.key === key && live(s))),
    put(key: string, loaded: ModuleDetail, patch: ModulePatch): Promise<void> {
      const save: Save = { key, loaded, patch };
      store.saves = [...store.saves.filter(live), save];
      const sent = (store.queues.get(key) ?? Promise.resolve()).then(() => send(save));
      store.queues.set(key, sent.catch(() => {}));
      return sent;
    },
  };
}
