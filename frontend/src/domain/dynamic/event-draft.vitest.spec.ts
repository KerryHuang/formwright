import { afterEach, describe, expect, it } from 'vitest';
import { setLocaleSettings } from 'src/i18n/locale-settings';
import {
  buildEvent, draftFromEvent, emptyEffect, emptyEventDraft, emptySet, formulaFieldIds, groupEventErrors, hiddenFieldIds, nextEffectCode,
  setIsComplete, usesAllowHiddenSource, usesHiddenSource,
} from './event-draft';
import type { ModuleEvent } from './events-ledger';

const shipEvent: ModuleEvent = {
  key: 'ship-post', name: { 'zh-TW': '出貨過帳' }, sourceModuleKey: 'ship', active: true,
  definition: {
    trigger: { on: 'transition', fromStates: [11], toState: 12 },
    when: { all: [{ field: 21, op: 'gt', value: 0 }] },
    effects: [
      { code: 'post', kind: 'create', targetModuleKey: 'stock-move', each: 'ship-line', set: [
        { to: 71, from: { side: 'line', fieldId: 41 }, allowHiddenSource: false },
        { to: 72, formula: { side: 'line', expr: '-{41}' }, allowHiddenSource: true },
        { to: 74, const: 'opt_55', allowHiddenSource: false },
      ] },
      { code: 'touch', kind: 'update', targetModuleKey: 'balance', via: 33, set: [{ to: 61, const: 'today', allowHiddenSource: false }] },
      { code: 'undo', kind: 'reverse', targetModuleKey: 'stock-move', ofEvent: 'ship-post', ofEffect: 'post' },
    ],
  },
};

describe('event draft', () => {
  it('s2g4 action／schedule 觸發原樣往返；排程時間不合法時不送', () => {
    const action: ModuleEvent = { ...shipEvent, definition: { ...shipEvent.definition, trigger: { on: 'action', fromStates: [12] } } };
    expect(buildEvent(draftFromEvent(action), 'ship')).toEqual(action);
    const schedule: ModuleEvent = { ...shipEvent, definition: { ...shipEvent.definition, trigger: { on: 'schedule', fromStates: [12], at: '06:00', orderBy: [21] } } };
    expect(buildEvent(draftFromEvent(schedule), 'ship')).toEqual(schedule);
    expect(buildEvent({ ...draftFromEvent(schedule), at: '6:00' }, 'ship')).toBeUndefined();
    expect(buildEvent({ ...draftFromEvent(schedule), at: '' }, 'ship')).toBeUndefined();
  });

  it('s2g4 變更調和模式只顯示、不送回（後端保留）', () => {
    const amended: ModuleEvent = { ...shipEvent, definition: { ...shipEvent.definition, amend: { mode: 'resync' } } };
    const d = draftFromEvent(amended);
    expect(d.amendMode).toBe('resync');
    expect(buildEvent(d, 'ship')!.definition.amend).toBeUndefined();
  });

  it('round-trips a saved event unchanged', () => {
    expect(buildEvent(draftFromEvent(shipEvent), 'ship')).toEqual(shipEvent);
  });

  it('s4p3 K-10：佔用效果的 locksSource、inUseHint 是積木包定義的鍵，原樣送回（沒送回時後端會改回鎖來源）', () => {
    const claim: ModuleEvent = { ...shipEvent, definition: { trigger: { on: 'action', fromStates: [12] }, effects: [
      { code: 'reserve', kind: 'claim', targetModuleKey: 'reserve', each: 'ship-line', keyFieldId: 9, amount: { side: 'line', expr: '{41}' },
        onShort: 'partial', locksSource: false, inUseHint: { 'zh-TW': '先把應領量改 0 再換料' }, set: [] },
      { code: 'free', kind: 'release', targetModuleKey: 'reserve', each: 'ship-line', keyFieldId: 9, locksSource: false, set: [] },
    ] } };
    const effects = buildEvent(draftFromEvent(claim), 'ship')!.definition.effects;
    expect(effects[0]).toMatchObject({ locksSource: false, inUseHint: { 'zh-TW': '先把應領量改 0 再換料' } });
    expect(effects[1]).toMatchObject({ locksSource: false });
  });

  it('原樣送回積木包定義的鍵：eachWhere、$row、from.via、ofRecord、catchUp（s2e T-42）', () => {
    const packaged: ModuleEvent = {
      ...shipEvent,
      definition: {
        trigger: { on: 'create' },
        effects: [
          { code: 'mk', kind: 'create', targetModuleKey: 'job', each: 'req-line',
            eachWhere: [{ viaFieldId: 5, fieldId: 6, optionIds: [7], onEmpty: 'fail' }], set: [
              { to: 81, from: { side: 'line', fieldId: 0, row: true }, allowHiddenSource: false },
              { to: 82, from: { side: 'header', fieldId: 91, viaFieldId: 33 }, allowHiddenSource: false },
            ] },
          { code: 'undo', kind: 'reverse', targetModuleKey: 'stock-move', ofEvent: 'ship-post', ofEffect: 'post', ofRecordFieldId: 44 },
        ],
        catchUp: { states: [12] },
      },
    };
    expect(buildEvent(draftFromEvent(packaged), 'ship')).toEqual(packaged);
  });

  it('原樣送回格式 22 的鍵：match（含 reject 訊息）、as、from.as、布林 eachWhere（s2g5 C-08、D-100、D-108）', () => {
    const packaged: ModuleEvent = {
      ...shipEvent,
      definition: {
        trigger: { on: 'transition', toState: 12 },
        effects: [
          { code: 'mk-lot', kind: 'create', targetModuleKey: 'lot', each: 'rcv-lot', as: 'lot',
            match: { fieldIds: [61, 62], mode: 'reject', message: { 'zh-TW': '已有 {f:62}' } }, set: [
              { to: 61, from: { side: 'line', fieldId: 71, viaFieldId: 70 }, allowHiddenSource: false },
              { to: 62, from: { side: 'line', fieldId: 72 }, allowHiddenSource: false },
            ] },
          { code: 'post', kind: 'create', targetModuleKey: 'move', each: 'rcv-lot',
            eachWhere: [{ viaFieldId: 70, fieldId: 9, optionIds: [], is: true }], set: [
              { to: 81, from: { side: 'line', fieldId: 0, as: 'lot' }, allowHiddenSource: false },
            ] },
        ],
      },
    };
    expect(buildEvent(draftFromEvent(packaged), 'ship')).toEqual(packaged);
  });

  it('原樣送回格式 30 的取值鏈與查表（s3c K-02）；填了常數就改送常數', () => {
    const lookup = { moduleKey: 'map', match: [{ fieldId: 5, from: { side: 'header', fieldId: 21 } }], valueFieldId: 6, asSystem: true, activeFieldId: 7 };
    const packaged: ModuleEvent = {
      ...shipEvent,
      definition: {
        trigger: { on: 'transition', toState: 12 },
        effects: [
          { code: 'post', kind: 'create', targetModuleKey: 'move',
            lines: [{ moduleKey: 'move-line', each: 'ship-line', skipIfZero: [91], set: [{ to: 91, from: { side: 'line', fieldId: 41 }, allowHiddenSource: false }] }],
            set: [
              { to: 81, chain: [{ from: { side: 'header', fieldId: 22 } }, { lookup }], allowHiddenSource: false },
              { to: 82, lookup, allowHiddenSource: true },
            ] },
        ],
      },
    };
    const draft = draftFromEvent(packaged);
    expect(draft.effects[0].set.every(setIsComplete)).toBe(true);
    expect(buildEvent(draft, 'ship')).toEqual(packaged);

    draft.effects[0].set[1].value = 'x';
    expect(buildEvent(draft, 'ship')!.definition.effects[0].set![1]).toEqual({ to: 82, const: 'x', allowHiddenSource: false });
  });

  it('keeps a custom effect exactly as the API stored it', () => {
    const custom: ModuleEvent = {
      ...shipEvent, definition: { trigger: { on: 'create' }, effects: [{ code: 'x', kind: 'custom', handler: 'notify', args: { a: 1 } }] },
    };
    expect(buildEvent(draftFromEvent(custom), 'ship')).toEqual(custom);
  });

  it('is not buildable until the required picks are made', () => {
    const d = emptyEventDraft();
    expect(buildEvent(d, 'ship')).toBeUndefined();
    d.key = 'e1';
    expect(buildEvent(d, 'ship')).toBeUndefined(); // no zh-TW name
    d.name = { 'zh-TW': 'x' };
    expect(buildEvent(d, 'ship')).toBeDefined(); // create trigger, no effects, is valid input (server decides)
    d.on = 'transition';
    expect(buildEvent(d, 'ship')).toBeUndefined(); // needs the target state
    d.toState = 12;
    expect(buildEvent(d, 'ship')?.definition.trigger).toEqual({ on: 'transition', toState: 12 });
  });

  it('drops the trigger parts that do not belong to the chosen type', () => {
    const d = draftFromEvent(shipEvent);
    d.on = 'update';
    d.watch = [5];
    const t = buildEvent(d, 'ship')!.definition.trigger;
    expect(t).toEqual({ on: 'update', watch: [5] });
  });

  it('refuses incomplete effects and mapping rows', () => {
    const d = draftFromEvent(shipEvent);
    d.effects[0]!.set.push(emptySet());
    expect(buildEvent(d, 'ship')).toBeUndefined();
    expect(setIsComplete(emptySet())).toBe(false);
    d.effects[0]!.set.pop();
    d.effects[1]!.via = null;
    expect(buildEvent(d, 'ship')).toBeUndefined();
  });

  it('an update effect only reads the header side', () => {
    const d = draftFromEvent(shipEvent);
    const row = { ...emptySet(), to: 9, source: 'from' as const, side: 'line' as const, fieldId: 3 };
    d.effects[1]!.set = [row];
    expect(buildEvent(d, 'ship')!.definition.effects[1]!.set).toEqual([{ to: 9, from: { side: 'header', fieldId: 3 }, allowHiddenSource: false }]);
  });

  it('a mapping from a constant never asks to copy hidden values', () => {
    const d = draftFromEvent(shipEvent);
    d.effects[1]!.set = [{ ...emptySet(), to: 9, source: 'const', value: 5, allowHiddenSource: true }];
    expect(buildEvent(d, 'ship')!.definition.effects[1]!.set).toEqual([{ to: 9, const: 5, allowHiddenSource: false }]);
  });

  it('numbers new effect codes without clashing', () => {
    expect(nextEffectCode([])).toBe('effect-1');
    expect(nextEffectCode([emptyEffect('effect-1'), emptyEffect('effect-3')])).toBe('effect-2');
  });
});

describe('hidden source fields', () => {
  it('collects the fields hidden for any group', () => {
    const ids = hiddenFieldIds({ groups: [], users: [], options: [], fields: [
      { fieldId: 41, groupId: 1, access: 'hidden' }, { fieldId: 42, groupId: 1, access: 'readOnly' }, { fieldId: 41, groupId: 2, access: 'hidden' },
    ] });
    expect([...ids]).toEqual([41]);
  });

  it('reads field ids out of a formula', () => {
    expect(formulaFieldIds('-{41} * ({7} + 2)')).toEqual([41, 7]);
  });

  it('skips braces inside text literals of a formula', () => {
    expect(formulaFieldIds('IF("{3}" = "{tag}", {7}, 0) & "{9')).toEqual([7]);
  });

  it('flags a mapping whose source field or formula uses a hidden field', () => {
    const hidden = new Set([41]);
    expect(usesHiddenSource({ ...emptySet(), source: 'from', fieldId: 41 }, hidden)).toBe(true);
    expect(usesHiddenSource({ ...emptySet(), source: 'from', fieldId: 40 }, hidden)).toBe(false);
    expect(usesHiddenSource({ ...emptySet(), source: 'formula', expr: '-{41}' }, hidden)).toBe(true);
    expect(usesHiddenSource({ ...emptySet(), source: 'const', value: 1 }, hidden)).toBe(false);
  });
});

describe('usesAllowHiddenSource（看實際送出的 payload）', () => {
  const withEffects = (effects: ModuleEvent['definition']['effects']): ModuleEvent =>
    ({ ...shipEvent, definition: { ...shipEvent.definition, effects } });
  const payload = (e: ModuleEvent) => buildEvent(draftFromEvent(e), 'ship');

  it('送出的對應真的帶旗標時為 true（含原樣送回的自訂效果）', () => {
    expect(usesAllowHiddenSource(payload(shipEvent))).toBe(true);
    expect(usesAllowHiddenSource(payload(withEffects([
      { code: 'ext', kind: 'custom', handler: 'notify', set: [{ to: 1, const: 1, allowHiddenSource: true }] },
    ])))).toBe(true);
  });

  it('常值對應帶旗標：送出時清成 false，不算', () => {
    expect(usesAllowHiddenSource(payload(withEffects([
      { code: 'post', kind: 'create', targetModuleKey: 'stock-move', set: [{ to: 74, const: 'opt_55', allowHiddenSource: true }] },
    ])))).toBe(false);
  });

  it('沖銷效果附帶 set：送出時不帶 set，不算', () => {
    expect(usesAllowHiddenSource(payload(withEffects([
      { code: 'undo', kind: 'reverse', targetModuleKey: 'stock-move', ofEvent: 'ship-post', ofEffect: 'post',
        set: [{ to: 71, from: { side: 'line', fieldId: 41 }, allowHiddenSource: true }] },
    ])))).toBe(false);
  });

  it('還組不出 payload 時為 false（存檔鈕另由缺欄位停用）', () => {
    expect(usesAllowHiddenSource(undefined)).toBe(false);
  });
});

describe('groupEventErrors', () => {
  it('puts each message where the person can act on it', () => {
    const g = groupEventErrors({
      key: ['代碼已被使用'], name: ['請輸入名稱'],
      'definition.trigger.toState': ['目標狀態不在狀態流程內'], 'definition.when': ['條件的欄位不屬於來源模組'],
      'definition.effects[0].set[1].to': ['目的欄位型別不相容'],
      'definition.effects[0].targetModuleKey': ['目標模組不存在'],
      'definition.effects[2]': ['循環：a → b → a'],
      definition: ['事件最多 10 個效果'],
    });
    expect(g.key).toEqual(['代碼已被使用']);
    expect(g.name).toEqual(['請輸入名稱']);
    expect(g.trigger).toEqual(['目標狀態不在狀態流程內']);
    expect(g.when).toEqual(['條件的欄位不屬於來源模組']);
    expect(g.effects.get(0)?.set.get(1)).toEqual(['目的欄位型別不相容']);
    expect(g.effects.get(0)?.own).toEqual(['目標模組不存在']);
    expect(g.effects.get(2)?.own).toEqual(['循環：a → b → a']);
    expect(g.general).toEqual(['事件最多 10 個效果']);
  });
});

describe('必填語系（政策 locale.requiredText）', () => {
  afterEach(() => setLocaleSettings({ requiredText: ['zh-TW'] }));

  it('必填改成英文時，新增只有繁中名稱不能送，只有英文就過', () => {
    setLocaleSettings({ requiredText: ['en-US'] });
    expect(buildEvent(draftFromEvent(shipEvent), 'ship')).toBeUndefined();
    const d = draftFromEvent(shipEvent);
    d.name = { 'en-US': 'Ship post' };
    expect(buildEvent(d, 'ship')).toBeDefined();
  });

  it('編輯既有只有繁中的事件，沒改名稱就能送；改了名稱才要求補語系', () => {
    setLocaleSettings({ requiredText: ['zh-TW', 'en-US'] });
    expect(buildEvent(draftFromEvent(shipEvent), 'ship', { ...shipEvent.name })).toBeDefined();
    const d = draftFromEvent(shipEvent);
    d.name = { 'zh-TW': '出貨過帳二' };
    expect(buildEvent(d, 'ship', { ...shipEvent.name })).toBeUndefined();
  });
});
