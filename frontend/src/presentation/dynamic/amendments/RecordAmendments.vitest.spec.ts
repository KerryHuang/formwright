import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { RecordAmendment } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import RecordAmendments from './RecordAmendments.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { recordAmendments: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const amendment = (p: Partial<RecordAmendment>): RecordAmendment => ({
  seq: 1, reason: '延交期', openedUserId: 'u1', openedUserName: '王小明', openedTime: '2030-01-02T03:04:00',
  closedUserId: 'u2', closedUserName: '李大華', closedTime: '2030-01-03T04:05:00', closedTo: '已確認', closedByCancel: false,
  diff: { header: [], lines: [], notifyGroupsEmpty: false }, ...p,
});

async function mountList(items: RecordAmendment[]) {
  api.recordAmendments.mockResolvedValue(items);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(RecordAmendments, {
    props: { recordId: 7 },
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return w;
}

describe('RecordAmendments（s2f §4.7）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('依序號列卡片，帶原因、開始與確認的人和時間', async () => {
    const w = await mountList([amendment({ seq: 2, reason: '10 → 12' }), amendment({ seq: 1 })]);
    expect(api.recordAmendments).toHaveBeenCalledWith(7, 'zh-TW');
    const cards = w.findAll('[data-testid="amendment-card"]');
    expect(cards.map((c) => c.find('[data-testid="amendment-title"]').text())).toEqual(['第 1 次變更', '第 2 次變更']);
    expect(cards[0]!.text()).toContain('延交期');
    expect(cards[0]!.text()).toContain('王小明 於 2030-01-02 03:04 開始');
    expect(cards[0]!.text()).toContain('李大華 於 2030-01-03 04:05 確認');
  });

  it('差異列出表頭與明細，新增、刪除列有標籤，無權限欄位顯示「（無權限）」', async () => {
    const w = await mountList([amendment({
      diff: {
        header: [{ fieldKey: 'f_1', fieldLabel: '交期', oldText: '2030-04-01', newText: '2030-04-15', masked: false }],
        lines: [
          { moduleKey: 'ol', rowId: 1, seq: 1, title: '螺絲', kind: 'modified', fields: [{ fieldKey: 'f_2', fieldLabel: '單價', oldText: null, newText: null, masked: true }] },
          { moduleKey: 'ol', rowId: 2, seq: 2, title: '墊片', kind: 'added', fields: [] },
          { moduleKey: 'ol', rowId: 3, seq: 3, title: '螺帽', kind: 'removed', fields: [] },
        ],
        notifyGroupsEmpty: false,
      },
    })]);
    const text = w.text();
    expect(text).toContain('交期');
    expect(text).toContain('2030-04-01 → 2030-04-15');
    expect(text).toContain('單價');
    expect(text).toContain('（無權限）');
    expect(w.find('[data-testid="amendment-line-added"]').text()).toContain('墊片');
    expect(w.find('[data-testid="amendment-line-added"]').text()).toContain('新增');
    expect(w.find('[data-testid="amendment-line-removed"]').text()).toContain('刪除');
  });

  it('通知群組沒有成員時提示；以取消結束時標明；沒有差異寫「沒有改動」', async () => {
    const w = await mountList([
      amendment({ seq: 1, diff: { header: [], lines: [], notifyGroupsEmpty: true } }),
      amendment({ seq: 2, closedByCancel: true, closedTo: '已取消', diff: null }),
    ]);
    expect(w.find('[data-testid="amendment-groups-empty"]').text()).toBe('通知對象群組沒有成員');
    expect(w.text()).toContain('以取消結束');
    expect(w.text()).toContain('沒有改動');
  });

  it('進行中的變更沒有確認者，標「進行中」', async () => {
    const w = await mountList([amendment({ closedUserId: null, closedUserName: null, closedTime: null, closedTo: null, diff: null })]);
    expect(w.text()).toContain('進行中');
    expect(w.text()).not.toContain('確認');
  });

  it('不用表格（390 寬度也是卡片，不橫捲）', async () => {
    const w = await mountList([amendment({ diff: { header: [{ fieldKey: 'f_1', fieldLabel: '交期', oldText: 'a', newText: 'b', masked: false }], lines: [], notifyGroupsEmpty: false } })]);
    expect(w.find('table').exists()).toBe(false);
    expect(w.findAll('[data-testid="amendment-card"]')).toHaveLength(1);
  });
});
