import { describe, expect, it } from 'vitest';
import {
  getCameraMediaTransformClassName,
  getFittedCameraMediaTransformClassName,
} from '@/features/cameras/hooks/useCameraViewPreferences';

const tokens = (className: string) => className.split(' ');

describe('getFittedCameraMediaTransformClassName', () => {
  it.each([90, 270])(
    'measures a %i degree turn in container units instead of the fixed 16:9 scale',
    (rotation) => {
      const fitted = tokens(getFittedCameraMediaTransformClassName(rotation));

      expect(fitted).toEqual(expect.arrayContaining(['h-[100cqw]', 'w-[100cqh]']));
      expect(fitted.some((token) => token.startsWith('scale-'))).toBe(false);
      expect(tokens(getCameraMediaTransformClassName(rotation))).toContain('scale-[0.5625]');
    }
  );

  it.each([0, 180])('keeps a %i degree frame at the container size', (rotation) => {
    const fitted = tokens(getFittedCameraMediaTransformClassName(rotation));

    expect(fitted).toEqual(expect.arrayContaining(['h-full', 'w-full']));
    expect(fitted).not.toContain('h-[100cqw]');
  });

  it('normalizes negative and multi-turn rotations like the card variant', () => {
    expect(getFittedCameraMediaTransformClassName(-90)).toBe(getFittedCameraMediaTransformClassName(270));
    expect(getFittedCameraMediaTransformClassName(450)).toBe(getFittedCameraMediaTransformClassName(90));
  });
});
