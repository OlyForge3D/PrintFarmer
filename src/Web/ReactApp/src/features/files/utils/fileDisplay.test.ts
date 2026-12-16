import { describe, expect, it } from 'vitest';
import { describeReasonCode } from '@/features/files/utils/fileDisplay';

describe('describeReasonCode', () => {
  it.each([null, undefined, '', '  ', 'None', ' none '])('hides the empty or sentinel reason %s', reason => {
    expect(describeReasonCode(reason)).toBeNull();
  });

  it('keeps actionable reason codes readable', () => {
    expect(describeReasonCode(' waiting_for_confirmed_idle ')).toBe('waiting for confirmed idle');
  });
});
