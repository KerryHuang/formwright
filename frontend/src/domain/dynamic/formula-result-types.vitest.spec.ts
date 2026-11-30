import { describe, expect, it } from 'vitest';
import shared from '../../../../shared/formula-result-types.json';
import { FORMULA_RESULT_TYPES } from './types';

describe('formula result types', () => {
  it('match the shared list (backend tests read the same file)', () => {
    expect([...FORMULA_RESULT_TYPES]).toEqual(shared);
  });
});
