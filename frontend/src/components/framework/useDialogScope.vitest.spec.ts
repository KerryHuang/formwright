import { mount } from '@vue/test-utils';
import type { DialogChainObject } from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { defineComponent, ref } from 'vue';
import { useCloseWhenDenied, useDialogScope, useOpenedDialog, useSentFrom } from './useDialogScope';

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
