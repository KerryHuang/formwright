import { createPinia, setActivePinia } from 'pinia';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useDesignerCodesStore } from './use-designer-codes-store';
import { useIdentityStore } from './use-identity-store';

const KEY = 'formwright:designer-show-codes:amy';

function storeFor(userId: string) {
  setActivePinia(createPinia());
  useIdentityStore().setSession(userId);
  return useDesignerCodesStore();
}

describe('設計器「顯示代碼」開關（ux1 #140）', () => {
  beforeEach(() => { localStorage.clear(); });
  afterEach(() => { vi.restoreAllMocks(); });

  it('沒存過就是關', () => {
    expect(storeFor('amy').show).toBe(false);
  });

  it('打開後存在這個使用者名下，重新整理（新的 store）仍是開的；別的使用者不受影響', () => {
    storeFor('amy').show = true;
    expect(localStorage.getItem(KEY)).toBe('true');
    expect(storeFor('amy').show).toBe(true);
    expect(storeFor('bob').show).toBe(false);
  });

  it('同一個畫面裡切換立即生效', () => {
    const store = storeFor('amy');
    store.show = true;
    expect(store.show).toBe(true);
    store.show = false;
    expect(store.show).toBe(false);
  });

  it.each(['yes', '1', '{', '"true"', ''])('壞資料 %j 當關', (raw) => {
    localStorage.setItem(KEY, raw);
    expect(storeFor('amy').show).toBe(false);
  });

  it('localStorage 讀寫丟例外時當關，切換仍在本頁生效', () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new Error('blocked'); });
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('blocked'); });
    const store = storeFor('amy');
    expect(store.show).toBe(false);
    store.show = true;
    expect(store.show).toBe(true);
  });
});
