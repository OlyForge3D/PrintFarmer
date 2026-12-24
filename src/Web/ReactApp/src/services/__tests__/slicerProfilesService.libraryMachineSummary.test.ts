import { describe, expect, it, vi } from 'vitest';

const get = vi.hoisted(() => vi.fn());

vi.mock('@/services/api', () => ({
  apiClient: { get },
}));

import { slicerProfilesService } from '@/services/slicerProfilesService';

describe('slicerProfilesService.getLibraryMachineSummary', () => {
  it('requests the machine-summary view so the full profile hierarchy is not transferred (issue #4334)', async () => {
    const summary = { byHierarchy: {} };
    get.mockResolvedValue({ data: summary });

    await expect(slicerProfilesService.getLibraryMachineSummary('all')).resolves.toBe(summary);

    expect(get).toHaveBeenCalledWith('/slicer/profiles/library-hierarchy?scope=all&view=machine-summary');
  });
});
