import { describe, expect, it } from 'vitest';
import {
  buildConversion, canConvert, convertLines, defaultQuantities, draftFromConversion, emptyConversionDraft, groupPreview, quantityError,
  quantityErrors, serverLineErrors,
} from './conversion';
import type { Conversion, ConversionLineStatus } from './types';

const line = (lineId: number, quantity: number, converted: number, maxQuantity = Math.max(0, quantity - converted)): ConversionLineStatus =>
  ({ lineId, title: `L${lineId}`, quantity, converted, remaining: quantity - converted, maxQuantity });
const lines = [line(1, 10, 4), line(2, 5, 5), line(3, 3, 4)];

describe('quantities', () => {
  it('defaults to the remaining quantity, never below 0', () => {
    expect(defaultQuantities(lines)).toEqual({ 1: 6, 2: 0, 3: 0 });
  });
  it('validates against the line maximum', () => {
    expect(quantityError(6, 6)).toBeNull();
    expect(quantityError(0, 6)).toBeNull();
    expect(quantityError(6.5, 6)).toBe('exceeds');
    expect(quantityError(-1, 6)).toBe('negative');
    expect(quantityError(null, 6)).toBe('invalid');
    expect(quantityError(Number.NaN, 6)).toBe('invalid');
    expect(quantityError('3', 6)).toBe('invalid');
    expect(quantityError(1, 0)).toBe('exceeds');
  });
  it('VG-18: without a maximum (tolerance hidden) only blank and negative are refused', () => {
    expect(quantityError(999, undefined)).toBeNull();
    expect(quantityError(-1, undefined)).toBe('negative');
    expect(quantityError(null, undefined)).toBe('invalid');
    const hidden = [{ lineId: 1, title: 'L1', quantity: 100, converted: 105, remaining: -5 }];
    expect(defaultQuantities(hidden)).toEqual({ 1: 0 });
    expect(canConvert(hidden, { 1: 3 })).toBe(true);
  });
  it('maps errors per line', () => {
    expect([...quantityErrors(lines, { 1: 7, 2: 0, 3: 0 })]).toEqual([[1, 'exceeds']]);
  });
  it('TOL-03/04/06: the server maximum is the limit, not the remaining quantity', () => {
    const tolerant = [line(1, 100, 0, 105), line(2, 100, 100, 5)];
    expect(defaultQuantities(tolerant)).toEqual({ 1: 100, 2: 0 });
    expect([...quantityErrors(tolerant, { 1: 105, 2: 5 })]).toEqual([]);
    expect([...quantityErrors(tolerant, { 1: 106, 2: 6 })]).toEqual([[1, 'exceeds'], [2, 'exceeds']]);
    expect(canConvert(tolerant, { 1: 0, 2: 5 })).toBe(true);
  });
  it('can convert when nothing is wrong and at least one line is above 0', () => {
    expect(canConvert(lines, { 1: 6, 2: 0, 3: 0 })).toBe(true);
    expect(canConvert(lines, { 1: 0, 2: 0, 3: 0 })).toBe(false);
    expect(canConvert(lines, { 1: 7, 2: 0, 3: 0 })).toBe(false);
  });
  it('sends only the lines above 0, in order', () => {
    expect(convertLines(lines, { 1: 2, 2: 0, 3: 0 })).toEqual([{ sourceLineId: 1, quantity: 2 }]);
  });
  it('maps server lines[i].quantity back to the source line', () => {
    const sent = [{ sourceLineId: 1, quantity: 2 }, { sourceLineId: 3, quantity: 1 }];
    const out = serverLineErrors({ 'lines[1].quantity': ['too many'], 'lines[9].quantity': ['x'], other: ['y'] }, sent);
    expect([...out]).toEqual([[3, ['too many']]]);
  });
});

describe('group preview (s4p K-08)', () => {
  const grouped = (lineId: number, key: string | undefined, label: string): ConversionLineStatus =>
    ({ ...line(lineId, 10, 0), group: key === undefined ? { label } : { key, label } });
  it('lists groups in first-seen order with line counts, only for lines converted this time', () => {
    const ls = [grouped(1, '7', '甲木材行'), grouped(2, '8', '乙五金行'), grouped(3, '7', '甲木材行'), grouped(4, '9', '丙木業')];
    expect(groupPreview(ls, { 1: 20, 2: 1, 3: 3, 4: 0 })).toEqual({
      groups: [{ key: '7', label: '甲木材行', lines: 2 }, { key: '8', label: '乙五金行', lines: 1 }], blanks: [],
    });
  });
  it('flags a blank group value as a line that cannot be converted', () => {
    const ls = [grouped(1, '7', '甲木材行'), grouped(2, undefined, '')];
    expect(groupPreview(ls, { 1: 20, 2: 5 })!.blanks).toEqual([2]);
    expect(groupPreview(ls, { 1: 20, 2: 0 })!.blanks).toEqual([]);
  });
  it('is undefined when the conversion does not group', () => {
    expect(groupPreview(lines, { 1: 6 })).toBeUndefined();
  });
});

describe('conversion draft', () => {
  const conversion: Conversion = {
    key: 'quote-to-order', name: { 'zh-TW': 'A 轉 B' }, sourceModuleKey: 'quote', targetModuleKey: 'order', active: true,
    definition: {
      sourceStates: [12],
      header: { sourceFieldId: 80, copy: [{ from: 21, to: 71 }] },
      lines: { sourceModuleKey: 'quoteLine', targetModuleKey: 'orderLine', sourceLineFieldId: 90, quantity: { from: 41, to: 91 }, copy: [{ from: 42, to: 92 }], tolerancePercent: null },
    },
  };

  it('round-trips a saved conversion', () => {
    expect(buildConversion(draftFromConversion(conversion))).toEqual(conversion);
  });
  it('TOL-01: carries the tolerance through the draft; blank or 0 is sent as null', () => {
    const saved: Conversion = { ...conversion, definition: { ...conversion.definition, lines: { ...conversion.definition.lines!, tolerancePercent: 5 } } };
    const d = draftFromConversion(saved);
    expect(d.tolerancePercent).toBe(5);
    expect(buildConversion(d)).toEqual(saved);
    for (const empty of [0, null]) expect(buildConversion({ ...d, tolerancePercent: empty })!.definition.lines!.tolerancePercent).toBeNull();
    // Out of range goes to the server as typed, which answers with the message.
    expect(buildConversion({ ...d, tolerancePercent: 101 })!.definition.lines!.tolerancePercent).toBe(101);
  });
  it('s4p3 K-09：limit 預設 always 不送；關掉「轉出後改數量也要檢查上限」送 onConvert，載入 onConvert 時開關是關的', () => {
    const d = draftFromConversion(conversion);
    expect(d.limitOnSave).toBe(true);
    expect(buildConversion(d)!.definition.lines).not.toHaveProperty('limit');
    expect(buildConversion({ ...d, limitOnSave: false })!.definition.lines!.limit).toBe('onConvert');
    const onConvert: Conversion = { ...conversion, definition: { ...conversion.definition, lines: { ...conversion.definition.lines!, limit: 'onConvert' } } };
    expect(draftFromConversion(onConvert).limitOnSave).toBe(false);
    expect(buildConversion(draftFromConversion(onConvert))).toEqual(onConvert);
  });
  it('S2G5-N9: a pack-declared subLines (with quantity) is never sent back and never touched, so the server keeps it', () => {
    const subLines = { sourceModuleKey: 'a-lot', targetModuleKey: 'b-lot', sourceField: 9, copy: [{ from: 1, to: 2 }], quantity: { from: 3, to: 4, sourceField: 9 } };
    const saved: Conversion = { ...conversion, definition: { ...conversion.definition, lines: { ...conversion.definition.lines!, subLines } } };
    const out = buildConversion(draftFromConversion(saved))!;
    expect(out.definition.lines).not.toHaveProperty('subLines');
    expect(out).toEqual(conversion);
    expect(saved.definition.lines!.subLines).toEqual(subLines);
    // Editing other things in the draft still leaves it out.
    const d = draftFromConversion(saved);
    d.tolerancePercent = 5;
    expect(buildConversion(d)!.definition.lines).not.toHaveProperty('subLines');
  });
  it('K-01: a loaded groupBy always goes back (leaving it out clears it); clearing sends null; headerFromLines is never sent', () => {
    const groupBy = [{ fieldId: 33, to: 72 }];
    const saved: Conversion = {
      ...conversion,
      definition: { ...conversion.definition, lines: { ...conversion.definition.lines!, groupBy, headerFromLines: [{ fn: 'min', from: 34, to: 73 }] } },
    };
    const out = buildConversion(draftFromConversion(saved))!;
    expect(out.definition.lines!.groupBy).toEqual(groupBy);
    expect(out.definition.lines).not.toHaveProperty('headerFromLines');
    const d = draftFromConversion(saved);
    d.groupBy = [];
    expect(buildConversion(d)!.definition.lines!.groupBy).toBeNull();
    expect(buildConversion(draftFromConversion(conversion))!.definition.lines).not.toHaveProperty('groupBy');
  });
  it('builds a header-only conversion without lines', () => {
    const header: Conversion = { ...conversion, definition: { sourceStates: [], header: conversion.definition.header } };
    const built = buildConversion(draftFromConversion(header))!;
    expect(built.definition).toEqual(header.definition);
    expect('lines' in built.definition).toBe(false);
  });
  it('drops half-filled map rows', () => {
    const d = draftFromConversion(conversion);
    d.headerCopy.push({ from: 5, to: null });
    expect(buildConversion(d)!.definition.header.copy).toEqual([{ from: 21, to: 71 }]);
  });
  it('builds nothing while a required pick is missing', () => {
    expect(buildConversion(emptyConversionDraft())).toBeUndefined();
    expect(buildConversion({ ...draftFromConversion(conversion), sourceLineFieldId: null })).toBeUndefined();
    expect(buildConversion({ ...draftFromConversion(conversion), key: ' ' })).toBeUndefined();
  });
});
