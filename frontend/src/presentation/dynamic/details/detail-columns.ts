import { lockedFillKeys } from 'src/domain/dynamic/fill';
import type { FieldType, SchemaField } from 'src/domain/dynamic/types';
import { isNumericField } from 'src/presentation/dynamic/numeric-field';
import { COMPUTED } from 'src/presentation/dynamic/rule-state';

const NARROW = 75;
const TOGGLE = 80;
const NUMBER = 100;
const MONEY = 110;
const TEXT = 120;
const REFERENCE = 140;
const PICKER = 150;
const DATETIME = 190;

/** 明細表格各型別看得清楚的最小欄寬（px，含儲存格與輸入框內距約 45px）；版面技術限制，只在這裡定義（#278）。 */
const MIN_WIDTH: Record<FieldType, number> = {
  autonumber: NARROW, boolean: TOGGLE,
  integer: NUMBER, decimal: NUMBER, formula: NUMBER, rollup: NUMBER, currency: MONEY,
  percent: TEXT, text: TEXT, email: TEXT, phone: TEXT, url: TEXT,
  reference: REFERENCE,
  date: PICKER, time: PICKER, enum: PICKER, multienum: PICKER, user: PICKER, textarea: PICKER, attachment: PICKER,
  datetime: DATETIME,
};
export const minWidthOf = (f: SchemaField) => MIN_WIDTH[f.type];

/**
 * 只讀的結果明細（計畫的執行紀錄）用的欄寬：沒有輸入框，欄名與文字可以換行，只要放得下短數字與四、五個中文字；
 * 內建的十幾欄在 1366 扣掉側邊選單後要全部放得進表格。
 */
export const readonlyMinWidthOf = (f: SchemaField) => (f.type === 'autonumber' ? 50 : isNumericField(f) ? 70 : 84);

/**
 * 放不下時收到列下方的欄：依欄位本身的設定（計算、唯讀、鎖定帶入），不看這一列目前能不能改，欄位才不會忽隱忽現。
 * manualKeys 是記帳後伺服器開放手動登記的履約欄位，要輸入，所以不收。
 */
export function secondaryKeys(fields: SchemaField[], manualKeys: Set<string>): Set<string> {
  const locked = lockedFillKeys(fields);
  return new Set(fields
    .filter((f) => !manualKeys.has(f.key) && (COMPUTED.has(f.type) || f.config.readOnly || locked.has(f.key)))
    .map((f) => f.key));
}
