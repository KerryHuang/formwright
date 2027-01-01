import { mount } from '@vue/test-utils';
import type { DialogChainObject } from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { defineComponent, ref } from 'vue';
import { useCloseWhenDenied, useDialogScope, useOpenedDialog } from './useDialogScope';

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

  it('一開始不清；被拒、換對象、離開頁面都立刻清', () => {
    const { denied, target, reset, w } = scoped();
    expect(reset).not.toHaveBeenCalled();
    denied.value = true;
    expect(reset).toHaveBeenCalledTimes(1);
    denied.value = false; // 恢復時再清一次：被拒期間晚到的結果可能又寫進去
    expect(reset).toHaveBeenCalledTimes(2);
    target.value = 2;
    expect(reset).toHaveBeenCalledTimes(3);
    w.unmount();
    expect(reset).toHaveBeenCalledTimes(4);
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

describe('useCloseWhenDenied（#634）', () => {
  it('開著的那一筆被拒就關；打開先前被拒過的那一筆不馬上關', () => {
    const target = ref<number | null>(5);
    const deniedIds = ref([6]);
    const close = vi.fn();
    host(() => useCloseWhenDenied(() => target.value, () => deniedIds.value.includes(target.value ?? 0), close));
    target.value = 6;
    expect(close).not.toHaveBeenCalled();
    target.value = 5;
    deniedIds.value = [5, 6];
    expect(close).toHaveBeenCalledTimes(1);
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
