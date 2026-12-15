import { describe, it, expect } from 'vitest';
import { CameraType } from '@/types/api';
import {
  validateManualCameraDraft,
  type ManualCameraDraft,
} from '@/features/printers/utils/manualCameraDraft';

const draft = (overrides: Partial<ManualCameraDraft>): ManualCameraDraft => ({
  key: 'draft-1',
  name: 'Bench camera',
  streamUrl: '',
  snapshotUrl: '',
  cameraType: CameraType.General,
  ...overrides,
});

describe('validateManualCameraDraft', () => {
  it.each(['http://camera.example/stream', 'https://camera.example/stream', 'rtsp://camera.example:554/live'])(
    'accepts %s as a stream URL',
    (streamUrl) => {
      expect(validateManualCameraDraft(draft({ streamUrl }))).toEqual({});
    },
  );

  it.each(['ftp://camera.example/stream', 'file:///camera', 'camera.example/stream'])(
    'rejects %s as a stream URL',
    (streamUrl) => {
      expect(validateManualCameraDraft(draft({ streamUrl })).streamUrl).toBe(
        'Enter a valid http://, https:// or rtsp:// stream URL.',
      );
    },
  );

  it('keeps the snapshot URL HTTP(S) only', () => {
    expect(validateManualCameraDraft(draft({ snapshotUrl: 'rtsp://camera.example/live' })).snapshotUrl).toBe(
      'Enter a valid http:// or https:// snapshot URL.',
    );
    expect(validateManualCameraDraft(draft({ snapshotUrl: 'https://camera.example/snapshot.jpg' }))).toEqual({});
  });
});
