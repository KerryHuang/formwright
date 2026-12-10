// 一次性新金鑰提示（設計 §5.3：原值只在新增時顯示這一次）要不要留著（o3c r3 走查）：
// 只有換到別的實例、關閉詳細、或撤銷的正是這把新金鑰時才清掉；同一個實例重新讀取（撤銷舊金鑰、改名、靜音）照樣留著，
// 否則換掉外洩金鑰時先新增、再撤銷舊的，還沒複製的新金鑰就再也拿不回來。

export interface ShownKey {
  instanceId: string;
  keyId: string;
  key: string;
}

export type KeyChange = { selected: string | null } | { revoked: string };

export function keepShownKey(shown: ShownKey | null, change: KeyChange): ShownKey | null {
  if (!shown) return null;
  if ("revoked" in change) return change.revoked === shown.keyId ? null : shown;
  return change.selected === shown.instanceId ? shown : null;
}
