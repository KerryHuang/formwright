import { win32 } from 'node:path';
import { describe, expect, it } from 'vitest';
import { toPosixPath } from './posix-path';

describe('toPosixPath', () => {
  it.each([
    [win32.relative('C:\\repo\\src', 'C:\\repo\\src\\router\\routes.ts'), 'router/routes.ts'],
    [win32.join('layouts', 'MainLayout.vue'), 'layouts/MainLayout.vue'],
    ['router/routes.ts', 'router/routes.ts'],
  ])('%s → %s', (input, expected) => {
    expect(toPosixPath(input)).toBe(expected);
  });
});
