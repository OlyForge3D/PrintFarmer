import type { ReactNode } from 'react';
import { useState } from 'react';
import { createPortal } from 'react-dom';
import clsx from 'clsx';
import { RotateCw } from 'lucide-react';
import { Button } from '@/common/components/ui';
import {
  ArrowCollapseIcon,
  ArrowExpandIcon,
  CameraIcon,
  ExternalLinkIcon,
} from '@/common/components/icons/MdiIcons';
import {
  getCameraMediaTransformClassName,
  getFittedCameraMediaTransformClassName,
  useCameraViewPreferences,
} from '@/features/cameras/hooks/useCameraViewPreferences';
import { useMaximizableCameraFrame } from '@/features/cameras/hooks/useMaximizableCameraFrame';
import { usePrinterSnapshotPreview } from '@/features/cameras/hooks/usePrinterSnapshotPreview';
import { useCameraPreviewVisibility } from '@/features/cameras/hooks/useCameraPreviewVisibility';
import { useAuthenticatedMjpegStream } from '@/features/cameras/hooks/useAuthenticatedMjpegStream';
import { CameraModeControl } from '@/features/cameras/components/CameraModeControl';
import { getAuthenticatedCameraProxyRoute } from '@/common/auth/authenticatedCameraRoutes';
import {
  canUseMjpegStream,
  isUnsupportedCameraPreview,
  shouldPollPrinterSnapshot,
} from '@/features/cameras/utils/cameraPreview';
import type {
  CameraAccessMode,
  CameraSnapshotStrategy,
  CameraStreamFormat,
} from '@/types/api';

const ACTIVE_PREVIEW_REFRESH_MS = 4_000;
const IDLE_PREVIEW_REFRESH_MS = 12_000;
// Programmatically focusable (see useMaximizableCameraFrame.fallbackFocusRef), with an inset indicator because
// the preview clips overflow and would cut off the default outline.
const PLACEHOLDER_CLASS_NAME = 'absolute inset-0 flex flex-col items-center justify-center px-4 text-center text-pf-text-secondary focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-pf-accent';

interface PrinterCameraPreviewProps {
  printerId: string;
  printerName: string;
  cameraStreamUrl?: string | null;
  cameraSnapshotUrl?: string | null;
  cameraAccessMode?: CameraAccessMode;
  cameraStreamFormat?: CameraStreamFormat;
  cameraSnapshotStrategy?: CameraSnapshotStrategy;
  isPrinting?: boolean;
  className?: string;
  overlay?: ReactNode;
  /**
   * `compact` fills its slot (the 186 px card body) and overlays the toolbar on the
   * frame instead of stacking it below. Maximized presentation is identical.
   */
  density?: 'default' | 'compact';
}

export function PrinterCameraPreview({
  printerId,
  printerName,
  cameraStreamUrl,
  cameraSnapshotUrl,
  cameraAccessMode,
  cameraStreamFormat,
  cameraSnapshotStrategy,
  isPrinting = false,
  className,
  overlay,
  density = 'default',
}: PrinterCameraPreviewProps) {
  const previewContract = {
    accessMode: cameraAccessMode,
    streamFormat: cameraStreamFormat,
    snapshotStrategy: cameraSnapshotStrategy,
    streamUrl: cameraStreamUrl,
    snapshotUrl: cameraSnapshotUrl,
  };
  const pollSnapshotPreview = shouldPollPrinterSnapshot(previewContract);
  const unsupportedPreview = isUnsupportedCameraPreview(previewContract);
  const streamSupported = canUseMjpegStream(previewContract);
  const hasStream = !!cameraStreamUrl && streamSupported;
  const hasCameraSource = unsupportedPreview || hasStream || pollSnapshotPreview || !!cameraSnapshotUrl;
  const refreshIntervalMs = isPrinting ? ACTIVE_PREVIEW_REFRESH_MS : IDLE_PREVIEW_REFRESH_MS;
  const rawSnapshotKey = `${printerId}:${cameraSnapshotUrl ?? ''}`;
  const rawStreamKey = `${printerId}:${cameraStreamUrl ?? ''}`;
  const [failedRawSnapshotKey, setFailedRawSnapshotKey] = useState<string | null>(null);
  const [failedRawStreamKey, setFailedRawStreamKey] = useState<string | null>(null);
  const directSnapshotUrl = pollSnapshotPreview || failedRawSnapshotKey === rawSnapshotKey
    ? null
    : (cameraSnapshotUrl ?? null);
  const hasSnapshot = pollSnapshotPreview || !!directSnapshotUrl;
  const {
    cameraMode,
    setCameraMode,
    rotation,
    rotateClockwise,
    hasMedia,
  } = useCameraViewPreferences({
    preferenceKey: `printer:${printerId}`,
    defaultMode: hasStream ? 'stream' : 'snapshot',
    hasStream,
    hasSnapshot,
  });
  const candidateExternalUrl = hasStream
    ? cameraStreamUrl
    : pollSnapshotPreview
      ? null
      : cameraSnapshotUrl ?? null;
  const externalUrl = candidateExternalUrl && !getAuthenticatedCameraProxyRoute(candidateExternalUrl)
    ? candidateExternalUrl
    : null;
  const {
    isMaximized,
    frameHost,
    slotRef,
    overlayRef,
    toggleRef,
    fallbackFocusRef,
    slotMinHeight,
    toggleMaximized,
  } = useMaximizableCameraFrame(hasMedia);
  const mediaClassName = isMaximized
    ? getFittedCameraMediaTransformClassName(rotation)
    : getCameraMediaTransformClassName(rotation);
  const isCompact = density === 'compact';
  const showLiveStream = cameraMode === 'stream' && hasStream;
  const visibility = useCameraPreviewVisibility();
  const { previewContainerRef, isPreviewVisible } = visibility;
  // Pass the stream only while it is selected, so leaving stream mode clears a remembered stream failure.
  const { streamSrc, streamUnsupported, streamFailed } = useAuthenticatedMjpegStream(
    showLiveStream ? cameraStreamUrl : null,
    showLiveStream && failedRawStreamKey !== rawStreamKey && isPreviewVisible,
  );
  const safeStreamRoute = getAuthenticatedCameraProxyRoute(cameraStreamUrl);
  const liveStreamSrc = safeStreamRoute ? streamSrc : cameraStreamUrl;
  const streamHasFailed = streamUnsupported || streamFailed || failedRawStreamKey === rawStreamKey;
  const shouldRenderLiveStream = showLiveStream && !!liveStreamSrc && !streamHasFailed;
  const { snapshotSrc, snapshotFailed } = usePrinterSnapshotPreview(
    printerId,
    pollSnapshotPreview,
    refreshIntervalMs,
    directSnapshotUrl,
    !!directSnapshotUrl,
    getAuthenticatedCameraProxyRoute(cameraSnapshotUrl),
    { active: !shouldRenderLiveStream, visibility },
  );
  const previewSrc = snapshotSrc ?? directSnapshotUrl;
  const streamIssue = showLiveStream
    ? streamUnsupported
      ? 'unsupported'
      : streamFailed || failedRawStreamKey === rawStreamKey
        ? 'failed'
        : undefined
    : undefined;
  // CameraContractClassifier emits UnsupportedStream only when no snapshot exists; keep the snapshot branch defensive.
  const previewFailed = snapshotFailed || (showLiveStream ? streamHasFailed : !hasSnapshot);
  const awaitingFrame = hasCameraSource && !unsupportedPreview && !previewFailed;
  const placeholderTitle = unsupportedPreview
    ? 'No live preview available'
    : !hasCameraSource
    ? 'No linked camera configured'
    : !awaitingFrame
    ? (showLiveStream ? 'Live stream unavailable' : 'Camera preview unavailable')
    : isPreviewVisible
    ? 'Connecting to camera'
    : 'Camera preview paused';

  const frame = (
    <div
      className={
        isMaximized
          ? 'flex min-h-0 flex-1 flex-col'
          : isCompact
            ? 'relative h-full overflow-hidden rounded-md bg-pf-bg-0'
            : 'relative overflow-hidden rounded-lg border border-pf-border bg-pf-bg-2/40'
      }
    >
      <div
        ref={previewContainerRef}
        className={clsx(
          'relative w-full overflow-hidden',
          isMaximized
            ? 'min-h-0 flex-1 bg-black [container-type:size]'
            : isCompact
              ? 'h-full bg-pf-bg-0'
              : 'aspect-video bg-pf-bg-0'
        )}
      >
        {shouldRenderLiveStream ? (
          <img
            src={liveStreamSrc}
            alt={`${printerName} live camera feed`}
            className={`object-contain bg-black ${mediaClassName}`}
            loading="eager"
            onError={() => setFailedRawStreamKey(rawStreamKey)}
          />
        ) : previewSrc ? (
          <img
            src={previewSrc}
            alt={`${printerName} camera preview`}
            className={`object-contain bg-black ${mediaClassName}`}
            loading="lazy"
            onError={() => {
              if (snapshotSrc) {
                return;
              }

              setFailedRawSnapshotKey(rawSnapshotKey);
            }}
          />
        ) : unsupportedPreview ? (
          <div ref={fallbackFocusRef} tabIndex={-1} role="status" aria-live="polite" className={PLACEHOLDER_CLASS_NAME}>
            <CameraIcon className="mb-2 h-8 w-8 opacity-45" />
            <p className="text-sm font-medium">{placeholderTitle}</p>
            <p className="sr-only">
              This camera does not provide an embeddable MJPEG live stream.
            </p>
          </div>
        ) : (
          <div ref={fallbackFocusRef} tabIndex={-1} role="status" aria-live="polite" className={PLACEHOLDER_CLASS_NAME}>
            <CameraIcon className="mb-2 h-8 w-8 opacity-45" />
            <p className="text-sm font-medium">{placeholderTitle}</p>
            {hasCameraSource && !awaitingFrame && (
              <p className="sr-only">
                {streamUnsupported
                  ? hasSnapshot
                    ? 'This stream format is not supported in preview; showing snapshots when available.'
                    : 'This stream format is not supported in preview; no snapshot is configured.'
                  : streamFailed || failedRawStreamKey === rawStreamKey
                  ? hasSnapshot
                    ? 'Live stream unavailable; reconnecting or showing snapshots when available.'
                    : 'Live stream unavailable; no snapshot is configured.'
                  : snapshotFailed
                  ? 'Snapshot polling is temporarily unavailable; the preview will retry automatically.'
                  : 'Use live mode for the embedded stream or open the feed in a new tab.'}
              </p>
            )}
          </div>
        )}

        {overlay && (
          <div className="absolute left-3 top-3 z-10 max-w-[calc(100%-6rem)]">
            {overlay}
          </div>
        )}
      </div>

      {hasCameraSource && (
        <div
          className={clsx(
            'flex items-center gap-2 overflow-x-auto border-t border-pf-border bg-pf-bg-1/90 px-3 py-2',
            isMaximized ? 'shrink-0 justify-between' : 'justify-end',
            isCompact && !isMaximized && 'absolute inset-x-0 bottom-0 z-10 border-t-0 bg-pf-bg-1/80 px-2 py-1 backdrop-blur-sm'
          )}
        >
          {isMaximized && (
            <span
              title={printerName}
              className="min-w-0 line-clamp-2 wrap-break-word text-sm font-medium text-pf-text-primary"
            >
              {printerName}
            </span>
          )}
          <div className="flex shrink-0 items-center gap-2">
            {hasMedia && (
              <Button
                type="button"
                variant="ghost"
                size="sm"
                onClick={rotateClockwise}
                className="h-8 w-8 rounded-full p-0"
                title="Rotate camera clockwise"
                aria-label="Rotate camera clockwise"
                iconCenter={<RotateCw className="h-3.5 w-3.5" />}
              />
            )}

            <CameraModeControl
              cameraName={printerName}
              cameraMode={cameraMode}
              hasStream={hasStream}
              hasSnapshot={hasSnapshot}
              streamUnavailable={!!cameraStreamUrl && !hasStream}
              streamIssue={streamIssue}
              onModeChange={setCameraMode}
            />

            {externalUrl && (
              <a
                href={externalUrl}
                target="_blank"
                rel="noopener noreferrer"
                className="inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-full border border-pf-border bg-pf-bg-2 text-pf-text-primary transition hover:border-pf-border-strong hover:bg-pf-bg-1"
                title="Open camera feed in a new tab"
                aria-label={`Open ${printerName} camera feed in a new tab`}
              >
                <ExternalLinkIcon className="h-3.5 w-3.5" />
              </a>
            )}

            {hasMedia && (
              <Button
                ref={toggleRef}
                type="button"
                variant="ghost"
                size="sm"
                onClick={toggleMaximized}
                className="h-8 w-8 rounded-full p-0 pointer-coarse:h-11 pointer-coarse:w-11"
                title={isMaximized ? 'Restore camera' : 'Maximize camera'}
                aria-label={isMaximized ? 'Restore camera' : 'Maximize camera'}
                iconCenter={isMaximized ? <ArrowCollapseIcon className="h-4 w-4" /> : <ArrowExpandIcon className="h-4 w-4" />}
              />
            )}
          </div>
        </div>
      )}
    </div>
  );

  return (
    <>
      <div
        ref={slotRef}
        className={className}
        style={slotMinHeight ? { minHeight: slotMinHeight } : undefined}
      />
      {createPortal(frame, frameHost)}
      {isMaximized && createPortal(
        // data-printer-id keeps the virtualized printer grid from unmounting this card while
        // focus is inside the overlay, which is portaled outside the card's DOM subtree.
        <div
          ref={overlayRef}
          role="dialog"
          aria-modal="true"
          aria-label={`${printerName} camera`}
          data-pf-camera-overlay
          data-printer-id={printerId}
          tabIndex={-1}
          className="fixed inset-0 z-50 flex flex-col bg-pf-bg-0 focus:outline-hidden"
        />,
        document.body
      )}
    </>
  );
}
