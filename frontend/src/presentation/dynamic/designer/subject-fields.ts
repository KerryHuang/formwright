import type { DesignerBlock, DesignerField, ModuleDetail } from 'src/domain/dynamic/types';

/**
 * 資料範圍依據的候選欄位（HRM 設計 §8.2），與後端 ModuleSubjectRules 一致（最終仍由後端驗證）。
 * 人員：本模組啟用中的使用者欄位；或參照欄位，其目標模組自己的人員依據是使用者欄位（只准一層，不能指向自己）。
 * 部門：參照到 department 實體的參照欄位。
 */
const activeFields = (blocks: DesignerBlock[]): DesignerField[] =>
  blocks.flatMap((b) => b.fields).filter((f) => f.status === 'Active');

/** 參照目標模組（key）的明細；沒載入（載入中、失敗）的不在裡面。 */
export type SubjectTargets = Readonly<Record<string, Pick<ModuleDetail, 'subjectPersonFieldId' | 'blocks'> | undefined>>;

/** 要載入明細才能判斷的參照目標模組 key（不含自己）。 */
export const subjectTargetKeys = (blocks: DesignerBlock[], moduleKey: string): string[] => [...new Set(
  activeFields(blocks).flatMap((f) => (f.type === 'reference' && f.config.refTarget?.kind === 'module' && f.config.refTarget.key !== moduleKey ? [f.config.refTarget.key] : [])))];

const targetPersonIsUser = (t: SubjectTargets[string]) =>
  !!t && t.subjectPersonFieldId != null && t.blocks.flatMap((b) => b.fields).some((f) => f.id === t.subjectPersonFieldId && f.type === 'user');

/** targets 缺該模組時不列（fail closed）。 */
export const personCandidates = (blocks: DesignerBlock[], moduleKey: string, targets: SubjectTargets): DesignerField[] =>
  activeFields(blocks).filter((f) => f.type === 'user'
    || (f.type === 'reference' && f.config.refTarget?.kind === 'module' && f.config.refTarget.key !== moduleKey && targetPersonIsUser(targets[f.config.refTarget.key])));

export const departmentCandidates = (blocks: DesignerBlock[]): DesignerField[] =>
  activeFields(blocks).filter((f) => f.type === 'reference' && f.config.refTarget?.kind === 'entity' && f.config.refTarget.key === 'department');
