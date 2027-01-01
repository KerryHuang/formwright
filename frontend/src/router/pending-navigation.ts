import { isNavigationFailure, NavigationFailureType, type RouteLocationNormalized, type Router } from 'vue-router';

const tracked = new WeakMap<Router, () => Promise<void>>();

/**
 * 回傳「等進行中的導覽有結果」的函式；沒有導覽就立刻 resolve（#612）。同一個 router 只裝一次。
 * 要裝在其他 beforeEach 之前（router/index.ts）：後面的 guard 或懶載入還沒完成時，才知道已經在換頁了。
 */
export function trackNavigation(router: Router): () => Promise<void> {
  const known = tracked.get(router);
  if (known) return known;
  let pending: RouteLocationNormalized | null = null;
  let waiting: (() => void)[] = [];
  const end = () => {
    pending = null;
    waiting.forEach((resume) => resume());
    waiting = [];
  };
  router.beforeEach((to) => { pending = to; });
  router.afterEach((to, _from, failure) => {
    // 又按回目前這頁：不經過 guard，原本那次導覽同時作廢
    if (isNavigationFailure(failure, NavigationFailureType.duplicated)) end();
    // 被後一次取代：後一次的 beforeEach 會接手，真的沒人接手才算結束
    else if (to === pending && isNavigationFailure(failure, NavigationFailureType.cancelled)) setTimeout(() => { if (pending === to) end(); });
    else if (to === pending) end();
  });
  router.onError((_e, to) => { if (to === pending) end(); });
  const settled = () => (pending ? new Promise<void>((resume) => { waiting.push(resume); }) : Promise.resolve());
  tracked.set(router, settled);
  return settled;
}
