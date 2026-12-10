import { describe, expect, it } from 'vitest';
import { effectiveKind, isOffDay, mondayIndex, monthCells, type CalendarDay, type WorkSchedule } from './work-calendar-types';

const schedule = { weekPattern: ['work', 'work', 'work', 'work', 'work', 'rest', 'off'] } as WorkSchedule;

describe('work calendar helpers', () => {
  it('mondayIndex: Monday 0 … Sunday 6', () => {
    expect(mondayIndex('2026-01-05')).toBe(0);
    expect(mondayIndex('2026-01-03')).toBe(5);
    expect(mondayIndex('2026-01-04')).toBe(6);
    expect(mondayIndex('1969-12-31')).toBe(2);
  });

  it('monthCells covers whole weeks from the week start', () => {
    const mon = monthCells('2026-02-01', 'monday');
    expect(mon[0]).toBe('2026-01-26');
    expect(mon[mon.length - 1]).toBe('2026-03-01');
    expect(mon.length).toBe(35);
    const sun = monthCells('2026-02-01', 'sunday');
    expect(sun[0]).toBe('2026-02-01');
    expect(sun.length).toBe(28);
  });

  it('effectiveKind: exception first, then the default shift pattern', () => {
    const ex = new Map<string, CalendarDay>([['2026-02-07', { date: '2026-02-07', kind: 'workday', name: {} }]]);
    expect(effectiveKind('2026-02-07', ex, schedule)).toBe('workday');
    expect(effectiveKind('2026-02-08', ex, schedule)).toBe('off');
    expect(effectiveKind('2026-02-09', ex, undefined)).toBe('work');
    expect(isOffDay('holiday')).toBe(true);
    expect(isOffDay('workday')).toBe(false);
    expect(isOffDay('rest')).toBe(true);
  });
});
