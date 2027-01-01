import { QueryClient, useQuery, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import type { DialogChainObject } from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { computed, defineComponent, ref, type Ref } from 'vue';
import { withForbidden } from 'src/application/dynamic/queries/denied-queries';
import { useCloseWhenDenied, useDialogScope, useLockedWhenDenied, useOpenedDialog, useSentFrom } from './useDialogScope';

const host = (setup: () => void) => mount(defineComponent({ setup() { setup(); return () => null; } }));

describe('useDialogScope（#634）', () => {
  function scoped() {
    const denied = ref(false);
    const target = ref(1);
    const reset = vi.fn();
    let scope!: ReturnType<typeof useDialogScope>;
    const w = host(() => { scope = useDialogScope({ denied: () => denied.value, target: () => target.value }, reset); });
    return { denied, target, reset, scope, w };
  }

  it('一開始不清；被拒、換對象、離開頁面都立刻清；恢復不清，使用者重開的框要留著', () => {
    const { denied, target, reset, w } = scoped();
    expect(reset).not.toHaveBeenCalled();
    denied.value = true;
    expect(reset).toHaveBeenCalledTimes(1);
    denied.value = false;
    expect(reset, '恢復').toHaveBeenCalledTimes(1);
    target.value = 2;
    expect(reset).toHaveBeenCalledTimes(2);
    w.unmount();
    expect(reset).toHaveBeenCalledTimes(3);
  });

  it('給次數時每多被拒一次就再清一次', () => {
    const losses = ref(0);
    const reset = vi.fn();
    host(() => { useDialogScope({ denied: () => losses.value }, reset); });
    losses.value = 1;
    losses.value = 2;
    expect(reset).toHaveBeenCalledTimes(2);
  });

  it.each(['denied', 'target', 'leave'] as const)('mark：中間發生 %s 就不算同一個畫面，恢復或換回來也不算', (how) => {
    const { denied, target, scope, w } = scoped();
    const here = scope.mark();
    expect(here()).toBe(true);
    if (how === 'denied') { denied.value = true; denied.value = false; }
    if (how === 'target') { target.value = 2; target.value = 1; }
    if (how === 'leave') w.unmount();
    expect(here()).toBe(false);
    expect(scope.mark()()).toBe(true);
  });
});

// 次數跟著查詢鍵：換到另一份查詢，讀到的是那一份先前累計的次數，不是這次又被拒（第三輪必修 7）
describe('useDialogScope、useCloseWhenDenied 接真的查詢：換查詢鍵先取新基準', () => {
  const REPLY = { ok: () => Promise.resolve('內容'), denied: () => Promise.reject({ status: 403 }), gone: () => Promise.reject({ status: 404 }) };
  type How = keyof typeof REPLY;
  const answers = new Map<string, How>();
  function view(key: Ref<string>) {
    const reset = vi.fn();
    const close = vi.fn();
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    mount(defineComponent({
      setup() {
        const q = withForbidden(computed(() => ['x', key.value]), (o) => useQuery({ ...o, queryFn: ({ queryKey }) => REPLY[answers.get(queryKey[1] as string) ?? 'ok']() }));
        useDialogScope({ denied: () => q.losses.value }, reset);
        useCloseWhenDenied(() => 1, () => q.losses.value, close);
        return () => null;
      },
    }), { global: { plugins: [[VueQueryPlugin, { queryClient: qc }]] } });
    const answer = async (k: string, how: How) => {
      answers.set(k, how);
      await qc.refetchQueries({ queryKey: ['x', k] });
      await flushPromises();
    };
    const go = async (k: string) => { key.value = k; await flushPromises(); };
    return { reset, close, answer, go };
  }

  it.each(['denied', 'gone'] as const)('曾經 %s 又恢復的那一份，離開再換回來不算；同一份再被拒才算，每次只算一次', async (how) => {
    answers.clear();
    const key = ref('甲');
    const { reset, close, answer, go } = view(key);
    await flushPromises();
    await go('丙');
    await answer('丙', how);
    expect([reset.mock.calls.length, close.mock.calls.length]).toEqual([1, 1]);
    await go('甲');
    await answer('丙', 'ok');
    await go('丙');
    expect([reset.mock.calls.length, close.mock.calls.length], '換回曾被拒的那一份').toEqual([1, 1]);
    await answer('丙', how);
    expect([reset.mock.calls.length, close.mock.calls.length], '這次又被拒').toEqual([2, 2]);
  });

  it('從次數多的換到次數少的，少的那一份第一次被拒也要算', async () => {
    answers.clear();
    const key = ref('丙');
    const { reset, answer, go } = view(key);
    await flushPromises();
    await answer('丙', 'denied');
    await answer('丙', 'denied');
    await go('甲');
    expect(reset).toHaveBeenCalledTimes(2);
    await answer('甲', 'denied');
    expect(reset).toHaveBeenCalledTimes(3);
  });
});

describe('useLockedWhenDenied（第三輪必修 1–3）', () => {
  function locking() {
    const opened = ref<number | null>(null);
    const list = { forbidden: ref(false), losses: ref(0) };
    let locked!: ReturnType<typeof useLockedWhenDenied>;
    host(() => { locked = useLockedWhenDenied(() => opened.value, list); });
    return { opened, locked, allow: () => { list.forbidden.value = false; }, deny: () => { list.forbidden.value = true; list.losses.value += 1; } };
  }

  it('這次開著的期間被拒過就一直鎖著，恢復也一樣；關掉重開、換對象才解除', () => {
    const { opened, locked, allow, deny } = locking();
    for (const next of [1, 2]) {
      opened.value = next;
      expect(locked.value, '剛開').toBe(false);
      deny();
      expect(locked.value, '被拒').toBe(true);
      allow();
      expect(locked.value, '恢復').toBe(true);
    }
    opened.value = null;
    opened.value = 2;
    expect(locked.value, '重開同一個').toBe(false);
  });

  it('開之前就被拒：讀到之前鎖著；開了之後才讀到就能改，又被拒才鎖到重開', () => {
    const { opened, locked, allow, deny } = locking();
    deny();
    opened.value = 1;
    expect(locked.value).toBe(true);
    allow();
    expect(locked.value, '這次開著的期間沒有被拒過').toBe(false);
    deny();
    allow();
    expect(locked.value).toBe(true);
    opened.value = 2;
    deny();
    opened.value = 3;
    expect(locked.value, '換對象時還被拒').toBe(true);
  });
});

describe('useSentFrom（#634）', () => {
  it.each(['關掉', '關掉再開同一個', '換成另一個', '離開'])('送出後%s，就不是同一次；沒動過才是', (how) => {
    const opened = ref<string | null>('甲');
    let sentFrom!: ReturnType<typeof useSentFrom>;
    const w = host(() => { sentFrom = useSentFrom(() => opened.value); });
    const here = sentFrom();
    expect(here()).toBe(true);
    if (how.startsWith('關掉')) opened.value = null;
    if (how === '關掉再開同一個') opened.value = '甲';
    if (how === '換成另一個') opened.value = '乙';
    if (how === '離開') w.unmount();
    expect(here()).toBe(false);
  });
});

describe('useCloseWhenDenied（#634）', () => {
  it('開著的那一筆這次被拒就關；打開先前被拒過的那一筆不馬上關，重讀仍被拒才關', () => {
    const target = ref<number | null>(5);
    const losses = ref<Record<number, number>>({ 6: 2 });
    const close = vi.fn();
    host(() => useCloseWhenDenied(() => target.value, () => losses.value[target.value ?? 0] ?? 0, close));
    target.value = 6;
    expect(close).not.toHaveBeenCalled();
    losses.value = { 6: 3 };
    expect(close).toHaveBeenCalledTimes(1);
    target.value = null;
    losses.value = { 0: 1, 6: 4 };
    expect(close, '沒有開著').toHaveBeenCalledTimes(1);
  });
});

describe('useOpenedDialog（#634）', () => {
  function dialog() {
    let dismissed: () => void = () => {};
    const d = { hide: vi.fn(), onDismiss(fn: () => void) { dismissed = fn; return d; } };
    return { d: d as unknown as DialogChainObject, hide: d.hide, dismiss: () => dismissed() };
  }

  it('只收還開著的那一個，而且只收一次', () => {
    const opened = useOpenedDialog();
    const a = dialog();
    opened.hide();
    opened.track(a.d);
    opened.hide();
    opened.hide();
    expect(a.hide).toHaveBeenCalledTimes(1);
  });

  it('使用者自己關掉的不再收；舊的關掉不影響後來開的', () => {
    const opened = useOpenedDialog();
    const [a, b] = [dialog(), dialog()];
    opened.track(a.d);
    opened.track(b.d);
    a.dismiss();
    opened.hide();
    expect(a.hide).not.toHaveBeenCalled();
    expect(b.hide).toHaveBeenCalledTimes(1);
    opened.track(a.d);
    a.dismiss();
    opened.hide();
    expect(a.hide).not.toHaveBeenCalled();
  });
});
