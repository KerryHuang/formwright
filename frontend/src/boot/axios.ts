import { defineBoot } from '#q-app';
import { Dialog } from 'quasar';
import { currentLocale, tFor } from 'src/i18n/translate';
import WarningRowsDialog from 'src/presentation/dynamic/list/WarningRowsDialog.vue';
import { http, setWarningConfirm } from 'src/services/api/http';

export default defineBoot(({ app }) => {
  app.config.globalProperties.$http = http;
  // 警告確認（s2g4 C-07）：檢查的警告、用掉別人已佔用的量，問過才重送
  setWarningConfirm((message, rows, context) => new Promise((resolve) => {
    if (rows?.length) {
      const dialog = Dialog.create({ component: WarningRowsDialog, componentProps: { rows, fileName: context?.fileName } })
        .onOk(() => resolve(true)).onCancel(() => resolve(false));
      context?.signal.addEventListener('abort', () => dialog.hide());
      return;
    }
    const t = tFor(currentLocale());
    Dialog.create({
      title: t('common.acknowledgeTitle'), message, persistent: true,
      ok: { label: t('common.acknowledgeOk'), color: 'warning', unelevated: true }, cancel: { label: t('dynamic.cancel'), flat: true },
    }).onOk(() => resolve(true)).onCancel(() => resolve(false));
  }));
});
