import { mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import UrlValue from './UrlValue.vue';

describe('UrlValue', () => {
  it.each(['http://example.com', 'https://example.com/a?b=1', 'HTTPS://EXAMPLE.COM'])('%s 是另開分頁的連結', (value) => {
    const a = mount(UrlValue, { props: { value } }).get('a');
    expect(a.attributes()).toMatchObject({ href: value, target: '_blank', rel: 'noopener noreferrer' });
    expect(a.text()).toBe(value);
  });

  it.each([
    'javascript:alert(1)', 'JavaScript://example.com/%0aalert(1)', ' javascript:alert(1)', 'data:text/html,x',
    'www.example.com', '//example.com', 'ftp://example.com', 'x https://example.com',
  ])('%s 只顯示文字', (value) => {
    const w = mount(UrlValue, { props: { value } });
    expect(w.find('a').exists()).toBe(false);
    expect(w.text()).toBe(value.trim());
  });

  it.each([null, undefined, ''])('空值（%s）不出連結也不出文字', (value) => {
    const w = mount(UrlValue, { props: { value } });
    expect(w.find('a').exists()).toBe(false);
    expect(w.text()).toBe('');
  });

  it('點連結不會冒泡到外層（整列可點時不同時開記錄）', async () => {
    const outer = vi.fn();
    const w = mount({ render: () => h('div', { onClick: outer }, [h(UrlValue, { value: 'https://example.com' })]) });
    await w.get('a').trigger('click');
    expect(outer).not.toHaveBeenCalled();
  });
});
