<script setup lang="ts">
import { computed, onUnmounted, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useModules } from 'src/application/dynamic/queries/modules-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useInstantiateTemplate, useTemplates } from 'src/application/dynamic/queries/templates-queries';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { duplicateModuleName } from 'src/domain/dynamic/module-name';
import type { I18nText } from 'src/domain/dynamic/types';
import { leftoverMessages } from 'src/presentation/dynamic/designer/api-error';
import { useSends } from 'src/presentation/dynamic/pending-sends';
import { useLeaveNotify } from 'src/presentation/dynamic/use-leave-notify';
import I18nTextInput from 'src/presentation/dynamic/designer/I18nTextInput.vue';
import { check, uncheck } from 'src/presentation/dynamic/designer/template-selection';
import type { TemplateFieldSummary, TemplateSummary } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import { useDesignerCodesStore } from 'src/stores/use-designer-codes-store';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import { useSessionToast } from 'src/stores/session-notices';

const open = defineModel<boolean>({ required: true });
const toast = useSessionToast();
const { t, locale } = useI18n();
const codes = useDesignerCodesStore();
const templates = useTemplates();
const instantiate = useInstantiateTemplate();
const modules = useModules();
const me = useMe();
const { watchLeave, openResult } = useLeaveNotify(() => [['templates'], ['modules']]);
const { sending, begin } = useSends();
// 按關閉（父層也會把對話框拿掉）就不再屬於進行中的那次送出
let closed = 0;
onUnmounted(() => { closed++; });
// 沒有「權限設定」時後端照建、略過範本的權限建議，成功後的 warnings 會再說一次
const skipsPermissions = computed(() => me.data.value !== undefined && !me.data.value.permissionAdmin);

const picked = ref<TemplateSummary | null>(null);
const forms = ref<Record<string, { key: string; name: I18nText }>>({});
const selected = ref(new Set<string>());
const messages = ref<string[]>([]);

/** All modules' fields flattened with qualified codes, the shape template-selection works on. */
const flat = computed<TemplateFieldSummary[]>(() =>
  (picked.value?.modules ?? []).flatMap((m) => m.fields.map((f) => ({ ...f, code: `${m.code}.${f.code}` }))));

// 範本清單被拒：選好的範本連同內容一起收掉；送出中的結果改用通知說
useDialogScope({ denied: () => templates.losses.value }, () => { picked.value = null; messages.value = []; });
watch(open, (v) => { if (!v) { closed++; picked.value = null; } }, { flush: 'sync' });

function pick(tpl: TemplateSummary) {
  picked.value = tpl;
  forms.value = Object.fromEntries(tpl.modules.map((m) => [m.code, { key: m.key, name: { ...m.name } }]));
  selected.value = new Set(tpl.modules.flatMap((m) => m.fields.map((f) => `${m.code}.${f.code}`)));
  messages.value = [];
}
const toggle = (code: string, on: boolean) => {
  selected.value = on ? check(flat.value, selected.value, code) : uncheck(flat.value, selected.value, code);
};
const headerName = (code: string) => {
  const h = picked.value?.modules.find((m) => m.code === code);
  return h ? resolveI18n(h.name, locale.value) : code;
};

async function submit() {
  const tpl = picked.value!;
  // 建立沒有冪等鍵，只用來擋重複送出
  const send = begin(`template:${tpl.key}`, null);
  if (!send) return;
  messages.value = [];
  // 撞名只提醒、不擋建立：用送出前的模組清單比對（建立成功後清單會重抓，新模組自己也在裡面）；明細模組不上選單，不提醒
  const duplicates = new Set(tpl.modules.filter((m) => !m.detailOf)
    .map((m) => duplicateModuleName(modules.data.value ?? [], forms.value[m.code]!.name, locale.value))
    .filter((name) => name !== undefined));
  const name = resolveI18n(tpl.name, locale.value);
  const names = new Map(tpl.modules.map((m) => [m.code, resolveI18n(forms.value[m.code]!.name, locale.value)]));
  const mine = closed;
  const trip = watchLeave(() => closed === mine && picked.value === tpl);
  try {
    const r = await instantiate.mutateAsync({
      key: tpl.key,
      body: {
        modules: tpl.modules.map((m) => ({ code: m.code, key: forms.value[m.code]!.key, name: forms.value[m.code]!.name })),
        excludeFields: flat.value.filter((f) => !selected.value.has(f.code)).map((f) => f.code),
      },
    });
    const place = await trip.where();
    if (place === 'ended') return;
    const left = () => {
      const lines = [...r.warnings, ...[...duplicates].map((d) => t('designer.duplicateName', { name: d }))];
      trip.notifyLeft(lines.length ? 'warning' : 'positive', t('designer.template.leftDone', { name }), lines);
    };
    if (place === 'left') {
      left();
      return;
    }
    for (const message of r.warnings) toast({ type: 'warning', message });
    toast({ type: 'positive', message: t('designer.template.created') });
    for (const duplicate of duplicates) {
      toast({
        type: 'warning', message: t('designer.duplicateName', { name: duplicate }), timeout: 10000, multiLine: true,
        attrs: { 'data-testid': 'module-name-duplicate-hint' },
      });
    }
    open.value = false;
    const first = r.modules[0];
    if (first) await openResult(trip, `/system/dynamic-modules/${first.key}`, names.get(first.code) ?? first.key, left);
  } catch (e) {
    const msgs = leftoverMessages(e as ApiError, []);
    if (!msgs.length) msgs.push(t('designer.saveFailed'));
    const place = await trip.where();
    if (place === 'left') trip.notifyLeft('negative', t('designer.template.leftFailed', { name }), msgs);
    else if (place === 'here') messages.value = msgs;
  } finally {
    trip.stop();
    send.end();
  }
}
</script>

<template>
  <q-dialog v-model="open" persistent>
    <q-card style="width: 560px; max-width: 90vw">
      <q-card-section class="text-h6">
        {{ picked ? resolveI18n(picked.name, locale) : t('designer.template.choose') }}
      </q-card-section>
      <q-card-section v-if="skipsPermissions" class="text-warning q-pb-none" data-testid="template-permissions-skipped">
        {{ t('designer.template.permissionsSkipped') }}
      </q-card-section>
      <q-card-section v-if="messages.length" class="text-negative" data-testid="template-error">
        <div v-for="m in messages" :key="m">{{ m }}</div>
      </q-card-section>

      <q-card-section v-if="!picked" class="q-pt-none">
        <q-list bordered separator>
          <q-item v-for="tpl in templates.data.value ?? []" :key="tpl.key" clickable :data-testid="`template-${tpl.key}`" @click="pick(tpl)">
            <q-item-section>
              <q-item-label>{{ resolveI18n(tpl.name, locale) }}</q-item-label>
              <q-item-label v-if="tpl.description" caption>{{ resolveI18n(tpl.description, locale) }}</q-item-label>
            </q-item-section>
            <q-item-section side>
              <q-badge outline>{{ t(tpl.source === 'builtIn' ? 'designer.template.builtIn' : 'designer.template.imported') }}</q-badge>
            </q-item-section>
          </q-item>
          <q-item v-if="templates.isSuccess.value && !templates.data.value?.length">
            <q-item-section class="text-muted">{{ t('designer.template.noTemplates') }}</q-item-section>
          </q-item>
        </q-list>
      </q-card-section>

      <q-card-section v-else class="q-pt-none q-gutter-md" style="max-height: 60vh; overflow: auto">
        <q-card v-for="m in picked.modules" :key="m.code" flat bordered :data-testid="`module-card-${m.code}`">
          <q-card-section class="q-gutter-sm">
            <div class="text-subtitle2">
              <span :class="{ code: codes.show }">{{ codes.show ? m.code : resolveI18n(m.name, locale) }}</span>
              <q-badge v-if="m.detailOf" outline color="primary" class="q-ml-sm">{{ t('designer.template.detailOf', { header: headerName(m.detailOf) }) }}</q-badge>
            </div>
            <q-input v-model="forms[m.code]!.key" :label="t('designer.key')" outlined dense :data-testid="`module-key-${m.code}`" />
            <I18nTextInput v-model="forms[m.code]!.name" :label="t('designer.name')" />
            <div class="text-caption text-muted">{{ t('designer.template.fields') }}</div>
            <div v-for="f in m.fields" :key="f.code">
              <q-checkbox
                dense :model-value="selected.has(`${m.code}.${f.code}`)" :disable="f.locked"
                :label="resolveI18n(f.label, locale) + (f.locked ? `（${t('designer.template.locked')}）` : '')"
                :data-testid="`field-${m.code}.${f.code}`"
                @update:model-value="(v: boolean) => toggle(`${m.code}.${f.code}`, v)"
              />
            </div>
          </q-card-section>
        </q-card>
      </q-card-section>

      <q-card-actions align="right">
        <q-btn v-if="picked" flat :label="t('designer.template.back')" @click="picked = null" />
        <q-btn flat :label="t('designer.close')" @click="open = false" />
        <q-btn v-if="picked" color="primary" :label="t('designer.template.create')" :loading="!!picked && sending(`template:${picked.key}`)" data-testid="template-create" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
