import { afterEach, describe, expect, it } from 'vitest';
import { AI_CONNECT_PATH, loginRedirectOf, takeAiConnectFragment } from './ai-connect-ticket';

const KEY = 'fw.aiConnect.hash';

describe('ai-connect-ticket', () => {
  afterEach(() => sessionStorage.clear());

  it('other pages keep their full path as the login redirect and stash nothing', () => {
    expect(loginRedirectOf({ path: '/dynamic/order', fullPath: '/dynamic/order?q=1#x', hash: '#x' })).toBe('/dynamic/order?q=1#x');
    expect(sessionStorage.getItem(KEY)).toBeNull();
  });

  it('the consent page stashes the hash and returns only the path', () => {
    expect(loginRedirectOf({ path: AI_CONNECT_PATH, fullPath: `${AI_CONNECT_PATH}#t=abc`, hash: '#t=abc' })).toBe(AI_CONNECT_PATH);
    expect(sessionStorage.getItem(KEY)).toBe('#t=abc');
  });

  it('reads the ticket from the URL hash and clears any stash', () => {
    sessionStorage.setItem(KEY, '#t=old');
    expect(takeAiConnectFragment('#t=new')).toEqual({ ticket: 'new', error: null, host: null });
    expect(sessionStorage.getItem(KEY)).toBeNull();
  });

  it('falls back to the stash once (after login), then it is gone', () => {
    sessionStorage.setItem(KEY, '#t=stashed');
    expect(takeAiConnectFragment('').ticket).toBe('stashed');
    expect(takeAiConnectFragment('').ticket).toBeNull();
  });

  it('parses an authorize-endpoint error with its host', () => {
    expect(takeAiConnectFragment('#error=clientNotAllowed&host=chat.example')).toEqual({ ticket: null, error: 'clientNotAllowed', host: 'chat.example' });
  });

  it('empty values count as missing', () => {
    expect(takeAiConnectFragment('#t=&error=')).toEqual({ ticket: null, error: null, host: null });
  });
});
