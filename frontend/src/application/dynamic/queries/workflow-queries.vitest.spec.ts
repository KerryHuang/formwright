import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import { defineComponent, ref } from 'vue';
import { mockHttp } from 'src/test-utils/mock-http';
import { useWorkflowQuery } from './workflow-queries';

describe('useWorkflowQuery', () => {
  it('asks for nothing while the module key is empty, then loads once a module is picked', async () => {
    const calls = mockHttp(() => ({ statusFieldId: 1, states: [] }));
    const key = ref('');
    mount(defineComponent({ setup() { useWorkflowQuery(key); return () => null; } }),
      { global: { plugins: [[VueQueryPlugin, { queryClient: new QueryClient() }]] } });
    await flushPromises();
    expect(calls).toEqual([]);

    key.value = 'quote';
    await flushPromises();
    expect(calls).toHaveLength(1);
    expect(calls[0]).toMatchObject({ method: 'get', url: '/modules/quote/workflow' });
  });
});
