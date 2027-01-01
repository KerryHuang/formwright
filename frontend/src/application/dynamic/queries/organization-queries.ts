import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import type { DepartmentInput } from 'src/domain/dynamic/organization';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { withForbidden } from './denied-queries';

export function useDepartments() {
  return useQuery({ queryKey: ['departments'], queryFn: dynamicApi.getDepartments });
}

/** 組織頁的人員清單；只有系統管理員與「組織管理」持有者讀得到，其他人 403（頁面拿它判斷能不能用）。 */
export function useOrganizationPeople() {
  return withForbidden(['organization-people'], (o) => useQuery({ ...o, queryFn: dynamicApi.getOrganizationPeople }));
}

/** Departments carry member ids and people carry departmentId, so all three change together. */
function useOrgMutation<V>(fn: (v: V) => Promise<unknown>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: () => Promise.all(['departments', 'admin-users', 'organization-people'].map((k) => qc.invalidateQueries({ queryKey: [k] }))),
  });
}

export const useCreateDepartment = () => useOrgMutation((body: DepartmentInput) => dynamicApi.createDepartment(body));
export const useUpdateDepartment = () =>
  useOrgMutation((v: { id: number; body: DepartmentInput }) => dynamicApi.updateDepartment(v.id, v.body));
export const useDeleteDepartment = () => useOrgMutation((id: number) => dynamicApi.deleteDepartment(id));
export const useSetUserDepartment = () =>
  useOrgMutation((v: { userId: string; departmentId: number | null }) => dynamicApi.setUserDepartment(v.userId, v.departmentId));
