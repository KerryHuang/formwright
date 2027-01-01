import { keepPreviousData, useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/vue-query';
import { computed, toValue, type MaybeRefOrGetter } from 'vue';
import { isTaskHidden, type TaskInput, type TaskListFilter, type TaskListTab, type TaskPatch } from 'src/domain/dynamic/task-types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import { hideDenied } from './denied-queries';

export function useMyTasks(tab: MaybeRefOrGetter<TaskListTab>, filter: MaybeRefOrGetter<TaskListFilter>, page: MaybeRefOrGetter<number>, enabled: MaybeRefOrGetter<boolean> = true) {
  return useQuery({
    queryKey: computed(() => ['tasks', toValue(tab), toValue(filter), toValue(page)]),
    queryFn: () => dynamicApi.getMyTasks(toValue(tab), toValue(filter), toValue(page)),
    enabled: computed(() => toValue(enabled)),
    placeholderData: keepPreviousData,
  });
}

/** `subordinates` decides whether the "subordinates' tasks" tab exists; the answer rarely changes, so it is kept for a minute. */
export function useTaskCapabilities() {
  return useQuery({ queryKey: ['task-capabilities'], queryFn: dynamicApi.getTaskCapabilities, staleTime: 60_000 });
}

export function useTaskSummary() {
  return useQuery({ queryKey: ['task-summary'], queryFn: dynamicApi.getTaskSummary });
}

/** `id` null (dialog closed) keeps the query off. */
export function useTask(id: MaybeRefOrGetter<number | null>) {
  return hideDenied(computed(() => ['task', toValue(id)]), (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getTask(toValue(id)!),
    enabled: computed(() => toValue(id) !== null),
    retry: false,
  }));
}

export function useRecordTasks(recordId: MaybeRefOrGetter<number>) {
  return hideDenied(computed(() => ['record-tasks', toValue(recordId)]), (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getRecordTasks(toValue(recordId)),
    enabled: computed(() => Number.isFinite(toValue(recordId))),
  }));
}

export function useTaskComments(id: MaybeRefOrGetter<number | null>) {
  return hideDenied(computed(() => ['task-comments', toValue(id)]), (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getTaskComments(toValue(id)!),
    enabled: computed(() => toValue(id) !== null),
  }));
}

/** Typing "@abc" asks the server for at most 20 active users; empty keyword lists the first ones. */
export function useMentionCandidates(keyword: MaybeRefOrGetter<string | null>) {
  return useQuery({
    queryKey: computed(() => ['mention-candidates', toValue(keyword)]),
    queryFn: () => dynamicApi.getMentionCandidates(toValue(keyword) ?? ''),
    enabled: computed(() => toValue(keyword) !== null),
    staleTime: 30_000,
    placeholderData: keepPreviousData,
  });
}

/** Every task change touches the lists, the counters, the open task, the record block and the timeline. */
export function invalidateTasks(qc: QueryClient, id?: number, opts: { board?: boolean } = {}) {
  return Promise.all([
    qc.invalidateQueries({ queryKey: ['tasks'] }),
    qc.invalidateQueries({ queryKey: ['task-summary'] }),
    ...(opts.board === false ? [] : [qc.invalidateQueries({ queryKey: ['task-board'] })]),
    qc.invalidateQueries({ queryKey: ['record-tasks'] }),
    ...(id === undefined ? [] : [
      qc.invalidateQueries({ queryKey: ['task', id] }),
      qc.invalidateQueries({ queryKey: ['task-comments', id] }),
    ]),
  ]);
}

export function useCreateTask() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { recordId?: number; body: TaskInput }) =>
      i.recordId === undefined ? dynamicApi.createTask(i.body) : dynamicApi.createRecordTask(i.recordId, i.body),
    onSuccess: (t) => invalidateTasks(qc, t.id),
  });
}

/** Adds a subtask under a parent; the parent's detail (list, progress, timeline) and every list refresh. */
export function useCreateSubtask() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { parentId: number; body: TaskInput }) => dynamicApi.createSubtask(i.parentId, i.body),
    onSuccess: (_t, i) => invalidateTasks(qc, i.parentId),
  });
}

export function useUpdateTask() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { id: number; patch: TaskPatch }) => dynamicApi.updateTask(i.id, i.patch),
    onSuccess: (result, i) => {
      if (!isTaskHidden(result)) return invalidateTasks(qc, i.id);
      // Moved out of the caller's scope: refetching the task or its timeline would only 404, so drop them instead
      qc.removeQueries({ queryKey: ['task', i.id] });
      qc.removeQueries({ queryKey: ['task-comments', i.id] });
      return invalidateTasks(qc);
    },
    // Someone else changed the task first (409 stale): refetch so the next save carries the new version
    onError: (e, i) => {
      const err = e as unknown as ApiError | null;
      if (err?.status === 409 && err.code === 'stale') void invalidateTasks(qc, i.id);
    },
  });
}

/** Puts a task back where a manager's reassignment took it; every task list refreshes like any other task change. */
export function useUndoReassign() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { id: number; undoToken: string }) => dynamicApi.undoReassign(i.id, i.undoToken),
    onSuccess: (_t, i) => invalidateTasks(qc, i.id),
  });
}

/** Applying a template creates tasks, so every task list refreshes like any other task change. */
export function useApplyTaskRule() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { recordId: number; ruleKey: string }) => dynamicApi.applyTaskRule(i.recordId, i.ruleKey),
    onSuccess: () => invalidateTasks(qc),
  });
}

export function useDeleteTask() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (id: number) => dynamicApi.deleteTask(id),
    onSuccess: (_d, id) => {
      qc.removeQueries({ queryKey: ['task', id] });
      return invalidateTasks(qc);
    },
  });
}

export function useAddTaskComment() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { id: number; body: string; files: File[] }) =>
      i.files.length ? dynamicApi.addTaskCommentWithFiles(i.id, i.body, i.files) : dynamicApi.addTaskComment(i.id, i.body),
    onSuccess: (_c, i) => invalidateTasks(qc, i.id),
  });
}

export function useWithdrawTaskComment() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { id: number; commentId: number }) => dynamicApi.withdrawTaskComment(i.id, i.commentId),
    onSuccess: (_c, i) => invalidateTasks(qc, i.id),
  });
}
