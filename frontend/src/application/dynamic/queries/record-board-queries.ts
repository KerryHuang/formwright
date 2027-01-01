import { useQuery } from '@tanstack/vue-query';
import type { Ref } from 'vue';
import type { RecordBoardQuery } from 'src/domain/dynamic/record-board';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useScopedRequest, withForbidden } from './denied-queries';

/**
 * 記錄看板（階段 5 設計 §6.5）。查詢鍵放在 ['records', 模組] 底下：存檔、刪除記錄時清單與看板一起重抓。
 * body 是 undefined（還沒有看板設定）時不查。
 */
export function useRecordBoard(moduleKey: Ref<string>, body: Ref<RecordBoardQuery | undefined>) {
  return withForbidden(['records', moduleKey, 'board', body], (o, keepPrevious) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getRecordBoard(moduleKey.value, body.value!),
    enabled: () => !!body.value,
    placeholderData: keepPrevious,
  }), 2);
}

/** 某一欄的下一頁：不進快取，由看板元件接到該欄後面；被拒時整份清單與看板算無權限。 */
export function useRecordBoardPage() {
  const request = useScopedRequest();
  return (moduleKey: string, column: string, body: RecordBoardQuery) =>
    request(['records', moduleKey], () => dynamicApi.getRecordBoardPage(moduleKey, column, body));
}
