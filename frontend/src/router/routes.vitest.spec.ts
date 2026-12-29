import { describe, expect, it } from 'vitest';
import { createMemoryHistory, createRouter } from 'vue-router';
import { routes } from './routes';

const loaderOf = (path: string) => {
  const router = createRouter({ history: createMemoryHistory(), routes });
  const leaf = router.resolve(path).matched.at(-1)!;
  return { leaf, source: String(leaf.components?.default) };
};

describe('report routes', () => {
  it('/reports/new and /reports/:id/edit open the designer, /reports/:id the viewer', () => {
    expect(loaderOf('/reports/new').source).toContain('ReportDesignerPage');
    expect(loaderOf('/reports/7/edit').source).toContain('ReportDesignerPage');
    expect(loaderOf('/reports/7').source).toContain('ReportViewPage');
    expect(loaderOf('/reports/7/edit').leaf.path).toContain(':id');
  });
});

describe('appearance route', () => {
  it('/system/appearance 開啟 AppearancePage', () => {
    expect(loaderOf('/system/appearance').source).toContain('AppearancePage');
  });
});

describe('policies route', () => {
  it('/system/policies 開啟 PoliciesPage', () => {
    expect(loaderOf('/system/policies').source).toContain('PoliciesPage');
  });
});

describe('ops routes', () => {
  it('/system/ops、/system/audit、/system/mail 開啟監控、稽核、寄信設定頁', () => {
    expect(loaderOf('/system/ops').source).toContain('OpsPage');
    expect(loaderOf('/system/audit').source).toContain('AuditPage');
    expect(loaderOf('/system/mail').source).toContain('MailSettingsPage');
  });
});

describe('data feeds route', () => {
  it('/system/data-feeds 開啟資料自動更新頁（失敗通知的連結）', () => {
    expect(loaderOf('/system/data-feeds').source).toContain('DataFeedsPage');
  });
});

describe('plans route', () => {
  it('/system/plans 開啟計畫排程頁（計畫通知的連結）', () => {
    expect(loaderOf('/system/plans').source).toContain('PlansPage');
  });
});

describe('conversions route', () => {
  it('/account/ai-tokens 與 /system/ai-access 開啟個人權杖頁與管理員 AI 連線頁', () => {
    expect(loaderOf('/account/ai-tokens').source).toContain('AiTokensPage');
    expect(loaderOf('/system/ai-access').source).toContain('AiAccessPage');
  });

  it('/account/ai-connect 開啟 AI 服務連接器同意頁，需要登入', () => {
    const { leaf, source } = loaderOf('/account/ai-connect');
    expect(source).toContain('AiConnectPage');
    expect(leaf.meta.public).toBeFalsy();
  });

  it('/system/conversions opens ConversionsPage', () => {
    expect(loaderOf('/system/conversions').source).toContain('ConversionsPage');
  });
});

describe('tasks route', () => {
  it('/tasks opens MyTasksPage', () => {
    expect(loaderOf('/tasks').source).toContain('MyTasksPage');
  });
});

describe('approvals route', () => {
  it('/approvals resolves to the approval center', () => {
    expect(loaderOf('/approvals').source).toContain('ApprovalCenterPage');
  });
});

describe('locales route', () => {
  it('/system/locales 開啟 LocalesPage', () => {
    expect(loaderOf('/system/locales').source).toContain('LocalesPage');
  });
});

describe('setup and maintenance routes', () => {
  it('/setup 是公開的設定精靈', () => {
    const r = loaderOf('/setup');
    expect(r.source).toContain('SetupWizardPage');
    expect(r.leaf.meta).toMatchObject({ public: true, setup: true });
  });
  it('/maintenance 是公開的維護頁', () => {
    const r = loaderOf('/maintenance');
    expect(r.source).toContain('MaintenancePage');
    expect(r.leaf.meta).toMatchObject({ public: true, maintenance: true });
  });
});

describe('設計中頂條的路由（#138）', () => {
  it.each([
    '/system/dynamic-modules', '/system/dynamic-modules/order',
    '/system/dynamic-modules/order/approval-flows/_new', '/system/dynamic-modules/order/approval-flows/main',
  ])('%s 帶 meta.designing', (path) => {
    expect(loaderOf(path).leaf.meta.designing).toBe(true);
  });

  it('只有 system/dynamic-modules 開頭的路由帶 designing，報表設計器沒有', () => {
    const all = routes.flatMap((r) => [r, ...(r.children ?? [])]);
    for (const r of all) expect(r.meta?.designing === true, r.path).toBe(r.path.startsWith('system/dynamic-modules'));
    for (const path of ['/reports/new', '/reports/7/edit']) expect(loaderOf(path).leaf.meta.designing).toBeUndefined();
  });
});

describe('work calendar route', () => {
  it('/system/work-calendar 開啟工作日曆頁', () => {
    expect(loaderOf('/system/work-calendar').source).toContain('WorkCalendarPage');
  });
});
