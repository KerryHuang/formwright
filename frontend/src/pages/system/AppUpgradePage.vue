<script setup lang="ts">
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { joinList } from 'src/i18n/translate';
import { useRoute, useRouter } from 'vue-router';
import { useAdminGroups } from 'src/application/dynamic/queries/admin-queries';
import { useQueryClient } from '@tanstack/vue-query';
import { useAppUpgradePreview, useApplyAppUpgrade, useApps } from 'src/application/dynamic/queries/apps-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import DeniedField from 'src/components/framework/DeniedField.vue';
import { useDialogScope, useLockedWhenDenied } from 'src/components/framework/useDialogScope';
import ExportNameFillDialog from 'src/presentation/dynamic/upgrade/ExportNameFillDialog.vue';
import { useAppExport } from 'src/presentation/dynamic/upgrade/use-app-export';
import { choiceValue, groupChoiceOptions, parseChoice } from 'src/presentation/dynamic/apps/group-choice';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { MODULE_KEY_RE } from 'src/domain/dynamic/module-key';
import {
  applyErrorLines, CATEGORY_ORDER, confirmSections, countByChip, DEFAULT_CATEGORIES, defaultSelection, filterItems, formatProp, groupItems, isLong, mastersOnly,
  localItemId, moduleNames, NOT_APPLICABLE, reconcileSelection, selectableItems, splitSelection, toggleItem,
} from 'src/presentation/dynamic/upgrade/upgrade-view';
import type { I18nText } from 'src/domain/dynamic/types';
import MasterNotAppliedList from 'src/presentation/dynamic/apps/MasterNotAppliedList.vue';
import { useNotApplied } from 'src/presentation/dynamic/apps/not-applied';
import type { AttachedPermission, MasterNotApplied, UpgradeBody, UpgradeGroup, UpgradeGroupChoice, UpgradeImpact, UpgradeItem } from 'src/services/api/dynamic-api';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { useSessionNotify, useSessionToast } from 'src/stores/session-notices';
import { useLateNotify } from 'src/components/framework/useLateNotify';

// 更新頁（套件更新設計 §10.2）：列出差異、勾選（相依連勾）、群組對應、套用；能不能勾、預設勾不勾都照後端回應
const { t, te, locale } = useI18n();
const notifyError = useNotifyError();
const route = useRoute();
const router = useRouter();
const key = String(route.params.key);
const body = ref<UpgradeBody>({});
const preview = useAppUpgradePreview(key, body);
const applying = useApplyAppUpgrade(key);
const adminGroups = useAdminGroups();
const apps = useApps();
const qc = useQueryClient();
// 重新預覽失敗（例如另一個分頁已套用、回 409 已是最新）時不留舊清單與套用鈕：react-query 失敗時仍保留上一次的 data（走查）
const data = computed(() => (preview.error.value ? undefined : preview.data.value));
const error = computed(() => preview.error.value as ApiError | null);
const forbidden = computed(() => isForbidden(error.value));
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);

const chips = ref<string[]>([...DEFAULT_CATEGORIES]);
// 應用程式與一起更新的共用主檔放在同一份勾選清單：主檔項目的識別加 master:<主檔 id>/，跨份相依照樣連勾（§9.6.3、T37）
const allItems = computed(() => (data.value ? selectableItems(data.value) : []));
const masterItems = (id: string) => allItems.value.filter((i) => i.id.startsWith(`master:${id}/`));
const chipCounts = computed(() => countByChip(allItems.value));
const chipList = computed(() => [...CATEGORY_ORDER, NOT_APPLICABLE].filter((c) => chipCounts.value[c]));
const toggle = (c: string) => { chips.value = chips.value.includes(c) ? chips.value.filter((x) => x !== c) : [...chips.value, c]; };
const sections = computed(() => {
  if (!data.value) return [];
  return [
    {
      key: data.value.app, master: null as string | null, title: null as string | null, hasBaseline: true, pendingGroups: [] as UpgradeGroup[],
      modules: moduleNames(apps.data.value ?? [], data.value.app, data.value.items), groups: groupItems(filterItems(data.value.items, chips.value)),
    },
    ...data.value.masters.map((m) => ({
      key: `master:${m.id}`,
      master: m.id,
      // 主檔沒有新版、只列上次略過而這次要用到的項目（T56）：版號不變，標題不寫箭頭
      title: m.fromVersion === m.toVersion
        ? t('apps.upgrade.masterSkipped', { name: name(m.name), version: m.fromVersion })
        : t('apps.upgrade.master', { name: name(m.name), from: m.fromVersion, to: m.toVersion }),
      hasBaseline: m.hasBaseline,
      pendingGroups: m.groups,
      modules: moduleNames(apps.data.value ?? [], m.id, m.items),
      groups: groupItems(filterItems(masterItems(m.id), chips.value)),
    })),
  ];
});


const labelOf = (i: UpgradeItem) => {
  if (i.label) return name(i.label);
  const id = localItemId(i.id);
  return id.slice(id.indexOf(':') + 1);
};
const kindOf = (i: UpgradeItem) => t(`apps.upgrade.section.${i.section}`);
const groupTitle = (g: { key: string; module: string | null }, modules: Map<string, I18nText>) => {
  if (g.module === null) return t(`apps.upgrade.group.${g.key.slice(1)}`);
  const label = modules.get(g.module);
  return t('apps.upgrade.moduleGroup', { module: label ? name(label) : g.module });
};
const propName = (n: string) => {
  const k = n.startsWith('config.') ? `apps.upgrade.prop.${n.slice(7)}` : `apps.upgrade.prop.${n}`;
  return te(k) ? t(k) : n;
};
// 屬性值換成看得懂的文字（走查 W2）：群組 id 換名稱、簽核關卡與簽核人摘要
const propContext = computed(() => {
  const groups = new Map((adminGroups.data.value ?? []).map((g) => [g.id, name(g.nameI18n)]));
  return {
    groupName: (id: number) => groups.get(id),
    text: (n: I18nText) => name(n),
    mode: (m: string) => (te(`approval.mode.${m}`) ? t(`approval.mode.${m}`) : m),
    source: (s: string) => (te(`approval.designer.source.kind.${s}`) ? t(`approval.designer.source.kind.${s}`) : s),
    fallback: t('apps.upgrade.fallbackApprovers'),
  };
});
const propValue = (n: string, v: unknown) => formatProp(n, v, propContext.value);
const dependsLabel = (ids: string[]) => ids.map((id) => {
  const hit = allItems.value.find((i) => i.id === id);
  return hit ? labelOf(hit) : id;
}).join('、');
const { scopeName, notAppliedLine } = useNotApplied();
// 模組權限逐動作帶資料範圍：同一個群組的可讀與可編輯範圍可能不同（#598）
const effectLabel = (p: AttachedPermission) => {
  const effect = te(`apps.upgrade.effect.${p.effect}`) ? t(`apps.upgrade.effect.${p.effect}`) : p.effect;
  return p.scope ? t('apps.upgrade.effectScope', { effect, scope: scopeName(p.scope) }) : effect;
};
// dependsOnBlocked 的 detail 是不能套用的那幾項 id（以「、」分隔），換成名稱（審查 S7）；integrationUnbound 的 detail 是應用程式 id，換成名稱（T51）
const appName = (id: string) => {
  const hit = apps.data.value?.find((a) => a.key === id);
  return hit ? name(hit.name) : id;
};
const reasonLabel = (i: UpgradeItem) => {
  if (!i.reason) return '';
  const detail = i.reason === 'dependsOnBlocked' && i.detail ? dependsLabel(i.detail.split('、'))
    : i.reason === 'integrationUnbound' && i.detail ? appName(i.detail) : i.detail;
  return te(`apps.upgrade.reason.${i.reason}`) ? t(`apps.upgrade.reason.${i.reason}`, { n: i.affectedRecords ?? 0, detail: detail ?? '' }) : i.reason;
};

// 勾選：第一次載入用後端的預設勾選；改群組對應等重新預覽時保留手動選擇（仍在清單、仍可勾的才留，新出現的項目用預設，審查 S8）
const selected = ref<Set<string>>(new Set());
let shownItems: UpgradeItem[] | null = null;
watch(() => data.value?.token, (token) => {
  if (!token) return;
  selected.value = shownItems ? reconcileSelection(allItems.value, shownItems, selected.value) : defaultSelection(allItems.value);
  shownItems = allItems.value;
}, { immediate: true });
const canTick = (i: UpgradeItem) => !!data.value?.canApply && i.applicable;
function tick(i: UpgradeItem, on: boolean) {
  const r = toggleItem(allItems.value, selected.value, i.id, on);
  selected.value = r.selected;
  if (r.together.length) toast({ message: t(on ? 'apps.upgrade.together' : 'apps.upgrade.togetherOff', { items: dependsLabel(r.together) }) });
}

// 群組對應（§10.2 第 3 點）：只列後端給的代號（新代號、失效的、略過過而新物件用得到的），改了就帶 groupMap 重新預覽；
// 共用主檔的代號另放 masterGroupMap.<主檔 id>（§9.6.3）
const groupOptions = computed(() => groupChoiceOptions(adminGroups.data.value ?? [],
  { mapTo: t('apps.upgrade.mapTo'), colon: t('tasks.colon'), create: t('apps.upgrade.groupChoice.create'), skip: t('apps.upgrade.groupChoice.skip') }, name));
function choose(master: string | null, code: string, value: string) {
  const choice: UpgradeGroupChoice = parseChoice(value);
  if (master === null) body.value = { ...body.value, groupMap: { ...(body.value.groupMap ?? {}), [code]: choice } };
  else {
    const all = body.value.masterGroupMap ?? {};
    body.value = { ...body.value, masterGroupMap: { ...all, [master]: { ...(all[master] ?? {}), [code]: choice } } };
  }
}

// 新模組代號撞名（#95 S6）：撞名的新模組列給輸入框另取代號，格式對了才帶 moduleKeys 重新預覽
const keyDrafts = ref<Record<string, string>>({});
const conflictKey = (code: string) => data.value?.keyConflicts.find((c) => c.moduleCode === code)?.key;
/** 這一列要不要給代號輸入框：是撞名的新模組，或已經替它另取過代號（解除後仍能再改）。 */
const keyModule = (i: UpgradeItem) => {
  const code = i.id.startsWith('module:') ? i.id.slice(7) : null;
  return code && (conflictKey(code) !== undefined || body.value.moduleKeys?.[code] !== undefined) ? code : null;
};
const keyValue = (code: string) => keyDrafts.value[code] ?? body.value.moduleKeys?.[code] ?? conflictKey(code) ?? '';
const keyError = (code: string) => (MODULE_KEY_RE.test(keyValue(code)) ? '' : t('designer.keyInvalid'));
// 輸入框裡是不合格式的代號時，送出去的還是上一次的值，所以先不讓套用
const hasBadKey = computed(() => Object.keys(keyDrafts.value).some((code) => keyError(code)));
function commitKey(code: string) {
  const value = keyDrafts.value[code];
  if (value === undefined || !MODULE_KEY_RE.test(value) || value === (body.value.moduleKeys?.[code] ?? conflictKey(code))) return;
  body.value = { ...body.value, moduleKeys: { ...(body.value.moduleKeys ?? {}), [code]: value } };
}
const moduleTitle = (code: string) => {
  const hit = data.value?.items.find((i) => i.id === `module:${code}`);
  return hit ? labelOf(hit) : code;
};

const confirming = ref(false);
const done = ref<{ message: string; warnings: string[]; notApplied: MasterNotApplied[]; moves: UpgradeImpact[] } | null>(null);
const impactLabel = (m: UpgradeImpact) => (te(`apps.upgrade.impact.${m.code}`) ? t(`apps.upgrade.impact.${m.code}`, { n: m.count ?? 0, detail: m.detail ?? '' }) : m.code);
const leave = () => router.push('/system/apps');
// 套用中可以離開（回清單、換到另一個積木包），或權限被收回：之後這一頁的結果只用通知說，不能再動當時的路由、預覽與對話框；
// 通知綁定當次登入，登出或換帳號後不再顯示（#598）
const notifyKept = useSessionNotify();
const toast = useSessionToast();
const late = useLateNotify(() => [['apps'], ['apps', key], ['app-upgrade', key, body.value]]);
// 確認框分開列應用程式與各主檔的勾選數（走查 G3）
const confirmParts = computed(() => (data.value ? confirmSections(data.value, selected.value) : []).map((p) => ({
  ...p,
  title: p.masterId === null
    ? t('apps.upgrade.confirmApp', { name: name(data.value!.name) })
    : t('apps.upgrade.confirmMaster', { name: name(data.value!.masters.find((m) => m.id === p.masterId)!.name) }),
})));
// 應用程式版號沒變、只更新共用主檔時，頁首與成功訊息講主檔（走查 G1）
const mastersLine = computed(() => (data.value ? data.value.masters.map((m) => (m.fromVersion === m.toVersion
  ? t('apps.upgrade.masterName', { name: name(m.name) })
  : t('apps.upgrade.masterVersion', { name: name(m.name), from: m.fromVersion, to: m.toVersion }))).join(t('common.listSeparator')) : ''));
const headerTitle = computed(() => {
  if (!data.value) return t('apps.title');
  return mastersOnly(data.value) ? t('apps.upgrade.titleMastersOnly', { masters: mastersLine.value })
    : t('apps.upgrade.title', { name: name(data.value.name), from: data.value.fromVersion, to: data.value.toVersion });
});
// 套用回 400 的逐項原因（§8.3）：項目識別換成名稱；重新預覽後清掉
const applyErrors = ref<{ label: string; messages: string[] }[]>([]);
watch(() => data.value?.token, () => { applyErrors.value = []; });
async function apply() {
  if (!data.value || groupsDenied.value) return;
  applyErrors.value = [];
  const here = dialogs.mark();
  const notifyLate = late();
  const notifyLeft = (type: 'positive' | 'warning' | 'negative', message: string, lines: string[]) =>
    notifyLate({ type, message, caption: lines.join('\n') || undefined, classes: 'notify-lines', multiLine: lines.length > 0 });
  const title = name(data.value.name);
  const items = allItems.value;
  try {
    const picked = splitSelection(selected.value, data.value.masters.map((m) => m.id));
    // 先算好訊息：套用成功後要等清單重抓，這段時間預覽若也重抓（斷線重連、切回視窗），已是最新、回 409，data 會變成沒有
    const message = mastersOnly(data.value) ? t('apps.upgrade.appliedMasters', { masters: mastersLine.value }) : t('apps.upgrade.applied', { version: data.value.toVersion });
    const result = await applying.mutateAsync({ ...body.value, token: data.value.token, ...picked });
    if (!here()) {
      const lines = [
        ...result.warnings ?? [], ...(result.fieldMoves ?? []).map(impactLabel),
        ...(result.masterNotApplied ?? []).map((r) => `${t('apps.masterNotApplied.done')}${t('tasks.colon')}${t('apps.masterNotApplied.group', { name: name(r.groupName) })} ${notAppliedLine(r.item)}`),
      ];
      notifyLeft(lines.length ? 'warning' : 'positive', t('apps.upgrade.leftApplied', { name: title, message }), lines);
      return;
    }
    confirming.value = false;
    // 有共用主檔的權限沒套用、或有欄位搬到另一個整合（舊值沒搬，#575）：先停在結果畫面列出來，看完才離開
    if (result.masterNotApplied?.length || result.fieldMoves?.length) {
      done.value = { message, warnings: result.warnings ?? [], notApplied: result.masterNotApplied ?? [], moves: result.fieldMoves ?? [] };
      return;
    }
    notifyKept({ type: 'positive', message, caption: joinList(result.warnings ?? []) || undefined });
    await leave();
  } catch (e) {
    confirming.value = false;
    const err = e as ApiError;
    if (!here()) {
      const lines = applyErrorLines(err.errors ?? {}, items, labelOf).map((x) => `${x.label}${t('tasks.colon')}${joinList(x.messages)}`);
      notifyLeft('negative', t('apps.upgrade.leftFailed', { name: title }), lines.length ? lines : err.message ? [err.message] : []);
      return;
    }
    // 409 依代碼分辨（審查 M5）：token 不符才重新預覽；擋下的用附帶的預覽重畫；其他（例如設計器指令擋下）只顯示訊息、不自動重試
    if (err.status === 409 && err.code === 'upgradeStale') {
      toast({ type: 'warning', message: t('apps.upgrade.stale') });
      await preview.refetch();
    } else if (err.status === 409 && err.code === 'upgradeUnavailable') {
      // 另一個分頁已套用等：已沒有可套用的新版，重新預覽讓頁面收起舊清單、顯示原因
      toast({ type: 'warning', message: err.message || t('apps.upgrade.unavailable') });
      await preview.refetch();
    } else if (err.status === 409 && err.upgradePreview) {
      qc.setQueryData(['app-upgrade', key, body.value], err.upgradePreview);
      toast({ type: 'warning', message: t('apps.upgrade.blocked') });
    } else if (err.status === 400 && err.errors && Object.keys(err.errors).length) {
      applyErrors.value = applyErrorLines(err.errors, allItems.value, labelOf);
      toast({ type: 'negative', message: t('apps.upgrade.applyFailed') });
    } else notifyError(err, t('apps.upgrade.applyFailed'));
  }
}

const { downloading, nameFills, otherWarnings, download, closeExportWarnings } = useAppExport(() => key, { denied: () => forbidden.value, name: () => (data.value ? name(data.value.name) : key) });

const expanded = ref<Record<string, boolean>>({});
const viewing = ref<{ title: string; value: string } | null>(null);
const dialogs = useDialogScope({ denied: () => forbidden.value }, () => {
  confirming.value = false;
  viewing.value = null;
  done.value = null;
});
// 對應群組要讀得到群組名單；在這一頁的期間被拒過就不能改選、也不讓套用，重新進這一頁才恢復
const groupsLocked = useLockedWhenDenied(() => key, adminGroups);
const groupsDenied = computed(() => groupsLocked.value && !!data.value && [data.value, ...data.value.masters].some((x) => x.groups.length > 0));
useDialogScope({ denied: () => groupsDenied.value }, () => { confirming.value = false; });
// 完整內容的框裡可能有群組名稱
useDialogScope({ denied: () => adminGroups.forbidden.value }, () => { viewing.value = null; });
</script>

<template>
  <q-page padding class="upgrade-page">
    <ForbiddenNotice v-if="forbidden" />
    <template v-else>
      <div class="row items-center q-gutter-sm q-mb-md">
        <q-btn flat dense icon="arrow_back" :to="'/system/apps'" :aria-label="t('apps.upgrade.back')" data-testid="upgrade-back" />
        <div class="text-h6 col" data-testid="upgrade-title">
          {{ headerTitle }}
        </div>
        <q-btn v-if="data" outline no-caps icon="download" :label="t('apps.upgrade.download')" :loading="downloading"
          data-testid="upgrade-download" @click="download" />
      </div>

      <q-inner-loading :showing="preview.isLoading.value" />
      <q-banner v-if="error && !forbidden" rounded class="bg-info-soft q-mb-md" data-testid="upgrade-unavailable">
        {{ error.message || t('apps.upgrade.unavailable') }}
      </q-banner>

      <template v-if="data">
        <div class="text-caption text-muted q-mb-md" data-testid="upgrade-apply-hint">{{ t('apps.upgrade.applyHint') }}</div>
        <q-banner v-if="!data.hasBaseline" rounded class="bg-warning-soft q-mb-md" data-testid="upgrade-no-baseline">{{ t('apps.upgrade.noBaseline') }}</q-banner>
        <q-banner v-if="data.blockers.length || data.keyConflicts.length" rounded class="bg-negative-soft q-mb-md" data-testid="upgrade-blockers">
          <div class="text-weight-medium">{{ t('apps.upgrade.blocked') }}</div>
          <div v-for="(b, i) in data.blockers" :key="i">{{ t(`apps.upgrade.blocker.${b.code}`, { detail: b.detail ?? '' }) }}</div>
          <div v-for="c in data.keyConflicts" :key="`key-${c.moduleCode}`">
            {{ t('apps.keyConflict', { module: moduleTitle(c.moduleCode), key: c.key }) }}
          </div>
        </q-banner>
        <q-banner v-if="applyErrors.length" rounded class="bg-negative-soft q-mb-md" data-testid="upgrade-apply-errors">
          <div class="text-weight-medium">{{ t('apps.upgrade.applyFailed') }}</div>
          <div v-for="(line, k) in applyErrors" :key="k">{{ line.label }}{{ t('tasks.colon') }}{{ joinList(line.messages) }}</div>
        </q-banner>
        <div v-for="w in data.warnings" :key="w" class="text-caption text-muted q-mb-xs">{{ w }}</div>

        <MasterNotAppliedList :rows="data.masterNotApplied ?? []" />

        <div v-if="groupsDenied" class="text-negative q-mb-sm" data-testid="upgrade-groups-denied">{{ t('apps.detail.groupMap.groupsFailed') }}</div>
        <div v-if="data.groups.length" class="q-mb-md" data-testid="upgrade-groups">
          <div class="text-subtitle2">{{ t('apps.upgrade.groupsTitle') }}</div>
          <div class="text-caption text-muted q-mb-xs">{{ t('apps.upgrade.createOnlyUsed') }}</div>
          <div v-for="g in data.groups" :key="g.code" class="row items-center q-col-gutter-sm q-mb-xs upgrade-group" data-testid="upgrade-group">
            <div class="col-12 col-sm-5 text-body2">
              {{ name(g.name) }} <span class="text-muted">({{ g.code }})</span>{{ t('tasks.colon') }}{{ t(`apps.upgrade.groupReason.${g.reason}`) }}
            </div>
            <DeniedField v-if="groupsLocked" reopen class="col-12 col-sm-7" :aria-label="g.code" />
            <q-select v-else class="col-12 col-sm-7" dense outlined emit-value map-options :options="groupOptions" :model-value="choiceValue(g.choice)"
              :aria-label="g.code" data-testid="upgrade-group-choice" @update:model-value="(v: string) => choose(null, g.code, v)" />
          </div>
        </div>

        <div class="row q-gutter-xs q-mb-md" data-testid="upgrade-chips">
          <q-chip v-for="c in chipList" :key="c" clickable dense :outline="!chips.includes(c)" color="primary" :data-testid="`upgrade-chip-${c}`" @click="toggle(c)">
            {{ t(`apps.upgrade.category.${c}`) }} {{ chipCounts[c] }}
          </q-chip>
        </div>
        <div class="text-caption text-muted q-mb-sm">{{ t('apps.upgrade.customerAdded', { n: data.counts.customerAdded ?? 0 }) }}</div>

        <template v-for="s in sections" :key="s.key">
          <div v-if="s.title" class="text-subtitle1 q-mt-lg" data-testid="upgrade-master">{{ s.title }}</div>
          <q-banner v-if="!s.hasBaseline" rounded class="bg-warning-soft q-my-sm" data-testid="upgrade-master-no-baseline">{{ t('apps.upgrade.noBaseline') }}</q-banner>
          <div v-if="s.pendingGroups.length" class="q-my-sm" data-testid="upgrade-master-groups">
            <div class="text-subtitle2">{{ t('apps.upgrade.groupsTitle') }}</div>
            <div class="text-caption text-muted q-mb-xs">{{ t('apps.upgrade.createOnlyUsed') }}</div>
            <div v-for="g in s.pendingGroups" :key="g.code" class="row items-center q-col-gutter-sm q-mb-xs upgrade-group" data-testid="upgrade-group">
              <div class="col-12 col-sm-5 text-body2">
                {{ name(g.name) }} <span class="text-muted">({{ g.code }})</span>{{ t('tasks.colon') }}{{ t(`apps.upgrade.groupReason.${g.reason}`) }}
              </div>
              <DeniedField v-if="groupsLocked" reopen class="col-12 col-sm-7" :aria-label="`${name(g.name)} (${g.code})`" />
              <q-select v-else class="col-12 col-sm-7" dense outlined emit-value map-options :options="groupOptions" :model-value="choiceValue(g.choice)"
                :aria-label="`${name(g.name)} (${g.code})`" data-testid="upgrade-master-group-choice"
                @update:model-value="(v: string) => choose(s.master, g.code, v)" />
            </div>
          </div>
          <div v-if="!s.master && !data.items.length" class="text-muted q-my-sm" data-testid="upgrade-app-no-changes">{{ t('apps.upgrade.appNoChanges') }}</div>
          <div v-else-if="!s.groups.length" class="text-muted q-my-sm">{{ t('apps.upgrade.nothing') }}</div>
          <q-list v-for="g in s.groups" :key="g.key" bordered separator class="q-mb-md">
            <q-item-label header>{{ groupTitle(g, s.modules) }}</q-item-label>
            <q-item v-for="i in g.items" :key="i.id" class="column items-stretch upgrade-item" data-testid="upgrade-item">
              <div class="row items-start no-wrap upgrade-row">
                <q-checkbox :model-value="selected.has(i.id)" :disable="!canTick(i)" dense :aria-label="labelOf(i)"
                  data-testid="upgrade-tick" @update:model-value="(v: boolean) => tick(i, v)" />
                <div class="col upgrade-name">
                  <div class="row items-center q-gutter-xs">
                    <span class="text-weight-medium">{{ labelOf(i) }}</span>
                    <span class="text-caption text-muted">{{ kindOf(i) }}</span>
                    <q-badge outline color="primary" :data-testid="`upgrade-category-${i.category}`">{{ t(`apps.upgrade.category.${i.category}`) }}</q-badge>
                  </div>
                  <div v-if="i.reason" class="text-caption text-negative">{{ reasonLabel(i) }}</div>
                  <div v-for="(m, k) in i.impacts ?? []" :key="`impact-${k}`" class="text-caption text-muted" data-testid="upgrade-impact">
                    {{ impactLabel(m) }}
                  </div>
                  <div v-if="i.dependsOn.length" class="text-caption text-muted">{{ t('apps.upgrade.dependsOn', { items: dependsLabel(i.dependsOn) }) }}</div>
                  <div v-if="i.attachedPermissions.length" class="row q-gutter-xs q-mt-xs" data-testid="upgrade-attached">
                    <q-badge v-for="(p, k) in i.attachedPermissions" :key="k" :color="p.grants ? 'warning' : 'secondary'" :outline="!p.grants">
                      {{ p.groupName }}{{ t('tasks.colon') }}{{ effectLabel(p) }}<template v-if="p.grants">（{{ t('apps.upgrade.grants') }}）</template>
                    </q-badge>
                  </div>
                  <q-input v-if="keyModule(i)" class="upgrade-key q-mt-sm" dense outlined :model-value="keyValue(keyModule(i)!)"
                    :label="t('apps.upgrade.moduleKey')" :hint="t('designer.keyHint')" :error="!!keyError(keyModule(i)!)"
                    :error-message="keyError(keyModule(i)!)" data-testid="upgrade-module-key"
                    @update:model-value="(v) => (keyDrafts[keyModule(i)!] = String(v ?? ''))"
                    @blur="commitKey(keyModule(i)!)" @keyup.enter="commitKey(keyModule(i)!)" />
                </div>
                <q-btn v-if="i.properties.length" flat dense round :icon="expanded[i.id] ? 'expand_less' : 'expand_more'"
                  :aria-label="t('apps.upgrade.details')" data-testid="upgrade-expand" @click="expanded[i.id] = !expanded[i.id]" />
              </div>
              <div v-if="expanded[i.id]" class="upgrade-props q-mt-sm">
                <div class="upgrade-prop upgrade-prop--head">
                  <span>{{ t('apps.upgrade.property') }}</span><span>{{ t('apps.upgrade.base') }}</span>
                  <span>{{ t('apps.upgrade.new') }}</span><span>{{ t('apps.upgrade.current') }}</span>
                </div>
                <div v-for="(p, k) in i.properties" :key="k" class="upgrade-prop" data-testid="upgrade-prop">
                  <span class="text-weight-medium">{{ propName(p.name) }}<template v-if="p.locale"> · {{ p.locale }}</template></span>
                  <span v-for="col in (['base', 'new', 'current'] as const)" :key="col" :data-label="t(`apps.upgrade.${col}`) + t('tasks.colon')">
                    <template v-if="col === 'current' && p.result === 'newOnly'">—</template>
                    <template v-else-if="isLong(propValue(p.name, p[col]))">
                      {{ t('apps.upgrade.longValue') }}
                      <q-btn flat dense no-caps size="sm" :label="t('apps.upgrade.view')"
                        @click="viewing = { title: propName(p.name), value: propValue(p.name, p[col]) }" />
                    </template>
                    <template v-else>{{ propValue(p.name, p[col]) || '—' }}</template>
                  </span>
                </div>
              </div>
            </q-item>
          </q-list>
        </template>
      </template>

      <div v-if="data" class="upgrade-bar row items-center q-gutter-sm" data-testid="upgrade-bar">
        <span class="col" data-testid="upgrade-selected">{{ t('apps.upgrade.selected', { n: selected.size }) }}</span>
        <q-btn color="primary" unelevated no-caps :label="t('apps.upgrade.apply')" :disable="!data.canApply || selected.size === 0 || hasBadKey || groupsDenied"
          data-testid="upgrade-apply" @click="confirming = true" />
      </div>

      <q-dialog v-model="confirming">
        <q-card class="upgrade-dialog" data-testid="upgrade-confirm">
          <q-card-section class="text-subtitle1">{{ t('apps.upgrade.confirmTitle') }}</q-card-section>
          <q-card-section class="q-pt-none">
            <div v-for="p in confirmParts" :key="p.masterId ?? ''" class="q-mb-sm" data-testid="upgrade-confirm-part">
              <div class="text-weight-medium">{{ p.title }}</div>
              <div v-for="(n, c) in p.counts.byCategory" :key="c">{{ t(`apps.upgrade.category.${c}`) }}{{ t('tasks.colon') }}{{ n }}</div>
              <div v-if="p.counts.overwrite" class="text-negative" data-testid="upgrade-confirm-overwrite">
                {{ t('apps.upgrade.confirmOverwrite', { n: p.counts.overwrite }) }}
              </div>
              <div v-if="p.counts.mayOverwrite" class="text-negative" data-testid="upgrade-confirm-may-overwrite">
                {{ t('apps.upgrade.confirmMayOverwrite', { n: p.counts.mayOverwrite }) }}
              </div>
            </div>
            <div v-if="confirmParts.some((p) => p.masterId !== null)" class="text-warning q-mt-sm" data-testid="upgrade-confirm-shared">
              {{ t('apps.upgrade.confirmShared') }}
            </div>
            <div class="text-caption text-muted q-mt-sm">{{ t('apps.upgrade.applyHint') }}</div>
          </q-card-section>
          <q-card-actions align="right">
            <q-btn flat no-caps :label="t('apps.upgrade.close')" v-close-popup />
            <q-btn color="primary" unelevated no-caps :label="t('apps.upgrade.apply')" :disable="groupsDenied" :loading="applying.isPending.value"
              data-testid="upgrade-confirm-ok" @click="apply" />
          </q-card-actions>
        </q-card>
      </q-dialog>

      <ExportNameFillDialog :groups="nameFills" :others="otherWarnings" @close="closeExportWarnings" />

      <q-dialog :model-value="!!viewing" @update:model-value="viewing = null">
        <q-card class="upgrade-dialog">
          <q-card-section class="text-subtitle1">{{ viewing?.title }}</q-card-section>
          <q-card-section><pre class="upgrade-pre">{{ viewing?.value }}</pre></q-card-section>
          <q-card-actions align="right"><q-btn flat no-caps :label="t('apps.upgrade.close')" v-close-popup /></q-card-actions>
        </q-card>
      </q-dialog>
    </template>

    <!-- 不放進上面的條件裡：看結果時斷線又連上會重抓預覽、變成「已是最新」，結果要留著 -->
    <q-dialog :model-value="!!done" persistent @update:model-value="leave">
      <q-card class="upgrade-dialog" data-testid="upgrade-done">
        <q-card-section class="text-subtitle1" data-testid="upgrade-done-message">{{ done?.message }}</q-card-section>
        <q-card-section class="q-pt-none">
          <ul v-if="done?.warnings.length" class="upgrade-done-warnings text-body2" data-testid="upgrade-done-warnings"><li v-for="w in done.warnings" :key="w">{{ w }}</li></ul>
          <ul v-if="done?.moves.length" class="upgrade-done-warnings text-body2" data-testid="upgrade-done-moves"><li v-for="(m, k) in done.moves" :key="k">{{ impactLabel(m) }}</li></ul>
          <MasterNotAppliedList :rows="done?.notApplied ?? []" done />
        </q-card-section>
        <q-card-actions align="right">
          <q-btn color="primary" no-caps :label="t('apps.subst.done')" data-testid="upgrade-done-close" @click="leave" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </q-page>
</template>

<style scoped>
/* 列與列之間留白：全域把 q-item 的上下內距壓得很小，第二列以後會貼著分隔線（走查 W4） */
.upgrade-item { padding-top: 0.5rem; padding-bottom: 0.5rem; }
/* 底部固定列：已選數量與套用（§10.2 第 7 點）；頁面底部留白讓最後一項不被擋住 */
.upgrade-page { padding-bottom: 5rem; }
.upgrade-bar { position: sticky; bottom: 0; z-index: 2; background: var(--t-panel); border-top: 1px solid var(--t-border); padding: 0.5rem 0; }
.upgrade-row { gap: 0.5rem; }
.upgrade-name { min-width: 0; overflow-wrap: anywhere; }
.upgrade-key { max-width: 24rem; }
.upgrade-prop { display: grid; grid-template-columns: minmax(8rem, 1fr) repeat(3, minmax(0, 2fr)); gap: 0.5rem; padding: 0.25rem 0; }
.upgrade-prop > span { min-width: 0; overflow-wrap: anywhere; white-space: pre-line; }
.upgrade-prop--head { font-size: 0.75rem; opacity: 0.7; }
.upgrade-dialog { width: min(90vw, 48rem); }
.upgrade-done-warnings { margin: 0 0 0.75rem; padding-left: 1.25rem; overflow-wrap: anywhere; }
.upgrade-pre { white-space: pre-wrap; overflow-wrap: anywhere; margin: 0; }
/* 820 以下：原值／新版／目前三列堆疊（§10.3） */
@media (max-width: 1023px) {
  .upgrade-prop { grid-template-columns: 1fr; gap: 0.125rem; }
  .upgrade-prop--head { display: none; }
  .upgrade-prop > span[data-label]::before { content: attr(data-label); opacity: 0.7; }
}
</style>
