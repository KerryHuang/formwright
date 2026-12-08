import { describe, expect, it } from 'vitest';
import { createMemoryHistory, createRouter } from 'vue-router';
import registered from 'shared/ops-center/client-routes.json';
import { routes } from './routes';

// 匿名回報（O3 設計 §7.2、審查 M1）只送已登記的前端路由樣板；後端內嵌 shared/ops-center/client-routes.json 比對。
// 新增或改名路由時要同步那份清單，否則那條路由的錯誤送出時 route 會是 null。
describe('匿名回報的前端路由清單', () => {
  it('和路由表的全部樣板一致', () => {
    const router = createRouter({ history: createMemoryHistory(), routes });
    const actual = [...new Set(router.getRoutes().map((r) => r.path))].sort();
    expect([...registered.routes].sort()).toEqual(actual);
  });
});
