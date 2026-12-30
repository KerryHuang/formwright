import type { I18nText } from 'src/domain/dynamic/types';

/** 積木包群組怎麼處理：對應現有群組（groupId）、建立新群組、略過。開啟（OpenAppBody.groupMap）與更新（UpgradeBody.groupMap）都收這個形狀。 */
export interface GroupChoice { mode: 'map' | 'create' | 'skip'; groupId?: number }

/** colon 是語系的 tasks.colon（#573：標點不寫死）。 */
export interface GroupChoiceLabels { mapTo: string; colon: string; create: string; skip: string }

/** 群組對應下拉的選項（開啟對話框與更新頁共用，#168）：每個現有群組一項「對應現有群組{冒號}名稱」，再加建立新群組、略過。值是 map:&lt;id&gt;／create／skip。 */
export const groupChoiceOptions = (
  groups: readonly { id: number; nameI18n: I18nText }[], labels: GroupChoiceLabels, name: (n: I18nText) => string,
) => [
  ...groups.map((g) => ({ label: `${labels.mapTo}${labels.colon}${name(g.nameI18n)}`, value: `map:${g.id}` })),
  { label: labels.create, value: 'create' },
  { label: labels.skip, value: 'skip' },
];

export const choiceValue = (c: { mode: string; groupId?: number | null }) => (c.mode === 'map' ? `map:${c.groupId}` : c.mode);

export const parseChoice = (value: string): GroupChoice =>
  value.startsWith('map:') ? { mode: 'map', groupId: Number(value.slice(4)) } : { mode: value as 'create' | 'skip' };
