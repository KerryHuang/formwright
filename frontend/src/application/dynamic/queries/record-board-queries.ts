import { keepPreviousData, useQuery } from '@tanstack/vue-query';
import type { Ref } from 'vue';
import type { RecordBoardQuery } from 'src/domain/dynamic/record-board';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { withForbidden } from './denied-queries';

/**
 * 記錄看板（階段 5 設計 §6.5）。查詢鍵放在 ['records', 模組] 底下：存檔、刪除記錄時清單與看板一起重抓。
 * body 是 undefined（還沒有看板設定）時不查。
 */
export function useRecordBoard(moduleKey: Ref<string>, body: Ref<RecordBoardQuery | undefined>) {
  return withForbidden(['records', moduleKey, 'board', body], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getRecordBoard(moduleKey.value, body.value!),
    enabled: () => !!body.value,
    placeholderData: keepPreviousData,
  }), 2);
}

/** 某一欄的下一頁：不進快取，由看板元件接到該欄後面。 */
export const loadRecordBoardPage = (moduleKey: string, column: string, body: RecordBoardQuery) =>
  dynamicApi.getRecordBoardPage(moduleKey, column, body);
