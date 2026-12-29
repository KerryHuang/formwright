import { flushPromises, type mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi, type UpgradePreview } from 'src/services/api/dynamic-api';
import { mountUpgradePage } from 'src/test-utils/mount-upgrade-page';
import AppUpgradePage from './AppUpgradePage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    previewAppUpgrade: vi.fn(), applyAppUpgrade: vi.fn(), getAdminGroups: vi.fn(), getApps: vi.fn(),
    exportApp: vi.fn(), getAppExportWarnings: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);

const PREVIEW: UpgradePreview = {
  app: 'crm', name: { 'zh-TW': '客戶' }, fromVersion: '1.0.0', toVersion: '1.1.0', hasBaseline: true, token: 't1', canApply: false,
  blockers: [], groups: [], keyConflicts: [], counts: {}, masters: [], warnings: [], items: [],
};

let mounted: ReturnType<typeof mount> | undefined;
const find = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const findAll = (id: string) => [...document.body.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`)];
const download = async () => { find('upgrade-download')!.click(); await flushPromises(); };

describe('AppUpgradePage 匯出的補值清單 (#128)', () => {
  let clicked: string[] = [];
  beforeEach(async () => {
    vi.clearAllMocks();
    clicked = [];
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) { clicked.push(this.download); });
    api.previewAppUpgrade.mockResolvedValue(PREVIEW);
    api.getAdminGroups.mockResolvedValue([] as never);
    api.getApps.mockResolvedValue([] as never);
    api.exportApp.mockResolvedValue({ blob: new Blob(['{}']), fileName: 'crm.app.json', warningCount: 3 });
    api.getAppExportWarnings.mockResolvedValue({
      warnings: ['a', 'b', 'c'],
      nameFills: [{ kind: 'Report', names: ['Phân bố'] }, { kind: 'Field', names: ['文件 / Ghi chú', '文件 / Mã'] }],
      otherWarnings: [],
    });
    mounted = await mountUpgradePage(AppUpgradePage, 'crm');
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; vi.restoreAllMocks(); });

  it('下載後跳出對話框，依類別分組列出全部名稱，可關閉', async () => {
    await download();
    expect(clicked).toEqual(['crm.app.json']);
    expect(api.getAppExportWarnings).toHaveBeenCalledWith('crm');
    const groups = findAll('export-fill-group');
    expect(groups.map((g) => g.querySelector('[data-testid="export-fill-kind"]')!.textContent!.trim())).toEqual(['報表（1）', '欄位（2）']);
    expect(findAll('export-fill-name').map((n) => n.textContent!.trim())).toEqual(['Phân bố', '文件 / Ghi chú', '文件 / Mã']);

    find('export-fill-close')!.click();
    await vi.waitFor(() => expect(find('export-fill-dialog')).toBeNull());
  });

  it('沒有警告：不取清單、不跳對話框', async () => {
    api.exportApp.mockResolvedValue({ blob: new Blob(['{}']), fileName: 'crm.app.json', warningCount: 0 });
    await download();
    expect(clicked).toEqual(['crm.app.json']);
    expect(api.getAppExportWarnings).not.toHaveBeenCalled();
    expect(find('export-fill-dialog')).toBeNull();
  });

  it('只有其他警告（略過的設定等）：同一個對話框列出，不寫補值的說明（#191）', async () => {
    api.getAppExportWarnings.mockResolvedValue({ warnings: ['略過一個設定', '另一個設定'], nameFills: [], otherWarnings: ['略過一個設定', '另一個設定'] });
    await download();
    expect(findAll('export-other-warning').map((n) => n.textContent!.trim())).toEqual(['略過一個設定', '另一個設定']);
    const text = find('export-fill-dialog')!.textContent!;
    expect(text).toContain('匯出警告');
    expect(text).not.toContain('匯出時補了繁體中文的名稱');
    expect(text).not.toContain('下列名稱沒有繁體中文');
    expect(findAll('export-fill-group')).toEqual([]);

    find('export-fill-close')!.click();
    await vi.waitFor(() => expect(find('export-fill-dialog')).toBeNull());
  });

  it('補值名稱與其他警告分開列（#191）', async () => {
    api.getAppExportWarnings.mockResolvedValue({
      warnings: ['略過一個設定', '補值警告'], nameFills: [{ kind: 'Report', names: ['Phân bố'] }], otherWarnings: ['略過一個設定'],
    });
    await download();
    const text = find('export-fill-dialog')!.textContent!;
    expect(text).toContain('下列名稱沒有繁體中文');
    expect(text).toContain('其他匯出警告（1）');
    expect(findAll('export-fill-name').map((n) => n.textContent!.trim())).toEqual(['Phân bố']);
    expect(findAll('export-other-warning').map((n) => n.textContent!.trim())).toEqual(['略過一個設定']);
  });

  it.each([[403, '沒有權限'], [400, '內容不合'], [409, '名稱不完整']])('匯出被擋（%i）：提示原因，不下載檔案、不取清單', async (status, message) => {
    api.exportApp.mockRejectedValue({ status, message });
    await download();
    expect(clicked).toEqual([]);
    expect(api.getAppExportWarnings).not.toHaveBeenCalled();
    expect(find('export-fill-dialog')).toBeNull();
    expect((find('upgrade-download') as HTMLButtonElement).disabled).toBe(false);
  });

  it('清單取不到：檔案照樣下載，提示取不到清單', async () => {
    api.getAppExportWarnings.mockRejectedValue(new Error('伺服器忙線'));
    const notify = vi.spyOn(mounted!.findComponent(AppUpgradePage).vm.$q, 'notify');
    await download();
    expect(clicked).toEqual(['crm.app.json']);
    expect(find('export-fill-dialog')).toBeNull();
    expect(notify.mock.calls).toEqual([[expect.objectContaining({ type: 'warning', message: '檔案已下載，但取不到匯出警告：伺服器忙線' })]]);
  });
});
