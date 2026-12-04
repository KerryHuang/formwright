import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it } from 'vitest';
import RecordCard from './RecordCard.vue';

const mountCard = () => mount(RecordCard, {
  props: {
    title: '單1', codeTitle: true, status: { label: '草稿' },
    columns: [{ name: 'note', label: '備註', value: '初訪' }, { name: 'site', label: '網址', value: 'https://example.com' }],
    urlColumns: new Set(['site']),
    testid: 'card', headerTestid: 'card-header', titleTestid: 'card-title', statusTestid: 'card-status', fieldsTestid: 'card-fields',
  },
  global: { plugins: [[quasar.Quasar, { components: quasar }]] },
});

describe('RecordCard', () => {
  it('畫出標題、狀態、欄名與值，testid 由呼叫端指定', () => {
    const card = mountCard().get('[data-testid="card"]');
    expect(card.attributes()).toMatchObject({ role: 'link', tabindex: '0', 'aria-label': '單1' });
    const header = card.get('[data-testid="card-header"]');
    expect(header.get('[data-testid="card-title"]').text()).toBe('單1');
    expect(header.get('[data-testid="card-title"]').classes()).toContain('code');
    expect(header.get('[data-testid="card-status"]').text()).toBe('草稿');
    const fields = card.get('[data-testid="card-fields"]');
    expect(fields.text()).toContain('備註');
    expect(fields.text()).toContain('初訪');
    expect(fields.get('a').attributes('href')).toBe('https://example.com');
  });

  it.each([['click', {}], ['keydown', { key: 'Enter' }], ['keydown', { key: ' ' }]])('%s %o 送出 open', async (event, options) => {
    const w = mountCard();
    await w.get('[data-testid="card"]').trigger(event, options);
    expect(w.emitted('open')).toHaveLength(1);
  });
});
