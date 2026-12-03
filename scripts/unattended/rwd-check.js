// 在 Demo 頁面內用 evaluate_script 執行：量橫向溢出（整頁、頁面內的捲動容器、對話框），回傳 { failed, failures, results }。
// failed 是 true 就算走查沒過。先用 emulate 設好版型，再把整個函式貼進 evaluate_script 的 function。
// 版型：390x844x3,mobile,touch／820x1180x2,mobile,touch／1366x768x1／1920x1080x1。
// paths：要檢查的路徑（逐一 pushState 換頁）；給空陣列只量目前畫面——對話框打開時用這個，換頁會把它關掉。
// expect：這次要量的目標（selector，預設 null）；給了就要找得到且有尺寸，否則判失敗。量對話框傳 '.q-dialog'，沒打開時才不會量空氣還通過。
// allow：刻意橫捲的容器（CSS selector，例如寬報表的 '.report-table-scroll'），溢出改列在 allowed、不算失敗；回報要寫為什麼是刻意的。
// 一律放行：有箭頭的分頁列（q-tabs 開了 mobile-arrows 的 .q-tabs__content）是 Quasar 刻意的左右滑動；沒開手機箭頭的照樣判失敗。
// 判失敗：整頁橫捲、對話框（.q-dialog *）橫捲——任何寬度；頁面容器橫捲——1024 以下（390、820），更寬只列在 innerOverflow 由人判斷。
// 判定規則的測試：frontend/src/test-utils/rwd-check.vitest.spec.ts。
async (paths = ['/dynamic/master-equipment'], allow = [], expect = null) => {
  const intendedScroll = ['.q-tabs--mobile-with-arrows > .q-tabs__content', ...allow];
  const wait = (ms) => new Promise((r) => setTimeout(r, ms));
  const heading = () => document.querySelector('main h1, main .text-h5, main .text-h6');
  const describe = (e) => `${[e.tagName.toLowerCase(), ...[...e.classList].slice(0, 2)].join('.')} ${e.scrollWidth}/${e.clientWidth}`;
  const wide = (selector) => [...document.querySelectorAll(selector)]
    .filter((e) => e.scrollWidth > e.clientWidth + 1 && /auto|scroll/.test(getComputedStyle(e).overflowX));
  const results = [];
  const failures = [];
  for (const p of paths.length ? paths : [null]) {
    let stale = false;
    if (p !== null) {
      // 換頁前記下舊標題：舊頁的標題本來就在，只等「有標題」會量到舊頁（#212）。要量的就是目前這頁時不必等它變。
      const before = location.pathname === p ? null : heading();
      const beforeText = before?.textContent;
      const changed = () => { const h = heading(); return h !== null && (before === null || h !== before || h.textContent !== beforeText); };
      history.pushState({}, '', p);
      dispatchEvent(new PopStateEvent('popstate'));
      // 等到新頁的標題畫出來（最多 15 秒），固定等幾秒在冷啟動時會量到空頁。
      for (let i = 0; i < 30 && !changed(); i++) await wait(500);
      stale = heading() !== null && !changed();
    }
    await wait(1500);
    const name = p ?? '(目前畫面)';
    const d = document.documentElement;
    const overflow = d.scrollWidth > d.clientWidth;
    const allowed = [];
    // 整頁沒捲軸，表格等容器內部仍可能自己橫捲；對話框掛在 body 底下，main * 量不到，另外量。
    const measure = (selector) => wide(selector).filter((e) => {
      const intended = intendedScroll.some((s) => e.matches(s));
      if (intended) allowed.push(describe(e));
      return !intended;
    }).map(describe);
    const inner = measure('main *');
    const dialog = measure('.q-dialog *');
    const title = heading()?.textContent?.trim() ?? null;
    if (p !== null && title === null) failures.push(`${name} 找不到頁面標題（頁面沒畫出來，量測無效）`);
    if (stale) failures.push(`${name} 換頁後標題沒換（量到的可能是舊頁，請整頁導航後再量）`);
    const drawn = (e) => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
    if (expect !== null && ![...document.querySelectorAll(expect)].some(drawn)) failures.push(`${name} 找不到量測目標 ${expect}`);
    if (overflow) failures.push(`${name} 整頁 ${d.scrollWidth}/${d.clientWidth}`);
    if (innerWidth < 1024) failures.push(...inner.map((x) => `${name} 容器 ${x}`));
    failures.push(...dialog.map((x) => `${name} 對話框 ${x}`));
    results.push({
      path: p,
      overflow,
      innerOverflow: inner.slice(0, 5),
      dialogOverflow: dialog.slice(0, 5),
      allowed: allowed.slice(0, 5),
      title,
      alerts: [...document.querySelectorAll('.q-notification, [role=alert]')].map((e) => e.textContent.trim()).slice(0, 2),
    });
  }
  return { failed: failures.length > 0, failures, results };
}
