import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import { afterEach, describe, expect, it } from 'vitest';
import { ref, type Ref } from 'vue';
import { HttpFail, mockHttp } from 'src/test-utils/mock-http';
import { useDeniedKey } from './denied-queries';

// #634：當選單、名單、預覽用的查詢被拒之後，用它的地方拿不到先前的資料；接著又失敗也一樣，再次讀到才有。
type Masked = { data: Ref<unknown>; forbidden: Ref<boolean>; gone: Ref<boolean> };
const modules = import.meta.glob<Record<string, (...args: unknown[]) => Masked>>(['./*-queries.ts', '!./denied-queries.ts'], { eager: true });
const sources = import.meta.glob<string>(['./*-queries.ts', '!./denied-queries.ts'], { eager: true, query: '?raw', import: 'default' });
const on = ref(true);

/** 查詢 → 呼叫它要給的參數。新增 `hideDenied` 的查詢沒列進來，下面的清單測試會失敗。 */
const ARGS: Record<string, unknown[]> = {
  useAdminUsers: [], useAdminGroups: [], useGroupImpact: [1], useApprovalFlows: ['m'], useRecordApproval: [5], useApprovalPreview: [5, 12], useAppPackages: [], useApps: [], useAppGroupMap: [ref('crm')],
  useConversions: [], useConversionWhereOptions: [ref('m'), ref('zh-TW')], useConversionGroupOptions: [ref('m'), ref('n'), ref('zh-TW')], useRecordConversions: [ref(5)],
  useDashboards: [], useDeletedBatch: [ref(1)], useRecordLedger: [5], useRecordEffects: [5], useDesignScopes: [on], useModules: [], useModuleDetail: [ref('m')],
  useAnnotationEligibility: [ref('m'), ref('text'), ref(1)], useRollupSources: [ref('m')], useOrganizationPeople: [], useGroups: [], useModulePolicies: ['m'],
  usePrintTemplates: ['m', 5], useEntities: [], useRelatedTabs: [ref(5)], useReports: [], useReportCatalogModules: ['zh-TW'], useReportDatasets: ['zh-TW'],
  useSourceCatalog: [undefined, 'm', 'zh-TW'], useTaskView: [1], useBoardColumns: [{ viewId: 1 }], useGantt: [{ viewId: 1 }], useTask: [1], useRecordTasks: [5], useTaskComments: [1], useTemplates: [], useViews: [ref('m')], useWorkflowQuery: ['m'],
  useIncident: [1], useAuditEntry: [1], useBackupRun: [1], useOpsCenterSentItem: [1], useDrillCard: [1, 'c', ['k'], null, 'zh-TW'], useDrillReport: [1, ['k'], 'zh-TW'],
  useReportShareTargets: [], useConversionInputs: [ref(5), ref('k'), on],
};
const hooks = Object.assign({}, ...Object.values(modules)) as Record<string, (...args: unknown[]) => Masked>;

let reply: unknown;
let wrapper: ReturnType<typeof mount> | undefined;
afterEach(() => wrapper?.unmount());
function use<T>(setup: () => T) {
  mockHttp(() => reply);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, retryDelay: 0 } } });
  let result!: T;
  wrapper = mount({ setup() { result = setup(); return () => null; } }, { global: { plugins: [createPinia(), [VueQueryPlugin, { queryClient: client }]] } });
  const answer = async (next: unknown) => {
    reply = next;
    await client.refetchQueries();
    await flushPromises();
  };
  return { result, answer, client };
}

describe('hideDenied（#634）', () => {
  it('每個用 hideDenied 的查詢都在清單裡', () => {
    const found = Object.values(sources).flatMap((src) => src.split(/\nexport (?:function|const) /).slice(1)
      .filter((body) => body.split('\n}')[0]!.includes('return hideDenied(')).map((body) => /^\w+/.exec(body)![0]));
    expect(found.sort()).toEqual(Object.keys(ARGS).sort());
  });

  it.each(Object.keys(ARGS))('%s：403 之後沒有資料，又 500 也沒有，再次讀到才有', async (name) => {
    reply = [];
    const { result, answer } = use(() => hooks[name]!(...ARGS[name]!));
    await flushPromises();
    const first = result.data.value;
    expect(first).toBeDefined();
    await answer(new HttpFail(500, {})); // 沒被拒過：一時失敗仍用先前的資料
    expect(result.data.value).toEqual(first);
    for (const next of [new HttpFail(403, {}), new HttpFail(500, {})]) {
      await answer(next);
      expect(result.data.value).toBeUndefined();
      expect(result.forbidden.value).toBe(true);
    }
    await answer([]);
    expect(result.data.value).toEqual(first);
  });

  // useWorkflowQuery：後端用 404 表示「這個模組沒有流程」，查詢回 null，不是看不到
  it.each(Object.keys(ARGS).filter((name) => name !== 'useWorkflowQuery'))('%s：讀到過又回 404 之後沒有資料，又 500、離開再回來也沒有，再次讀到才有（#634）', async (name) => {
    reply = [];
    const { result, answer, client } = use(() => hooks[name]!(...ARGS[name]!));
    await flushPromises();
    const first = result.data.value;
    expect(first).toBeDefined();
    for (const status of [404, 500]) {
      await answer(new HttpFail(status, {}));
      expect(result.data.value).toBeUndefined();
      expect(result.gone.value).toBe(true);
    }
    wrapper!.unmount();
    let again!: Masked;
    wrapper = mount({ setup() { again = hooks[name]!(...ARGS[name]!); return () => null; } }, { global: { plugins: [createPinia(), [VueQueryPlugin, { queryClient: client }]] } });
    await flushPromises();
    expect(again.data.value).toBeUndefined();
    reply = [];
    await client.refetchQueries();
    await flushPromises();
    expect(again.data.value).toEqual(first);
  });

  it('useDeniedKey：一次查好幾份的地方，問得到同一個查詢鍵的結論', async () => {
    reply = [];
    const { result, answer } = use(() => ({ detail: hooks.useModuleDetail!(ref('m')), isDenied: useDeniedKey() }));
    await flushPromises();
    expect(result.isDenied(['module', 'm'])).toBe(false);
    await answer(new HttpFail(403, {}));
    expect(result.isDenied(['module', 'm'])).toBe(true);
    expect(result.isDenied(['module', 'n'])).toBe(false);
  });
});
