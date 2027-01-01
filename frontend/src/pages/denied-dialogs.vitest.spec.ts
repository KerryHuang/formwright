import { flushPromises } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { taskWire } from 'src/presentation/dynamic/tasks/task-fixtures';
import { bodyOf, HttpFail, type Call } from 'src/test-utils/mock-http';
import {
  BOOM, CASES, DENIED, LIST, S, appOf, calls, caseOf, click, client, component, denySecondary, dialogs, disabled, fail, field, find, groupOf, hold,
  mountAt, moveCard, noDialog, pickFile, recordOf, recover, refetch, replies, router, run, schemaOf, sent, settle, text, userOf, zh,
} from './denied-dialogs-fixtures';

// 逐頁動態載入，第一案要等那一頁編譯完；等待本身都看畫面與請求，不靠時間
vi.setConfig({ testTimeout: 20_000 });
vi.mock('src/presentation/reports/ReportChart.vue', () => ({ default: { template: '<i />' } }));

const EACH = CASES.flatMap((x) => Object.entries(x.dialogs).map(([box, steps]) => ({ ...x, label: `${x.name}（${box}）`, steps })));

describe('#634：被拒就關，恢復後不會自己再打開', () => {
  it.each(EACH.flatMap((x) => [['直接恢復', false], ['之後 500 再恢復', true]].map(([how, boom]) => ({ ...x, how, boom }))))('$label：403 $how', async (x) => {
    await mountAt(x);
    await run(x.steps);
    await vi.waitFor(() => expect(dialogs(), text()).not.toEqual([]));
    await fail(x.guard);
    await noDialog('收到 403');
    if (x.boom) {
      await fail(x.guard, BOOM);
      await noDialog('403 之後又失敗');
    }
    await recover(x.guard);
    await noDialog('恢復權限');
    await run([...x.before ?? [], ...x.steps]);
    await vi.waitFor(() => expect(dialogs(), `恢復後自己打得開；畫面：${text()}`).not.toEqual([]));
  });
});

describe('#634：單據離開看得到的資料範圍（後端回 404）', () => {
  it.each(EACH.filter((x) => x.name === '單據'))('$label：收掉，恢復後不會自己再打開', async (x) => {
    await mountAt(x);
    await run([...(x.before ?? []), ...x.steps]);
    await vi.waitFor(() => expect(dialogs()).not.toEqual([]));
    replies['/records/5'] = () => new HttpFail(404, {});
    await refetch();
    await noDialog('404');
    replies['/records/5'] = undefined;
    await refetch();
    await settle();
    await noDialog('恢復');
  });
});

describe('#634：按過取消的確認框', () => {
  it.each(EACH.filter((x) => x.label.includes('程式開的框')))('$label：取消之後才被拒，不會再收一次而出錯', async (x) => {
    await mountAt(x);
    await run(x.steps);
    await vi.waitFor(() => expect(dialogs()).not.toEqual([]));
    await click(() => [...document.querySelectorAll<HTMLElement>('.q-dialog button')].at(0)!.click());
    await noDialog('按了取消');
    replies[x.guard] = () => DENIED;
    await refetch();
  });
});

describe('#634：換到另一筆就清，換回來也不會再打開', () => {
  it.each(EACH.filter((x) => x.other))('$label', async (x) => {
    await mountAt({ ...x, path: x.other! }); // 先看過另一筆：快取在，換過去時元件一路沿用
    await router.push(x.path);
    await settle();
    await run(x.before ?? []);
    await run(x.steps);
    await vi.waitFor(() => expect(dialogs(), text()).not.toEqual([]));
    await router.push(x.other!);
    await settle();
    await noDialog('換過去');
    await router.push(x.path);
    await settle();
    await noDialog('換回來');
  });
});

describe('#634：次要查詢被拒，只收掉那一塊與依賴它的送出動作', () => {
  it('群組：使用者名單被拒，成員那一區收掉；名稱照樣能存，不送成員', async () => {
    const x = caseOf('群組');
    await denySecondary({ ...x, data: { ...x.data, '/admin/groups': [groupOf(1, '業務', ['bob'])], '/admin/users': [userOf('bob', S)] } }, ['group-row-1'], '/admin/users', S);
    expect(text()).not.toContain(S);
    expect(find('member-bob')).toBeNull();
    const name = find('group-name') as HTMLInputElement;
    name.value = '業務二組';
    name.dispatchEvent(new Event('input'));
    await flushPromises();
    await click('group-save');
    await noDialog('存檔後');
    expect(calls.filter((c) => c.method === 'put' && c.url.startsWith('/admin/groups/1'))).toHaveLength(1);
    expect(calls.filter((c) => c.method !== 'get' && c.url.includes('members'))).toEqual([]);
  });

  it('使用者：群組名單被拒，群組欄收掉；其他資料照樣能存，原本的群組不變', async () => {
    const x = caseOf('使用者');
    await denySecondary({ ...x, data: { ...x.data, '/groups': [{ id: 1, key: 'g1', name: zh(S) }] } }, ['user-row-bob'], '/groups', S);
    expect(find('user-groups')).toBeNull();
    expect(text()).not.toContain(S);
    const name = find('user-name') as HTMLInputElement;
    name.value = '鮑伯二';
    name.dispatchEvent(new Event('input'));
    await flushPromises();
    await click('user-save');
    await noDialog('存檔後');
    expect(bodyOf(sent('put', '/admin/users/bob')[0])).toMatchObject({ groupIds: [1] });
  });

  it('儀表板管理：群組名單被拒，指派那一區說沒有權限、不能存，卡片與版面照常', async () => {
    const x = caseOf('儀表板管理');
    await denySecondary({ ...x, data: { ...x.data, '/admin/groups': [groupOf(1, S)] } }, [], '/admin/groups', S);
    expect(text()).not.toContain(S);
    expect(find('admin-groups')).toBeNull();
    expect(disabled('admin-save-assign')).toBe(true);
    expect(find('admin-add-card')).not.toBeNull();
  });

  it('積木包清單：群組名單被拒，開啟的對話框留著但不能選、不能開啟', async () => {
    const x = caseOf('積木包清單');
    const data = { ...x.data, '/apps/packages/mes/preview': { ...(x.data['/apps/packages/mes/preview'] as object), groups: [{ code: 'sales', name: zh('業務'), suggestion: 'map', suggestedGroupId: 1 }] }, '/admin/groups': [groupOf(1, S)] };
    await denySecondary({ ...x, data }, ['app-open'], '/admin/groups', S);
    expect(dialogs()).toHaveLength(1);
    expect(text()).not.toContain(S);
    expect(find('open-groups-denied')).not.toBeNull();
    expect(disabled('open-confirm')).toBe(true);
    expect(find('app-close')).not.toBeNull();
  });

  it('積木包詳細：積木包名單被拒，不再顯示其他積木包的名稱，本頁照常', async () => {
    const x = caseOf('積木包詳細');
    const data = { ...x.data, '/apps': [appOf('crm', '客戶管理'), appOf('erp', S)], '/apps/crm': appOf('crm', '客戶管理', { dependents: ['erp'] }) };
    await mountAt({ ...x, data });
    await vi.waitFor(() => expect(text()).toContain(S));
    await fail('/apps');
    expect(text()).not.toContain(S);
    expect(text()).toContain('客戶管理');
  });

  it('積木包詳細：群組對應被拒，調整群組的對話框收掉，恢復後不再打開；其他操作照常', async () => {
    await denySecondary(caseOf('積木包詳細'), ['group-map-adjust'], '/app-group-maps/crm', '業務部');
    await noDialog('對應被拒');
    expect(find('app-close')).not.toBeNull();
    replies['/app-group-maps/crm'] = undefined;
    await refetch();
    await noDialog('恢復');
  });

  it('期間鎖定：群組名單被拒，編輯的對話框留著但不能存', async () => {
    const x = caseOf('期間鎖定');
    await denySecondary({ ...x, data: { ...x.data, '/period-locks': { ...(x.data['/period-locks'] as object), groups: [{ ...(x.data['/period-locks'] as { groups: object[] }).groups[0]!, lockGroups: [1] }] }, '/groups': [{ id: 1, key: 'g1', name: zh(S) }] } }, ['period-lock-edit-g'], '/groups', S);
    expect(dialogs()).toHaveLength(1);
    expect(find('period-lock-options-denied')).not.toBeNull();
    expect(disabled('period-lock-save')).toBe(true);
  });

  it('已刪除的記錄：預覽被拒就收掉預覽，恢復後不再打開，清單照常', async () => {
    const x = caseOf('已刪除的記錄');
    await denySecondary({ ...x, data: { ...x.data, '/deleted-batches/1': { ...(x.data['/deleted-batches/1'] as object), record: recordOf(5, 'm', S) } } }, ['deleted-open-1'], '/deleted-batches/1', S);
    await noDialog('預覽被拒');
    expect(find('deleted-open-1')).not.toBeNull();
    replies['/deleted-batches/1'] = undefined;
    await refetch();
    await noDialog('恢復');
    await run(['deleted-open-1']);
    await vi.waitFor(() => expect(dialogs(), '恢復後自己打得開').not.toEqual([]));
  });

  it('看板移動表單：那一筆被拒就收掉，恢復後不再打開，看板照常', async () => {
    await denySecondary({ ...LIST, data: { ...LIST.data, '/records/5': recordOf(5, 'm', S) } }, [moveCard], '/records/5', S);
    await noDialog('那一筆被拒');
    expect(component('RecordBoardView').exists()).toBe(true);
    replies['/records/5'] = undefined;
    await refetch();
    await noDialog('恢復');
    await run([moveCard]);
    await vi.waitFor(() => expect(dialogs(), '恢復後自己打得開').not.toEqual([]));
  });

  it('單據：任務那一塊被拒就收掉，新增任務的對話框不留，其他內容照常', async () => {
    const x = caseOf('單據');
    await denySecondary({ ...x, data: { ...x.data, '/records/5/tasks': { canAdd: true, items: [taskWire({ title: S })], manualRules: [] } } }, ['task-add'], '/records/5/tasks', S);
    await noDialog('任務被拒');
    expect(find('record-tasks')).toBeNull();
    expect(find('record-title')).not.toBeNull();
    replies['/records/5/tasks'] = undefined;
    await refetch();
    await noDialog('恢復');
    await run(['task-add']);
    await vi.waitFor(() => expect(dialogs()).not.toEqual([]));
  });

  it.each([['404', new HttpFail(404, {})], ['403', DENIED]])('新增單據帶入的參照：目標 %s 之後又失敗，仍不顯示先前的標題', async (_how, first) => {
    const ref = { ...field(2, 'reference', '客戶'), reference: { kind: 'module', targetKey: 't', lightUrl: '/modules/t/records/light' } };
    const shown = () => text() + [...document.querySelectorAll('input')].map((i) => i.value).join();
    await mountAt({
      load: () => import('./dynamic/FormPage.vue'), path: '/dynamic/m/new?prefill=f_2:9', route: '/dynamic/:moduleKey/new',
      data: { '/modules/m/schema': schemaOf('m', '報修單', [field(1), ref as never]), '/records/9': recordOf(9, 't', S) },
    });
    expect(shown()).toContain(S);
    for (const reply of [first, BOOM]) {
      await fail('/records/9', reply);
      expect(shown()).not.toContain(S);
    }
    replies['/records/9'] = undefined;
    await refetch();
    await vi.waitFor(() => expect(shown()).toContain(S));
  });
});

describe('#634：靠簽核權限看單', () => {
  it('模組 403 之後又 500，仍照簽核權限顯示，不變成載入失敗', async () => {
    const x = caseOf('單據');
    let plain: unknown = DENIED;
    const schema = (c: Call) => (c.params?.recordId === undefined ? plain : schemaOf('m', '報修單'));
    await mountAt({ ...x, data: { ...x.data, '/modules/m/schema': schema, '/records/5': { ...recordOf(5), approvalGrant: true } } });
    await vi.waitFor(() => expect(find('record-title')?.textContent).toContain('單據5'));
    plain = BOOM;
    await client.refetchQueries({ queryKey: ['schema', 'm'], exact: true });
    await settle();
    expect(find('record-title')?.textContent).toContain('單據5');
    expect(text()).not.toContain(zhTW.dynamic.loadFailed);
  });

  it('原本能讀模組、之後被收回：改用簽核看得到的那份欄位，不沿用先前整份', async () => {
    const x = caseOf('單據');
    let plain: unknown = schemaOf('m', '報修單', [field(1), field(3, 'text', S)]);
    const schema = (c: Call) => (c.params?.recordId === undefined ? plain : schemaOf('m', '報修單'));
    await mountAt({ ...x, data: { ...x.data, '/modules/m/schema': schema, '/records/5': { ...recordOf(5), approvalGrant: true, values: { f_1: '單據5', f_3: '值' } } } });
    await vi.waitFor(() => expect(text()).toContain(S));
    plain = DENIED;
    await client.refetchQueries({ queryKey: ['schema', 'm'], exact: true });
    await settle();
    await vi.waitFor(() => expect(find('record-title')?.textContent).toContain('單據5'));
    expect(text()).not.toContain(S);
  });
});

describe('#634：結果晚到，不能替已經換掉或被拒的畫面打開東西', () => {
  it('看板：拖卡片的結果在換到另一個模組之後才回來，不開移動表單', async () => {
    await mountAt(LIST);
    const late = hold(() => new HttpFail(400, { errors: { f_1: ['必填'] } }));
    replies['put /modules/m/records/5'] = replies['put /records/5'] = late.reply;
    await click(moveCard);
    expect(calls.some((c) => c.method === 'put')).toBe(true);
    await router.push(LIST.other!);
    late.release();
    await settle();
    await flushPromises();
    expect(dialogs()).toEqual([]);
  });

  it('模組清單：匯入的錯誤在被拒之後才回來，恢復後不顯示', async () => {
    const x = caseOf('模組清單');
    await mountAt(x);
    const late = hold(() => new HttpFail(400, { errors: { template: ['格式不符'] } }));
    replies['post /templates/import'] = late.reply;
    await click(pickFile('import-template-input'));
    await vi.waitFor(() => expect(sent('post', '/templates/import')).toHaveLength(1));
    replies[x.guard] = () => DENIED;
    await refetch();
    late.release();
    await flushPromises();
    replies[x.guard] = undefined;
    await refetch();
    await flushPromises();
    expect(dialogs()).toEqual([]);
  });

  it('流程設計：發布前檢查在換到另一條流程之後才回來，不開發布的對話框', async () => {
    const x = caseOf('流程設計');
    await mountAt(x);
    const late = hold(() => ({ errors: {}, warnings: [], newVersion: true, nextVersion: 2, pendingCount: 0 }));
    replies['/approval-flows/validate'] = late.reply;
    await click(() => component('DesignerToolbar').vm.$emit('publish'));
    await vi.waitFor(() => expect(calls.some((c) => c.url === '/approval-flows/validate')).toBe(true));
    await router.push(x.other!);
    late.release();
    await settle();
    await flushPromises();
    expect(dialogs()).toEqual([]);
  });

  it('積木包清單：開啟前的預覽在被拒之後才回來，恢復後不顯示', async () => {
    const x = caseOf('積木包清單');
    await mountAt(x);
    const late = hold(() => x.data['/apps/packages/mes/preview']);
    replies['/apps/packages/mes/preview'] = late.reply;
    await click('app-open');
    replies[x.guard] = () => DENIED;
    await client.refetchQueries({ queryKey: ['app-packages'] });
    await flushPromises();
    late.release();
    await flushPromises();
    replies[x.guard] = undefined;
    await refetch();
    await flushPromises();
    expect(dialogs()).toEqual([]);
  });

  it('已刪除的記錄：還原的結果在換到另一個模組之後才回來，不標到那個模組上', async () => {
    const x = caseOf('已刪除的記錄');
    await mountAt(x);
    const late = hold(() => new HttpFail(409, { message: '缺少參照' }));
    replies['post /deleted-batches/1/restore'] = late.reply;
    await click('restore-1');
    await vi.waitFor(() => expect(sent('post', '/deleted-batches/1/restore')).toHaveLength(1));
    await router.push(x.other!);
    await flushPromises();
    late.release();
    await settle();
    await flushPromises();
    expect(find('restore-blocked')).toBeNull();
  });

  it('報表：刪除的結果在換到另一份報表之後才回來，不離開正在看的那一份', async () => {
    const x = caseOf('報表');
    await mountAt(x);
    const late = hold(() => null);
    replies['delete /reports/7'] = late.reply;
    await run(['report-delete', 'delete-confirm']);
    await vi.waitFor(() => expect(sent('delete', '/reports/7')).toHaveLength(1));
    await router.push(x.other!);
    late.release();
    await settle();
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/reports/8');
  });
});
