import { describe, expect, it } from 'vitest';
import sharedOperators from '../../../../shared/filter-operators.json';
import { operatorNeedsValue } from './condition';
import { isViewerOperator, listOnlyOperators } from './list-operators';
import { operatorsFor } from './rule-engine';

describe('list-only operators', () => {
  it('user fields get isMe and userActive from shared/list-filter-operators.json; other types get none', () => {
    expect(listOnlyOperators('user')).toEqual(['isMe', 'userActive']);
    expect(listOnlyOperators('text')).toEqual([]);
  });

  it('the rule engine table (shared/filter-operators.json) stays free of them', () => {
    expect(JSON.stringify(sharedOperators)).not.toMatch(/isMe|userActive/);
    expect(operatorsFor({ id: 1, key: 'f_1', type: 'user' })).not.toContain('isMe');
  });

  it('recognises viewer operators and their value kind', () => {
    expect(isViewerOperator('isMe')).toBe(true);
    expect(isViewerOperator('eq')).toBe(false);
    expect(operatorNeedsValue('isMe')).toBe('none');
    expect(operatorNeedsValue('userActive')).toBe('single');
  });
});
