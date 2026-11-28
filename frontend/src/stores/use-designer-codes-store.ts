import { defineStore } from 'pinia';
import { computed, ref } from 'vue';
import { useIdentityStore } from './use-identity-store';

const storageKey = (userId: string) => `formwright:designer-show-codes:${userId}`;

/** 沒存過、內容壞掉或儲存空間被封鎖都當關。 */
function read(userId: string): boolean {
  if (!userId) return false;
  try {
    return localStorage.getItem(storageKey(userId)) === 'true';
  } catch {
    return false;
  }
}

function write(userId: string, show: boolean) {
  if (!userId) return;
  try {
    localStorage.setItem(storageKey(userId), String(show));
  } catch {
    // 無痕或被封鎖時只在這次瀏覽有效
  }
}

/** 設計器的「顯示代碼」開關：模組清單頁、模組編輯頁與各分頁共用同一個值，每個使用者各記一份。 */
export const useDesignerCodesStore = defineStore('designer-codes', () => {
  const identity = useIdentityStore();
  const changed = ref<Record<string, boolean>>({});
  const show = computed({
    get: () => changed.value[identity.userId] ?? read(identity.userId),
    set: (v: boolean) => {
      changed.value = { ...changed.value, [identity.userId]: v };
      write(identity.userId, v);
    },
  });
  return { show };
});
