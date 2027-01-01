import { defineRouter } from '#q-app';
import { createRouter, createWebHistory } from 'vue-router';
import { queryClient } from 'src/boot/tanstack-query';
import { setAuthHandlers } from 'src/services/api/http';
import { handlePasswordChangeRequired, handleTwoFactorEnrollmentRequired, handleUnauthorized, installAuthGuard } from './auth-guard';
import { trackNavigation } from './pending-navigation';
import { routes } from './routes';

export default defineRouter(() => {
  const router = createRouter({ history: createWebHistory(), routes });
  trackNavigation(router);
  installAuthGuard(router);
  setAuthHandlers({
    onUnauthorized: () => handleUnauthorized(router, queryClient),
    onPasswordChangeRequired: () => handlePasswordChangeRequired(router),
    onTwoFactorEnrollmentRequired: () => handleTwoFactorEnrollmentRequired(router),
  });
  return router;
});
