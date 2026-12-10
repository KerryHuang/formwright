import type { DynamicRecord, SchemaField } from 'src/domain/dynamic/types';

/** Text (and link, for module targets) of a reference value; null when the record has no value for the field. */
export function referenceView(
  record: DynamicRecord, field: SchemaField, t: (key: string, params?: Record<string, unknown>) => string,
): { text: string; to?: string } | null {
  const info = record.references?.[field.key];
  if (!info) return null;
  if (info.state === 'missing') return { text: t('dynamic.reference.missing') };
  if (info.state === 'restricted') return { text: t('dynamic.reference.restricted') };
  const title = info.title ?? info.key;
  const text = info.inactive ? t('dynamic.reference.inactive', { name: title }) : title;
  // A lineTrace points at a detail row, which has no page of its own.
  return field.reference?.kind === 'module' && field.config.relation !== 'lineTrace'
    ? { text, to: `/dynamic/${field.reference.key}/${info.key}` } : { text };
}
