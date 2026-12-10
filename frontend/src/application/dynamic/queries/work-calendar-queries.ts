import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import type { CalendarDayKind, WorkScheduleInput } from 'src/domain/dynamic/work-calendar-types';
import type { I18nText } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';

// 核心工作日曆（HRM 設計 §6.2）：班別與例外日。改了日曆，用到日曆函數的公式值下次存檔才重算，記錄快取不必失效。
const KEY = ['work-calendar'];

/** 例外日一年頂多幾十筆，整張一次讀回，月曆翻頁不再查。 */
export const useWorkCalendar = () => useQuery({ queryKey: KEY, queryFn: () => dynamicApi.getWorkCalendar() });

function useInvalidate() {
  const qc = useQueryClient();
  return () => qc.invalidateQueries({ queryKey: KEY });
}

export function useSaveWorkSchedule() {
  const invalidate = useInvalidate();
  return useMutation({
    mutationFn: (v: { id?: number; body: WorkScheduleInput }) =>
      v.id ? dynamicApi.updateWorkSchedule(v.id, v.body) : dynamicApi.createWorkSchedule(v.body),
    onSuccess: invalidate,
  });
}

export function useDeleteWorkSchedule() {
  const invalidate = useInvalidate();
  return useMutation({ mutationFn: (id: number) => dynamicApi.deleteWorkSchedule(id), onSuccess: invalidate });
}

export function useSetCalendarDay() {
  const invalidate = useInvalidate();
  return useMutation({
    mutationFn: (v: { date: string; kind: CalendarDayKind | null; name: I18nText }) => dynamicApi.setCalendarDay(v.date, { kind: v.kind, name: v.name }),
    onSuccess: invalidate,
  });
}

export function useImportWorkCalendar() {
  const invalidate = useInvalidate();
  return useMutation({
    /** 不帶 fingerprint 是預覽；帶預覽回傳的 fingerprint 是確認寫入。 */
    mutationFn: (v: { file: File; fingerprint?: string }) => dynamicApi.importWorkCalendar(v.file, v.fingerprint),
    onSuccess: (_r, v) => (v.fingerprint !== undefined ? invalidate() : undefined),
  });
}
