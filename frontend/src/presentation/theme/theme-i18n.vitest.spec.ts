import { describe, expect, it } from 'vitest';
import enUS from 'shared/i18n/en-US/ui.json';
import th from 'shared/i18n/th/ui.json';
import vi from 'shared/i18n/vi/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';

function leaves(o: unknown, path = ''): Record<string, string> {
  if (typeof o === 'string') return { [path]: o };
  return Object.entries(o as object).reduce((acc, [k, v]) => ({ ...acc, ...leaves(v, path ? `${path}.${k}` : k) }), {});
}

const zh = leaves(zhTW.theme);
const en = leaves(enUS.theme);

describe('theme 文案', () => {
  it('zh-TW 涵蓋計畫列出的所有鍵', () => {
    expect(Object.keys(zh).sort()).toEqual([
      'adminDemoReadOnly', 'adminHint', 'adminLoadFailed', 'adminMenu', 'adminSave', 'adminSaved', 'adminTitle', 'demoLocalHint', 'follow',
      'mode', 'modes.dark', 'modes.light', 'modes.system', 'sampleText', 'saveFailed',
      'siteName', 'siteNameHint',
      'brandTitle', 'logoLight', 'logoDark', 'logoNone', 'logoUpload', 'logoReplace', 'logoRemove', 'logoHint', 'logoNeedLight', 'logoFailed',
      'brandColor', 'brandColorHint', 'brandColorPick', 'brandColorInvalid', 'previewName', 'sampleLink', 'adjustedLighter', 'adjustedDarker', 'adjustedBoth', 'brandLoadFailed',
      'style', 'styles.airy.desc', 'styles.airy.name', 'styles.enterprise.desc', 'styles.enterprise.name',
      'styles.industrial.desc', 'styles.industrial.name', 'styles.workbench.desc', 'styles.workbench.name', 'title',
      'styles.glass.desc', 'styles.glass.name', 'styles.bento.desc', 'styles.bento.name',
      'styles.command.desc', 'styles.command.name', 'styles.signature.desc', 'styles.signature.name',
    ].sort());
  });

  it.each([['en-US', enUS], ['th', th], ['vi', vi]])('%s 的 theme 鍵與 zh-TW 完全相同', (_n, msgs) => {
    expect(Object.keys(leaves(msgs.theme)).sort()).toEqual(Object.keys(zh).sort());
  });

  it.each([['th', th], ['vi', vi]])('%s 的文案不是直接抄 zh-TW 或 en-US', (_n, msgs) => {
    for (const [k, v] of Object.entries(leaves(msgs.theme))) {
      expect(v, k).not.toBe(zh[k]);
      expect(v, k).not.toBe(en[k]);
      expect(v.trim(), k).not.toBe('');
    }
  });

  it.each([['zh-TW', zhTW], ['en-US', enUS], ['th', th], ['vi', vi]])('%s 不承諾沒有的命令列功能（文案不出現 ⌘K）', (_n, msgs) => {
    expect(JSON.stringify(msgs)).not.toMatch(/⌘|Ctrl\+K|Cmd\+K/i);
  });

  it.each([['zh-TW', zhTW], ['en-US', enUS], ['th', th], ['vi', vi]])('%s 的數字上限由 API 帶入，文案不寫死', (_n, msgs) => {
    expect(msgs.theme.siteNameHint).toContain('{max}');
    for (const k of ['siteNameHint', 'logoHint'] as const) expect(msgs.theme[k]).not.toMatch(/\d/);
  });

  it.each([['zh-TW', zhTW], ['en-US', enUS], ['th', th], ['vi', vi]])('%s 的 follow 帶 {value} 佔位', (_n, msgs) => {
    expect(msgs.theme.follow).toContain('{value}');
  });
});
