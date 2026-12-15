import { useEffect, useState } from 'react';
import { apiClient } from '@/services/api';

interface ThumbnailState {
  url: string | null;
  src: string | null;
  failed: boolean;
}

/**
 * Loads the active job thumbnail with the user's bearer token. A plain `<img src>`
 * cannot authenticate, so the image is rendered from an object URL that is revoked
 * whenever the job (and therefore the versioned URL) changes or the card unmounts.
 */
export function useCurrentJobThumbnail(currentJobThumbnailUrl: string | null | undefined, enabled = true) {
  const url = enabled && currentJobThumbnailUrl ? currentJobThumbnailUrl : null;
  const [state, setState] = useState<ThumbnailState>({ url: null, src: null, failed: false });

  useEffect(() => {
    if (!url) return undefined;

    const controller = new AbortController();
    let objectUrl: string | null = null;
    apiClient.getPrinterCurrentJobThumbnail(url, controller.signal)
      .then((blob) => {
        if (controller.signal.aborted) return;
        objectUrl = URL.createObjectURL(blob);
        setState({ url, src: objectUrl, failed: false });
      })
      .catch(() => {
        if (!controller.signal.aborted) setState({ url, src: null, failed: true });
      });

    return () => {
      controller.abort();
      if (objectUrl) URL.revokeObjectURL(objectUrl);
    };
  }, [url]);

  const current = state.url === url ? state : null;
  return {
    thumbnailSrc: current?.src ?? null,
    thumbnailFailed: current?.failed ?? false,
    isLoading: !!url && !current,
  };
}
