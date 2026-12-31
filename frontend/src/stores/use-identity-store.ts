import { defineStore } from 'pinia';
import { ref } from 'vue';
import type { NameLimits, User } from 'src/domain/dynamic/types';
import { endSessionNotices } from './session-notices';

/** Session identity. The cookie is the real session; this only mirrors who is signed in ('' = signed out). */
export const useIdentityStore = defineStore('identity', () => {
  const userId = ref('');
  const mustChangePassword = ref(false);
  /** Demo accounts have no password; the change-password link and page are unavailable to them. */
  const isDemoAccount = ref(false);
  /** 強制雙因素的寬限已過、還沒啟用（帳號安全設計 §8.7）：只能開強制綁定頁，後端也只放行綁定與登出。 */
  const twoFactorEnrollmentRequired = ref(false);
  /** 技術限制（GET /me 的 limits，MainLayout 填）；還沒拿到時輸入框不設上限、由後端擋，有筆數上限的「新增」先停用。 */
  const nameLimits = ref<NameLimits>();
  /** Users from GET /users, filled by MainLayout. */
  const users = ref<User[]>([]);

  function setSession(id: string, mustChange = false) {
    userId.value = id;
    mustChangePassword.value = mustChange;
  }

  function setDemoAccount(v: boolean) {
    isDemoAccount.value = v;
  }

  function setEnrollmentRequired(v: boolean) {
    twoFactorEnrollmentRequired.value = v;
  }

  function setNameLimits(v: NameLimits | undefined) {
    nameLimits.value = v;
  }

  function setUsers(list: User[]) {
    users.value = list;
  }

  function clear() {
    endSessionNotices();
    userId.value = '';
    mustChangePassword.value = false;
    isDemoAccount.value = false;
    twoFactorEnrollmentRequired.value = false;
    nameLimits.value = undefined;
    users.value = [];
  }

  return {
    userId, mustChangePassword, isDemoAccount, twoFactorEnrollmentRequired, nameLimits, users, setSession, setDemoAccount, setEnrollmentRequired, setNameLimits,
    setUsers, clear,
  };
});
