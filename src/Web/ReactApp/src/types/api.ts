export type PrinterFileAvailability = 'Available' | 'Missing' | 'Deleted';
export type PrinterFileVerification = 'UnverifiedSnapshot' | 'ProviderVersion' | 'ProviderDigest';
export type PrinterFileAction = 'Copy' | 'Queue' | 'Delete';
export type PrinterFileOperationState =
  | 'Pending' | 'Copying' | 'Validating' | 'LocalReady' | 'AwaitingSourceConfirmation'
  | 'Enqueueing' | 'Queued' | 'AwaitingDeleteConfirmation' | 'SendingDelete'
  | 'ReconcilingDelete' | 'Deleted' | 'Blocked' | 'Failed' | 'Cancelled';

// Printer-file DTOs: the API omits null properties (WhenWritingNull), so nullable
// fields may be absent on the wire. Guard them with `== null`, never `=== null`.
export interface PrinterFileOperation {
  id: string;
  revision: number;
  action: PrinterFileAction;
  state: PrinterFileOperationState;
  locationId: string;
  gcodeFileId?: string | null;
  contentSha256?: string | null;
  sizeBytes?: number | null;
  verification: PrinterFileVerification;
  reasonCode?: string | null;
  cancellationRequested: boolean;
  destinationPrinterId?: string | null;
  payloadSha256: string;
  jobIds: string[];
}

export interface PrinterFileQueueOptions {
  copies: number;
  priority?: PrintJobPriority;
  deadlineAtUtc?: string;
  projectId?: string;
  projectFileId?: string;
  plateIndex?: number;
  plateName?: string;
}

export interface PrinterFileSnapshotConfirmation {
  gcodeFileId: string;
  contentSha256: string;
  sizeBytes: number;
  payloadSha256: string;
  accept: boolean;
}

export interface PrinterFileDeleteOperation {
  id: string;
  revision: number;
  state: 'AwaitingDeleteConfirmation' | 'SendingDelete' | 'ReconcilingDelete' | 'Deleted' | 'Blocked';
  locationId: string;
  sourcePrinterId: string;
  storageRoot: string;
  relativePath: string;
  observationRevision: number;
  configurationGeneration: number;
  guarantee: 'Unsupported' | 'CurrentExactPath' | 'NativeConditional';
  confirmationBinding: string;
  currentPathRaceAccepted: boolean;
  deleteSentAtUtc?: string | null;
  outcome: 'AwaitingConfirmation' | 'Acknowledged' | 'OutcomeUnknown' | 'ObservedAbsent' | 'Blocked';
  reasonCode?: string | null;
}

export interface PrinterFileDeleteConfirmation {
  confirmationBinding: string;
  acceptIrreversibleDelete: boolean;
  acceptCurrentPathRace: boolean;
}

export type PrinterFileScanOutcome =
  | 'NeverScanned' | 'Complete' | 'Partial' | 'Unavailable' | 'Unsupported'
  | 'Cancelled' | 'Deferred' | 'AuthenticationRequired';

export interface PrinterFileCatalogEntry {
  id: string;
  printerId: string;
  printerName: string;
  storageRoot: string;
  relativePath: string;
  displayName: string;
  sizeBytes?: number | null;
  modifiedValue?: string | null;
  metadata?: PrinterPrintMetadata | null;
  /** Successful native-detail fetch, including a response with no metadata. */
  detailsFetchedAtUtc?: string | null;
  observationRevision: number;
  configurationGeneration: number;
  availability: PrinterFileAvailability;
  lastSeenAtUtc: string;
  lastCompleteScanAtUtc?: string | null;
  isStale: boolean;
  localCopies: Array<{
    gcodeFileId: string;
    capturedAtUtc: string;
    verification: PrinterFileVerification;
  }>;
  /** Background metadata outcome; absent on servers without the enrichment pipeline. */
  metadataState?: PrinterFileEnrichmentState | null;
  /** Background thumbnail outcome, independent of the metadata outcome. */
  thumbnailState?: PrinterFileEnrichmentState | null;
  /** Stable reason code for the metadata outcome, such as `transfer_failed`. */
  metadataReason?: string | null;
  /** Stable reason code for the thumbnail outcome, such as `cache_full`. */
  thumbnailReason?: string | null;
  /** Opaque stored-image version; changes whenever the local thumbnail bytes change. */
  thumbnailVersion?: string | null;
  /** Versioned local-only thumbnail route; present only when a validated image exists. */
  thumbnailUrl?: string | null;
  /** True when a stored image exists but is due for refresh or no longer current. */
  thumbnailIsStale?: boolean;
}

export interface PrinterFileScanStatus {
  printerId: string;
  enabled: boolean;
  outcome: PrinterFileScanOutcome;
  reasonCode?: string | null;
  lastAttemptAtUtc?: string | null;
  lastCompleteScanAtUtc?: string | null;
  nextScanAtUtc: string | null;
  configurationGeneration: number;
  isStale: boolean;
  isScanning: boolean;
}

/** One authorized printer source listed alongside a catalog page. */
export interface PrinterFileCatalogSource {
  id: string;
  name: string;
  canManage: boolean;
  canCopy: boolean;
  canDelete: boolean;
  supportsCopy: boolean;
  /** Backend can capture a preview (thumbnail / print metadata) for this source. */
  supportsPreview?: boolean;
  /** The caller may read captured previews for this source. */
  canPreview?: boolean;
  /** Backend can stream the source bytes as a browser-only download. */
  supportsDownload?: boolean;
  /** The caller may download source bytes (server: supportsDownload && copy authority). */
  canDownload?: boolean;
}

export interface PrinterFileCatalogPage {
  items: PrinterFileCatalogEntry[];
  total: number;
  page: number;
  pageSize: number;
  printers: PrinterFileCatalogSource[];
  scans: PrinterFileScanStatus[];
  automaticDiscoveryEnabled: boolean;
  /** Shared deployment I/O budget; older servers omit this (clients use two workers). */
  maxConcurrentIo?: number;
}

export type PrinterFilePreviewState = 'Available' | 'Unavailable' | 'Unsupported' | 'Deferred';

/**
 * Background enrichment outcome for one on-printer file. `Pending`/`Deferred` mean the capture
 * has not run yet (not an error); `Absent`/`Unsupported`/`Failed` are settled outcomes.
 */
export type PrinterFileEnrichmentState =
  | 'Pending' | 'Ready' | 'Partial' | 'Absent' | 'Unsupported' | 'Deferred' | 'Failed';

/** One explicitly identified source tool slot. Null measurements mean unknown, never zero. */
export interface PrinterFilamentTool {
  /** Zero-based source tool slot; unique within one metadata record. */
  index: number;
  /** Native tool identifier, when the source supplied one. */
  sourceId?: string | null;
  material?: string | null;
  /** Literal `#RRGGBB` / `#RRGGBBAA` when known; never a guessed default. */
  color?: string | null;
  filamentUsedG?: number | null;
}

/** Optional native measurements; per-tool arrays retain provider order. Cost has no assumed currency. */
export interface PrinterPrintMetadata {
  bedTemperatureC?: number | null;
  bedTemperaturePerToolC?: number[] | null;
  nozzleTemperatureC?: number | null;
  nozzleTemperaturePerToolC?: number[] | null;
  brimWidthMm?: number | null;
  estimatedPrintTimeNormalMode?: string | null;
  estimatedPrintTimeSeconds?: number | null;
  fadedLayers?: number | null;
  filamentCost?: number | null;
  filamentCostPerTool?: number[] | null;
  filamentUsedCm3?: number | null;
  filamentUsedPerToolCm3?: number[] | null;
  filamentUsedG?: number | null;
  filamentUsedPerToolG?: number[] | null;
  filamentUsedMm?: number | null;
  filamentUsedPerToolMm?: number[] | null;
  filamentType?: string | null;
  filamentTypePerTool?: string[] | null;
  fillDensity?: string | null;
  initialExposureTimeSeconds?: number | null;
  layerHeightMm?: number | null;
  materialName?: string | null;
  exposureTimeSeconds?: number | null;
  maxExposureTimeSeconds?: number | null;
  maxInitialExposureTimeSeconds?: number | null;
  minExposureTimeSeconds?: number | null;
  minInitialExposureTimeSeconds?: number | null;
  nozzleDiameterMm?: number | null;
  nozzleDiameterPerToolMm?: number[] | null;
  normalPercentPresent?: boolean | null;
  normalLeftPresent?: boolean | null;
  quietPercentPresent?: boolean | null;
  quietLeftPresent?: boolean | null;
  layerInfoPresent?: boolean | null;
  maxLayerZMm?: number | null;
  printTimeSeconds?: number | null;
  printerModel?: string | null;
  supportMaterial?: string | null;
  ironing?: number | null;
  requiredResinMl?: number | null;
  profile?: string | null;
  /** Source-reported total layer count, never estimated from layer height. */
  layerCount?: number | null;
  /** Infill density as a percentage from 0 through 100. */
  infillPercentage?: number | null;
  infillPattern?: string | null;
  /** `false` is an explicit "disabled"; null means the source did not say. */
  supportEnabled?: boolean | null;
  supportType?: string | null;
  supportStyle?: string | null;
  slicerName?: string | null;
  slicerVersion?: string | null;
  /** Explicitly identified tools; ordered by `index`, never aligned by list position. */
  tools?: PrinterFilamentTool[] | null;
  /** True only when `filamentUsedG` was summed from a complete set of tool weights. */
  filamentUsedGIsDerived?: boolean | null;
}

/** GET /printer-files/locations/{id}/preview?observationRevision=n */
export interface PrinterFilePreview {
  locationId: string;
  observationRevision: number;
  state: PrinterFilePreviewState;
  reasonCode?: string | null;
  capturedAtUtc?: string | null;
  hasImage: boolean;
  /**
   * Server-relative, local-only route (`…/thumbnail?observationRevision=n&version=v`); a hint
   * only, since the client fetches thumbnail bytes through apiClient.
   */
  thumbnailUrl?: string | null;
  printTimeSeconds?: number | null;
  layerHeightMm?: number | null;
  sizeBytes?: number | null;
  metadata?: PrinterPrintMetadata | null;
  // Enrichment status fields: absent on servers without the background enrichment pipeline.
  metadataState?: PrinterFileEnrichmentState | null;
  thumbnailState?: PrinterFileEnrichmentState | null;
  metadataReason?: string | null;
  thumbnailReason?: string | null;
  extractorVersion?: number | null;
  nextAttemptAtUtc?: string | null;
  /** Opaque stored-image version; a change means the previous image no longer applies. */
  thumbnailVersion?: string | null;
  /** An older snapshot is being served while a background refresh is pending. */
  isStale?: boolean | null;
}

// PrintJobStatusDto for Moonraker print job status
export interface PrintJobStatusDto {
  state: string;
  progress?: number;
  jobName?: string;
  thumbnailUrl?: string;
  currentJobThumbnailUrl?: string;
  error?: string;
}

/**
 * Per-toolhead filament usage record for a print job.
 * Tracks which spool/filament was used by each toolhead during a print.
 */
export interface PrintJobToolheadUsage {
  id: string;
  printJobId: string;
  toolheadIndex: number;
  spoolmanSpoolId?: number;
  filamentUsageGrams?: number;
  filamentName?: string;
  filamentColor?: string;
  materialCostUsd?: number;
}

// Mirror existing shared models from Farm.Web.Shared

// ============== Printer Base Interfaces ==============
// These interfaces provide a consistent foundation for all printer DTOs.
// Use composition (extends) to build specific DTOs from these building blocks.

/**
 * Core printer identity - the minimum fields to identify a printer.
 * Every printer DTO that represents a specific printer should have these.
 */
export interface PrinterIdentity {
  /** Unique identifier for the printer */
  id: string;
  /** Display name for the printer */
  name: string;
  /** Backend type (Moonraker, PrusaLink, OctoPrint, SDCP, FlashForge) */
  backend: PrinterBackend;
}

/**
 * Authentication credentials for printer connections.
 * All printer DTOs that handle connection/authentication should extend or include these fields.
 */
export interface PrinterCredentials {
  /** API key for backends that use key-based auth (Moonraker, OctoPrint) */
  apiKey?: string;
  /** Username for HTTP Digest authentication (primarily for PrusaLink). Defaults to "maker" if not specified. */
  username?: string;
  /** Password for HTTP Digest authentication. Required for PrusaLink. */
  password?: string;
}

/**
 * Connection/network details for reaching a printer.
 * Used by DTOs that need to establish connections.
 */
export interface PrinterConnection {
  /** Client-side connection URL; omitted from serialized printer read DTOs. */
  backendUrl?: string;
  /** Frontend web interface URL (e.g., "http://192.168.1.100") */
  frontendUrl?: string;
  /** Alternative property name for serverUrl (some DTOs use this) */
  serverUrl?: string;
  /** Original URL before hostname resolution */
  originalServerUrl?: string;
  /** Resolved IP address */
  ipAddress?: string;
  /** Backend API port (e.g., 7125 for Moonraker) */
  backendPort?: number;
  /** Frontend web interface port */
  frontendPort?: number;
}

/**
 * Descriptive metadata about a printer.
 */
export interface PrinterMetadata {
  /** User notes/description */
  notes?: string;
  /** Whether Obico AI failure detection is enabled for this printer. */
  obicoEnabled?: boolean;
  /** Whether PrintGuard failure detection is enabled for this printer. */
  printGuardEnabled?: boolean;
  /** Whether this printer inherits dispatch settings from its model. */
  useModelDispatchDefaults?: boolean;
  /** True when at least one stored printer value differs from its linked catalog model and has not been kept. */
  hasCatalogUpdate?: boolean;
  /** Manufacturer ID (foreign key) */
  manufacturerId?: string;
  /** Manufacturer name (e.g., "Prusa", "Creality") */
  manufacturerName?: string;
  /** Model ID (foreign key) */
  modelId?: string;
  /** Model name (e.g., "MK4", "Ender 3") */
  modelName?: string;
  /** Calibrated Z-offset in mm. Negative values move the nozzle closer to the bed. */
  zOffsetMm?: number;
  /** ISO datetime of last Z-offset calibration. */
  lastZOffsetCalibrationAt?: string;
  /** Bed type ID (foreign key) */
  bedTypeId?: string;
  /** Bed type display name (e.g., "PEI Smooth", "Glass") */
  bedTypeName?: string;
  /** Hex color code for bed type badge (e.g., "#E67E22") */
  bedTypeColor?: string;
  /**
   * Presentation-only: render the filament box's external spool slot (QidiBox
   * Rack). Defaults to hidden when absent; never changes the slot's spool binding.
   */
  showExternalSpool?: boolean;
}

/**
 * Camera URL information for a printer.
 */
export enum CameraAccessMode {
  Unknown = 'Unknown',
  StreamAndSnapshot = 'StreamAndSnapshot',
  SnapshotOnly = 'SnapshotOnly',
  StreamOnly = 'StreamOnly',
  UnsupportedStream = 'UnsupportedStream',
}

export enum CameraStreamFormat {
  Unknown = 'Unknown',
  Mjpeg = 'Mjpeg',
  WebRtc = 'WebRtc',
  Rtsp = 'Rtsp',
  Unsupported = 'Unsupported',
}

export enum CameraSnapshotStrategy {
  None = 'None',
  DirectUrl = 'DirectUrl',
  SnapmakerU1MonitorJpeg = 'SnapmakerU1MonitorJpeg',
}

export interface PrinterCameraInfo {
  /** Live camera stream URL (MJPEG, etc.) */
  cameraStreamUrl?: string;
  /** Single frame snapshot URL */
  cameraSnapshotUrl?: string;
  cameraAccessMode?: CameraAccessMode;
  cameraStreamFormat?: CameraStreamFormat;
  cameraSnapshotStrategy?: CameraSnapshotStrategy;
}

/**
 * Live status information for a printer.
 */
export interface PrinterLiveStatus {
  /** Observed runtime percentages; null/initial absence means unknown, never 100. */
  speedFactorPercent?: number | null;
  flowFactorPercent?: number | null;
  /** Whether the printer is currently online/reachable */
  isOnline: boolean;
  /** Current printer state (e.g., "Idle", "Printing", "Paused") */
  state?: string;
  /** Current layer reported by a backend that exposes a real layer counter. */
  currentLayer?: number | null;
  /** Total layers reported by a backend that exposes a real layer counter. */
  totalLayers?: number | null;
  /** Part-fan output percentage reported by the backend, not tachometer RPM. */
  fanSpeedPercent?: number | null;
  /** Live transient G-code Z offset reported by the backend, in millimeters. */
  liveZOffsetMm?: number | null;
  /** Backend-neutral sensors and fans; always present on status payloads, empty when unsupported. */
  sensors?: PrinterSensor[];
}

/** Classification of a printer sensor or fan entry. */
export type PrinterSensorKind =
  | 'Other'
  | 'Nozzle'
  | 'Bed'
  | 'Chamber'
  | 'Mcu'
  | 'Host'
  | 'Ambient'
  | 'FilamentRunout'
  | 'Fan';

/** Role of a fan entry (kind `Fan`). */
export type PrinterFanRole =
  | 'Other'
  | 'PartCooling'
  | 'Hotend'
  | 'Controller'
  | 'Chamber'
  | 'Auxiliary';

/** Physical quantity of a sensor reading or writable descriptor. */
export type PrinterSensorQuantity =
  | 'Other'
  | 'Temperature'
  | 'TargetTemperature'
  | 'Humidity'
  | 'Pressure'
  | 'Gas'
  | 'FanSpeed'
  | 'FanRpm'
  | 'Power'
  | 'FilamentDetected'
  | 'Enabled'
  | 'MeasuredMinTemperature'
  | 'MeasuredMaxTemperature';

/** Unit of a sensor reading or writable descriptor. */
export type PrinterSensorUnit =
  | 'None'
  | 'Celsius'
  | 'Percent'
  | 'HectoPascal'
  | 'Ohm'
  | 'Rpm'
  | 'Watt';

export interface PrinterSensorReading {
  quantity: PrinterSensorQuantity;
  /** Bare JSON number or boolean. */
  value: number | boolean;
  unit: PrinterSensorUnit;
}

/** A settable quantity with inclusive bounds; sensors without one are read-only. */
export interface PrinterSensorWritable {
  quantity: PrinterSensorQuantity;
  min: number;
  max: number;
  step?: number | null;
  unit: PrinterSensorUnit;
  /** Zero is a valid off target even when below min. */
  allowZero?: boolean;
}

export interface PrinterSensor {
  /** Backend key, unique per printer. */
  id: string;
  displayName: string;
  kind: PrinterSensorKind;
  /** Present only when kind is `Fan`. */
  fanRole?: PrinterFanRole | null;
  readings: PrinterSensorReading[];
  /** False when the backend no longer reports the sensor (stale or disconnected). */
  available: boolean;
  /** Source observation time of Temperature when that reading is present. */
  lastUpdated?: string | null;
  writable?: PrinterSensorWritable[];
}

/** Stored history of one nozzle, bed or chamber sensor (`GET /api/printers/{id}/temperature-history`). */
export interface PrinterTemperatureHistorySeries {
  /** Backend key matching the live `PrinterSensor.id`. */
  sensorId: string;
  displayName: string;
  kind: PrinterSensorKind;
  /** Measured °C, oldest first; null where the printer recorded no value. */
  temperatures: (number | null)[];
  /** Target °C aligned with `temperatures`; empty when the sensor has no target. */
  targets: (number | null)[];
  /** Actual observation times for irregular series, aligned with `temperatures`. */
  sampleTimesUtc?: string[];
}

/**
 * Recent temperature history. Fixed-interval series are right-aligned on
 * `latestSampleAtUtc`; sample `i` of `n` was taken at
 * `latestSampleAtUtc - (n - 1 - i) * sampleIntervalMilliseconds`.
 */
export interface PrinterTemperatureHistory {
  latestSampleAtUtc: string | null;
  sampleIntervalMilliseconds: number;
  series: PrinterTemperatureHistorySeries[];
}

/** Body of `POST /api/printers/{id}/sensors/{sensorId}`. */
export interface PrinterSensorSetRequest {
  quantity: PrinterSensorQuantity;
  value: number | boolean;
}

/**
 * Temperature readings from printer sensors.
 */
export interface PrinterTemperatures {
  /** Physical heater represented by the primary hotend row; null means unknown. */
  activeExtruderId?: string | null;
  /** Current hotend/nozzle temperature */
  hotendTemp?: number;
  /** Current bed temperature */
  bedTemp?: number;
  /** Observation times for the corresponding measured value, not the status frame. */
  hotendObservedAtUtc?: string | null;
  bedObservedAtUtc?: string | null;
  /** Target hotend temperature */
  hotendTarget?: number;
  /** Target bed temperature */
  bedTarget?: number;
}

/**
 * Position coordinates for printer toolhead.
 */
export interface PrinterPosition {
  /** X axis position in mm */
  x?: number;
  /** Y axis position in mm */
  y?: number;
  /** Z axis position in mm */
  z?: number;
}

/**
 * Current print job information.
 */
export interface PrinterJobInfo {
  /** Print progress 0-100 */
  progress?: number;
  /** Name of the current job/file (may include path) */
  jobName?: string;
  /** File name only, without any directory path (e.g. "file.gcode" not ".cache/file.gcode") */
  fileName?: string;
  /** Thumbnail URL for the current job */
  thumbnailUrl?: string;
  /** Relative authenticated proxy URL for the current job thumbnail */
  currentJobThumbnailUrl?: string;
  /** Speed multiplier percentage (0-999, 100 = normal speed). PrusaLink only. */
  speedMultiplier?: number;
  /** Active spool identifier persisted in the PrintFarmer database */
  currentSpoolId?: number;
  /** Active spool/filament information */
  spoolInfo?: PrinterSpoolInfo;
  /** Estimated UTC timestamp when the current print will complete */
  estimatedCompletionTimeUtc?: string;
  /** Seconds remaining for the current print (from backend status) */
  printTimeLeftSeconds?: number;
}

/**
 * Operational state flags for a printer.
 */
export interface PrinterOperationalState {
  /** Whether printer is in maintenance mode */
  inMaintenance?: boolean;
  /** Whether printer is in service for visibility, monitoring, and dispatch */
  isEnabled?: boolean;
}

/**
 * Lightweight location summary for printer assignment.
 * Matches backend LocationSummaryDto.
 */
export interface LocationSummary {
  /** Location identifier */
  id: string;
  /** Location display name */
  name: string;
  /** Optional description */
  description?: string;
}

/**
 * Full location DTO matching backend LocationDto.
 * Contains all location properties including hierarchy info.
 */
export interface Location {
  id: string;
  name: string;
  description?: string;
  parentId?: string | null;
  path?: string;
  depth: number;
  sortOrder: number;
  printerCount: number;
  totalPrinterCount: number;
  createdAt: string;
  modifiedAt: string;
  isActive: boolean;
}

/**
 * Nested tree structure matching backend LocationTreeDto.
 * Used for hierarchical location display.
 */
export interface LocationTreeNode {
  id: string;
  name: string;
  description?: string;
  parentId?: string | null;
  path?: string;
  depth: number;
  sortOrder: number;
  printerCount: number;
  totalPrinterCount: number;
  children: LocationTreeNode[];
}

/** Request DTO for creating a location. Matches backend CreateLocationDto. */
export interface CreateLocationRequest {
  name: string;
  description?: string;
  parentId?: string | null;
  sortOrder?: number;
}

/** Request DTO for updating a location. Matches backend UpdateLocationDto. */
export interface UpdateLocationRequest {
  name?: string;
  description?: string;
  parentId?: string | null;
  sortOrder?: number;
}

/**
 * Location subtree printer DTO matching backend LocationSubtreePrinterDto.
 * Used for location dashboard printer list with status information.
 */
export interface LocationSubtreePrinter {
  printerId: string;
  printerName: string;
  locationId: string | null;
  locationName: string | null;
  isOnline: boolean;
  status: string;
  currentJobName?: string | null;
}

/** Request DTO for moving a location. Matches backend MoveLocationDto. */
export interface MoveLocationRequest {
  newParentId?: string | null;
}

/**
 * Combined base interface for full printer DTOs.
 * Extends all common base interfaces for a complete printer representation.
 * Use this as the base for DTOs that need most/all printer information.
 */
export interface PrinterBase extends
  PrinterIdentity,
  PrinterCredentials,
  PrinterConnection,
  PrinterMetadata,
  PrinterCameraInfo,
  PrinterOperationalState {
  /** Location assignment (farm location) */
  location?: LocationSummary;
  /** Base-64 reviewed revision required by printer mutations. */
  rowVersion?: string | null;
  /** Safety-relevant logical configuration revision. */
  configurationRevision?: number;
}

/**
 * Full printer DTO with all status and configuration information.
 * This is the most complete printer representation returned by the API.
 */
export interface Printer extends
  PrinterBase,
  PrinterLiveStatus,
  PrinterTemperatures,
  PrinterPosition,
  PrinterJobInfo {
  /** Client-side alias only; API responses report reachability through isOnline. */
  isReachable?: boolean;
  /** Client-only: run-boundary revision when this printer read began, before React Query sharing. */
  clientJobReadRevision?: number;
  /** Last disconnect observed by the printer's backend; null when unknown on the fleet list. */
  lastDisconnectedUtc?: string | null;
  motionType?: MotionType;
  homedAxes?: string;
  /** Set only by printer mutation responses: whether a usable (non-blank) API key is configured. The key itself is never returned. */
  apiKeyConfigured?: boolean;
  /** Set only by printer mutation responses: whether a usable (non-blank) password is configured; for PrusaLink this falls back to the API key, as in printer details. The password itself is never returned. */
  passwordConfigured?: boolean;
}

export interface PrinterCameraUrls {
  id: string;
  name: string;
  cameraStreamUrl?: string;
  cameraSnapshotUrl?: string;
  cameraAccessMode?: CameraAccessMode;
  cameraStreamFormat?: CameraStreamFormat;
  cameraSnapshotStrategy?: CameraSnapshotStrategy;
}

export interface PrinterCameraUrlResult {
  streamUrl?: string | null;
  snapshotUrl?: string | null;
  accessMode?: CameraAccessMode;
  streamFormat?: CameraStreamFormat;
  snapshotStrategy?: CameraSnapshotStrategy;
}

export interface PrinterVersionInfo {
  printerId: string;
  backend: PrinterBackend;
  supported: boolean;
  firmwareVersion?: string | null;
  backendVersion?: string | null;
  apiVersion?: string | null;
  retrievedAtUtc: string;
  message?: string | null;
  /**
   * The persisted firmware identity backing calibration firmware validation
   * (issue #1656). Only populated for Moonraker/Klipper printers. For those printers,
   * `firmwareVersion` above prefers a fresh live-probed reading and falls back to this same
   * persisted value only when a live reading isn't available (issue #1894) — so `firmwareVersion`
   * and `recordedFirmwareIdentity.version` can legitimately differ when the printer's live
   * firmware has moved since the last recorded/persisted probe. Calibration context generation
   * reads the persisted value here, never the live-preferred `firmwareVersion`. `null`/absent for
   * non-Moonraker backends (PrusaLink, OctoPrint, SDCP), whose `firmwareVersion` remains a
   * live-only reading never used for a calibration context — the UI must not imply the two are the
   * same fact for those backends.
   */
  recordedFirmwareIdentity?: CalibrationFirmwareIdentityDto | null;
}

export type PrinterMovementSupportStatus = 'Supported' | 'Unsupported' | 'Unknown';

export interface PrinterBackendCapabilitiesDto {
  printerId: string;
  printerName: string;
  backend: PrinterBackend;
  supportsCamera: boolean;
  supportsFileDownload: boolean;
  supportsFileList: boolean;
  supportsFileUpload: boolean;
  supportsStartPrint: boolean;
  supportsControlOperations: boolean;
  supportsFileMetadata: boolean;
  supportsMovement: boolean;
  movementSupportStatus?: PrinterMovementSupportStatus;
  supportsRelativeMovement?: boolean;
  supportedAxes?: string[];
  supportsAbsoluteMovement?: boolean;
  supportsHoming?: boolean;
  supportsHomingXY?: boolean;
  supportsHomingZ?: boolean;
  supportsDisableMotors?: boolean;
  /** Native emergency stop; absent on older servers, where Emergency Stop stays visible. */
  supportsEmergencyStop?: boolean;
  supportsExtrusion?: boolean;
  supportsFilamentLoad?: boolean;
  supportsFilamentUnload?: boolean;
  supportsFilamentChange?: boolean;
  supportsTemperatureControl: boolean;
  supportsHotendTemperature?: boolean;
  supportsBedTemperature?: boolean;
  supportsPrinterInformation: boolean;
  supportsHistory: boolean;
  supportsFilamentControl: boolean;
  supportsObjectExclusion: boolean;
  supportsFanControl?: boolean;
  supportsZOffsetAdjustment?: boolean;
  supportsFanSpeedReadback?: boolean;
  supportsZOffsetReadback?: boolean;
  /** Backend publishes backend-neutral `sensors` in status payloads. */
  supportsSensorTelemetry?: boolean;
  /** Backend accepts targeted writes for sensors that advertise `writable` descriptors. */
  supportsSensorControl?: boolean;
  supportsTemperatureControlDuringPrint?: boolean;
  supportsHeaterShutdown?: boolean;
  /** Independent opt-in operation flags; absent on older servers. */
  supportsSpeedFactorControl?: boolean;
  supportsFlowFactorControl?: boolean;
  /** Smallest speed/flow increment the backend accepts, e.g. 1 for whole percents; absent means 0.01. */
  runtimeFactorStepPercent?: number;
  /** Smallest speed/flow percentage the backend accepts, e.g. 20 for Prusa Connect Local; absent means 1. */
  runtimeFactorMinimumPercent?: number;
}

/**
 * Lightweight printer DTO optimized for fast list retrieval.
 * Contains essential display info without full configuration details.
 */
export interface PrinterFast extends
  PrinterBase,
  PrinterLiveStatus,
  PrinterTemperatures,
  PrinterPosition {}

export interface PrinterSummary {
  id: string;
  name: string;
  isOnline: boolean;
  state?: string | null;
  inMaintenance: boolean;
  isEnabled: boolean;
  hasCatalogUpdate: boolean;
  /** Catalog model revision; absent on older servers, so unknown updates must not be persistently hidden. */
  catalogUpdateRevision?: string | null;
}

export interface PrinterModelTemplateDifference {
  field: string;
  label: string;
  currentValue: unknown;
  templateValue: unknown;
  currentDisplayValue?: string | null;
  templateDisplayValue?: string | null;
}

export interface PrinterModelTemplateReview {
  printerId: string;
  printerName: string;
  modelName: string;
  rowVersion: string | null;
  modelUpdatedAt: string;
  reviewFingerprint: string;
  canManage: boolean;
  differences: PrinterModelTemplateDifference[];
}

/**
 * Printer backend type.
 *
 * WIRE CONTRACT: string, not number. `PrinterBackendJsonConverter.Write`
 * (src/infra/Json/EnumJsonConverters.cs:57) emits `value.ToString()`, i.e. the
 * PascalCase member name. Declaring this numeric made every
 * `printer.backend === PrinterBackend.X` comparison silently false.
 */
export enum PrinterBackend {
  Unknown = 'Unknown',
  Moonraker = 'Moonraker',
  PrusaLink = 'PrusaLink',
  SDCP = 'SDCP',
  OctoPrint = 'OctoPrint',
  FlashForge = 'FlashForge',
  /** Enrolled from Admin > Prusa Connect Local; the edit form cannot select or change it. */
  PrusaConnectLocal = 'PrusaConnectLocal',
}

/**
 * Printer motion/kinematics type.
 *
 * WIRE CONTRACT: string. Serialized by the global `JsonStringEnumConverter`
 * registered with no naming policy (src/api/Startup/ControllerStartup.cs:36),
 * so C# member names arrive verbatim in PascalCase.
 */
export enum MotionType {
  Cartesian = 'Cartesian',
  CoreXY = 'CoreXY',
  Delta = 'Delta',
  Unknown = 'Unknown',
}

// String enum types for API responses (enums are serialized as strings)
export type PrinterBackendString =
  | "Moonraker"
  | "PrusaLink"
  | "SDCP"
  | "OctoPrint"
  | "FlashForge"
  | "PrusaConnectLocal";
export type MotionTypeString = "Cartesian" | "CoreXY" | "Delta" | "Unknown";

export interface PrinterSpoolInfo {
  hasActiveSpool?: boolean;
  activeSpoolId?: number;
  spoolName?: string;
  material?: string;
  colorHex?: string;
  filamentName?: string;
  vendor?: string;
  remainingWeightG?: number;
  initialWeightG?: number;
  spoolInUse?: boolean;
  // Legacy properties (may still be used)
  id?: number;
  filament?: FilamentInfo;
  used_length?: number;
  location?: string;
  lot_nr?: string;
  first_used?: string;
  last_used?: string;
}

/**
 * Combined printer identity with capabilities snapshot.
 * Used for export/import operations.
 *
 * Note: Uses standard field names (id, name, modelName) for consistency.
 * Nullable types (| null) are used instead of optional (?) for explicit JSON serialization
 * in export/import scenarios, which is why this doesn't extend the base interfaces directly.
 */
export interface PrinterWithCapabilitiesDto {
  // Identity (standard naming)
  id: string;
  name: string;
  backend?: PrinterBackend | null;

  // Metadata (standard naming)
  modelName: string;
  manufacturerName?: string | null;
  notes?: string | null;

  // Connection
  serverUrl?: string | null;
  backendPort?: number | null;
  frontendPort?: number | null;

  // Credentials
  apiKey?: string | null;
  username?: string | null;
  password?: string | null;

  // Capabilities (unique to export DTO)
  capabilities?: PrinterCapabilitiesExportDto | null;
}

export interface FilamentInfo {
  id?: number;
  vendor?: VendorInfo;
  material?: string;
  color_hex?: string;
  price?: number;
  density?: number;
  diameter?: number;
  weight?: number;
}

export interface VendorInfo {
  id?: number;
  name?: string;
}

/**
 * Basic printer info without live status.
 * Used for configuration/management scenarios where real-time data isn't needed.
 */
export interface PrinterBasic extends
  PrinterIdentity,
  PrinterCredentials,
  PrinterMetadata {
  /** Server URL (uses serverUrl instead of backendUrl) */
  serverUrl: string;
  originalServerUrl?: string;
  ipAddress?: string;
  backendPort?: number;
  frontendPort?: number;
}

/**
 * Live status info for real-time updates.
 * Contains only dynamic/changing printer state, no configuration.
 */
export interface PrinterStatus extends
  PrinterLiveStatus,
  PrinterCameraInfo,
  PrinterTemperatures,
  PrinterPosition,
  PrinterJobInfo {
  /** Printer ID for correlation */
  id: string;
  /** Observed disconnect for this offline snapshot; absent if the backend cannot establish it. */
  lastDisconnectedUtc?: string | null;
  safetyTelemetry?: {
    homedAxes?: {
      value?: string[] | null;
      observedAtUtc?: string | null;
      staleAfterSeconds: number;
      source?: string | null;
    } | null;
  } | null;
}

/**
 * Real-time update payload for SignalR.
 * Extends PrinterStatus with additional fields sent during live updates.
 */
export interface PrinterStatusUpdate extends PrinterStatus {
  /** Only a backend broadcast sets this. Cache replies may use the same event name. */
  isBackendUpdate?: boolean;
  /** Axes that have been homed (e.g., "xyz") */
  homedAxes?: string;
  /** MMU/ERCF status if detected */
  mmuStatus?: MmuStatus;
}

// ── MMU (Multi-Material Unit) types ──

/** Gate/slot status values from Happy Hare */
export enum MmuGateStatus {
  /** Gate disabled */
  Disabled = -1,
  /** No filament detected */
  Empty = 0,
  /** Filament available */
  Available = 1,
  /** Status unknown */
  Unknown = 2,
}

/** Single gate/slot on the MMU */
export interface MmuGate {
  /** Gate index (0-based) */
  index: number;
  /** Gate status: -1=disabled, 0=empty, 1=available, 2=unknown */
  status: MmuGateStatus;
  /** Material type (e.g., "PLA", "PETG", "ASA") */
  material?: string;
  /** CSS color string for the filament */
  color?: string;
  /** Filament brand/name */
  filamentName?: string;
  /** Spoolman spool ID (-1 = none) */
  spoolId: number;
  /** Lane/slot name (e.g., "lane1" for AFC), absent for HappyHare */
  name?: string;
}

/** Overall MMU status for a printer */
export interface MmuStatus {
  /** Whether the MMU is enabled */
  enabled: boolean;
  /** Whether the MMU has been homed */
  isHomed: boolean;
  /** Currently selected tool index (-1=none, -2=unknown) */
  activeTool: number;
  /** Currently selected gate index */
  activeGate: number;
  /** Filament load state: "Loaded", "Unloaded", "Unknown" */
  filamentState?: string;
  /** Current action: "Idle", "Loading", "Unloading", "Forming Tip", etc. */
  action?: string;
  /** Total number of gates/slots */
  numGates: number;
  /** Whether the MMU has a bypass */
  hasBypass: boolean;
  /** Whether endless spool mode is active */
  endlessSpool: boolean;
  /** Whether clog detection is active */
  clogDetection: boolean;
  /** Per-gate slot information */
  gates: MmuGate[];
  /** MMU protocol type: "HappyHare", "Qidibox", "AFC", or "SnapmakerU1" */
  mmuType?: string;
  /** Live material on the external spool holder / bypass (QidiBox "Rack"), when the device reports it */
  bypassMaterial?: string | null;
  /** Live CSS color of the external spool holder / bypass filament */
  bypassColor?: string | null;
  /** Live filament name of the external spool holder / bypass */
  bypassFilamentName?: string | null;
}

// File information with thumbnail
export interface PrinterFileDto {
  fileName: string;
  thumbnailUrl?: string;
  modified?: number; // Unix timestamp in seconds (only for Moonraker)
  sizeBytes?: number; // File size in bytes (only for Moonraker)
}

// DTOs for API operations
export interface CreatePrinterDto {
  name: string;
  serverUrl: string;
  originalServerUrl?: string;
  notes?: string;
  manufacturerId?: string;
  modelId?: string;
  newManufacturerName?: string;
  newModelName?: string;
  dateAcquired?: Date;
  backend: PrinterBackend;
  apiKey?: string;
  /** Username for HTTP Digest authentication (primarily for PrusaLink). Defaults to "maker" if not specified. */
  username?: string;
  /** Password for HTTP Digest authentication. User must obtain this from the printer's web interface. */
  password?: string;
  cameraStreamUrl?: string;
  cameraSnapshotUrl?: string;
  backendPort?: number;
  frontendPort?: number;
  /** Power consumption in watts. Overrides the model's default wattage. */
  wattage?: number;
  /** Per-printer machine hourly rate override for cost tracking. */
  machineHourlyRate?: number;
}

// Test connection request/response for verifying printer connectivity
export interface TestConnectionRequest {
  serverUrl: string;
  backend: PrinterBackend;
  apiKey?: string;
  /** Username for HTTP Digest authentication (primarily for PrusaLink). Defaults to "maker" if not specified. */
  username?: string;
  /** Password for HTTP Digest authentication. User must obtain this from the printer's web interface. */
  password?: string;
  backendPort?: number;
}

export interface TestConnectionResponse {
  success: boolean;
  message?: string;
}

// Bulk import result item returned by /printers/bulk
export interface BulkImportResultItem {
  index: number;
  name: string;
  status: "Pending" | "Success" | "Skipped" | "Failed";
  id?: string;
  reason?: string;
}

export interface BulkImportResponse {
  importedCount: number;
  skippedCount: number;
  failureCount: number;
  results: BulkImportResultItem[];
}

export interface UpdatePrinterDto {
  name?: string;
  serverUrl?: string;
  originalServerUrl?: string;
  notes?: string;
  manufacturerId?: string;
  modelId?: string;
  newManufacturerName?: string;
  newModelName?: string;
  dateAcquired?: Date;
  backend: PrinterBackend;
  apiKey?: string;
  /** Username for HTTP Digest authentication (primarily for PrusaLink). Defaults to "maker" if not specified. */
  username?: string;
  /** Password for HTTP Digest authentication. User must obtain this from the printer's web interface. */
  password?: string;
  cameraStreamUrl?: string;
  cameraSnapshotUrl?: string;
  /** Optional Obico ML monitoring opt-in. When true, the app auto-assigns a healthy server. */
  obicoEnabled?: boolean;
  /** Whether PrintGuard failure detection is enabled for this printer. */
  printGuardEnabled?: boolean;
  /** Whether this printer inherits dispatch settings from its model. */
  useModelDispatchDefaults?: boolean;
  // Printer capabilities
  nozzleDiameter?: number;
  supportedMaterials?: string[];
  maxBuildVolumeX?: number;
  maxBuildVolumeY?: number;
  maxBuildVolumeZ?: number;
  hasHeatedBed?: boolean;
  hasEnclosure?: boolean;
  multiMaterial?: boolean;
  maxHotendTemp?: number;
  maxBedTemp?: number;
  supportsAutoLeveling?: boolean;
  maxPrintSpeed?: number;
  backendPort?: number;
  frontendPort?: number;
  isEnabled?: boolean;
  // Cost tracking overrides
  /** Power consumption in watts. Overrides the model's default wattage. */
  wattage?: number;
  /** Per-printer machine hourly rate override for cost tracking. */
  machineHourlyRate?: number;
  /** IP address or hostname of a Prusa Buddy camera. Server auto-creates/removes a Camera entity. */
  buddyCameraIp?: string;
  // Z-offset calibration
  /** Calibrated Z-offset in mm. Negative values move the nozzle closer to the bed. */
  zOffsetMm?: number;
  /** Bed surface type ID. Set to empty string to clear. */
  bedTypeId?: string;
  /** Presentation-only: show the filament box external spool slot. Omit to leave unchanged. */
  showExternalSpool?: boolean;
  // Toolheads - for updating individual toolhead settings
  toolheads?: UpdateToolheadDto[];
}

// Update payload for modifying toolhead settings
export interface UpdateToolheadDto {
  id: string;
  name?: string;
  index?: number;
  nozzleDiameter?: number;
  // Component model references
  hotendModelId?: string;
  extruderModelId?: string;
  toolheadModelDefId?: string;
  nozzleModelId?: string;
  supportedMaterials?: string[];
  isPrimary?: boolean;
}

export interface ManufacturerDto {
  id: string;
  name: string;
  url?: string;
  description?: string;
}

export interface SlicerModelAliasDto {
  id: string;
  printerModelId: string;
  slicerModelName: string;
  slicerType: string;
}

export interface UpdateModelAliasesRequest {
  orcaSlicerNames: string[];
  prusaSlicerNames: string[];
}

/**
 * Nozzle material type for toolheads
 */
export enum NozzleType {
  Brass = 'Brass',
  HardenedSteel = 'HardenedSteel',
  StainlessSteel = 'StainlessSteel',
  TungstenCarbide = 'TungstenCarbide',
  Abrasive = 'Abrasive',
  Diamond = 'Diamond',
  Ruby = 'Ruby',
  PlatedCopper = 'PlatedCopper',
  ToolSteel = 'ToolSteel',
  Unknown = 'Unknown'
}

export const NozzleTypeLabels: Record<NozzleType, string> = {
  [NozzleType.Brass]: 'Brass',
  [NozzleType.HardenedSteel]: 'Hardened Steel',
  [NozzleType.StainlessSteel]: 'Stainless Steel',
  [NozzleType.TungstenCarbide]: 'Tungsten Carbide',
  [NozzleType.Abrasive]: 'Abrasive',
  [NozzleType.Diamond]: 'Diamond',
  [NozzleType.Ruby]: 'Ruby',
  [NozzleType.PlatedCopper]: 'Plated Copper',
  [NozzleType.ToolSteel]: 'Tool Steel',
  [NozzleType.Unknown]: 'Unknown'
};

/**
 * String-keyed nozzle type labels for use with JSON string enum serialization.
 * Backend sends NozzleType as string ("Brass", "HardenedSteel", etc.)
 */
export const NozzleTypeStringLabels: Record<string, string> = {
  'Brass': 'Brass',
  'HardenedSteel': 'Hardened Steel',
  'StainlessSteel': 'Stainless Steel',
  'TungstenCarbide': 'Tungsten Carbide',
  'Abrasive': 'Abrasive',
  'Diamond': 'Diamond',
  'Ruby': 'Ruby',
  'PlatedCopper': 'Plated Copper',
  'ToolSteel': 'Tool Steel',
  'Unknown': 'Unknown'
};

/**
 * Per-model override for whether a nozzle counts as hardened.
 * `Auto` derives hardness from the nozzle material.
 */
export enum NozzleHardnessOverride {
  Auto = 'Auto',
  Hardened = 'Hardened',
  NotHardened = 'NotHardened'
}

export const NozzleHardnessOverrideLabels: Record<NozzleHardnessOverride, string> = {
  [NozzleHardnessOverride.Auto]: 'Auto (from material)',
  [NozzleHardnessOverride.Hardened]: 'Hardened',
  [NozzleHardnessOverride.NotHardened]: 'Not hardened'
};

// ============== Toolhead Types ==============
/**
 * Distinguishes physical toolheads from MMU/AMS virtual gate slots.
 * Backend serializes enums as strings via JsonStringEnumConverter.
 */
export enum ToolheadType {
  Physical = 'Physical',
  MmuGate = 'MmuGate',
}

/**
 * String-keyed toolhead type labels for use with JSON string enum serialization.
 * Backend sends ToolheadType as string ("Physical", "MmuGate")
 */
export const ToolheadTypeLabels: Record<string, string> = {
  Physical: 'Physical Toolhead',
  MmuGate: 'MMU Gate',
};

// ============== Nozzle Interface Types ==============
/**
 * Defines the nozzle thread/interface type that determines compatibility between hotends and nozzles.
 * This is the physical interface standard - hotends and nozzles must match to be compatible.
 */
export enum NozzleInterfaceType {
  /** Unknown or unspecified nozzle interface */
  Unknown = 'Unknown',
  /** E3D V6 standard thread (M6 x 1.0) - most common. Used by V6, Dragon, Rapido, Mosquito, CHC, most budget hotends */
  V6 = 'V6',
  /** E3D Volcano extended length (M6 x 1.0, longer melt zone) - for high-flow applications */
  Volcano = 'Volcano',
  /** E3D Revo quick-change system - no threading, magnetic/snap-fit */
  Revo = 'Revo',
  /** Prusa Nextruder interface - proprietary for MK4/MK3.9S/CORE One */
  Nextruder = 'Nextruder',
  /** BIQU H2 interface - proprietary for H2 hotend system */
  H2 = 'H2',
  /** Microswiss FlowTech interface - proprietary across their FlowTech line */
  FlowTech = 'FlowTech',
  /** Bambu Lab proprietary interface - for X1/P1/A1 series */
  BambuLab = 'BambuLab',
  /** Proprietary interface unique to a specific manufacturer/model */
  Proprietary = 'Proprietary'
}

/** Labels for nozzle interface types */
export const NozzleInterfaceTypeLabels: Record<NozzleInterfaceType, string> = {
  [NozzleInterfaceType.Unknown]: 'Unknown',
  [NozzleInterfaceType.V6]: 'V6 (M6 Thread)',
  [NozzleInterfaceType.Volcano]: 'Volcano',
  [NozzleInterfaceType.Revo]: 'Revo (Quick-Change)',
  [NozzleInterfaceType.Nextruder]: 'Nextruder (Prusa)',
  [NozzleInterfaceType.H2]: 'H2 (BIQU)',
  [NozzleInterfaceType.FlowTech]: 'FlowTech (Microswiss)',
  [NozzleInterfaceType.BambuLab]: 'Bambu Lab',
  [NozzleInterfaceType.Proprietary]: 'Proprietary'
};

// ============== Component Model Definitions ==============
// These are database-backed entities that allow extensible component tracking.
// Instead of enums, we use ID/name pairs for hotends, extruders, toolheads, and nozzles.

/**
 * Hotend model definition (from database)
 */
export interface HotendModelDefinition {
  id: string;
  name: string;
  manufacturerId: string;
  manufacturerName?: string;
  maxTemp?: number;
  isHighFlow: boolean;
  /** Maximum volumetric flow rate in mm³/s */
  maxFlowRate?: number;
  /** Nozzle interface type determines which nozzles are compatible with this hotend */
  nozzleInterface: NozzleInterfaceType;
  description?: string;
  url?: string;
}

/**
 * Extruder model definition (from database)
 */
export interface ExtruderModelDefinition {
  id: string;
  name: string;
  manufacturerId: string;
  manufacturerName?: string;
  gearRatio?: string;
  isDirectDrive: boolean;
  description?: string;
  url?: string;
}

/**
 * Toolhead model definition (from database)
 */
export interface ToolheadModelDefinition {
  id: string;
  name: string;
  manufacturerId: string;
  manufacturerName?: string;
  description?: string;
  url?: string;
  /** Default hotend ID for this toolhead */
  defaultHotendId?: string;
  /** Default extruder ID for this toolhead */
  defaultExtruderId?: string;
  /** Default nozzle ID for this toolhead */
  defaultNozzleId?: string;
}

/**
 * Nozzle model definition (from database)
 */
export interface NozzleModelDefinition {
  id: string;
  name: string;
  manufacturerId: string;
  manufacturerName?: string;
  /** Nozzle diameter in mm (e.g., 0.4, 0.6, 0.8) */
  diameter?: number;
  maxTemp?: number;
  /** The material type of this nozzle */
  nozzleType: NozzleType | string;
  /** Per-model hardness override; `Auto` derives hardness from nozzleType */
  hardnessOverride: NozzleHardnessOverride | string;
  /** Effective hardness after applying hardnessOverride */
  isHardened: boolean;
  /** Nozzle interface type - must match hotend's interface to be compatible */
  nozzleInterface: NozzleInterfaceType;
  description?: string;
  url?: string;
  /** ID of the NozzleMaterial row backing this model (built-in or custom) */
  nozzleMaterialId: string;
}

/**
 * Nozzle material catalog entry (name, hardened flag, default max temp).
 * Built-in rows (isBuiltIn: true) are editable but cannot be deleted.
 */
export interface NozzleMaterialDto {
  id: string;
  name: string;
  isHardened: boolean;
  defaultMaxTemp: number;
  isBuiltIn: boolean;
  description?: string;
}

/**
 * DTO for creating a new nozzle material
 */
export interface CreateNozzleMaterialDto {
  name: string;
  isHardened?: boolean;
  defaultMaxTemp?: number;
  description?: string;
}

/**
 * DTO for updating an existing nozzle material.
 * All fields are optional - only provided fields are updated.
 */
export interface UpdateNozzleMaterialDto {
  name?: string;
  isHardened?: boolean;
  defaultMaxTemp?: number;
  description?: string;
}

// ============== Component Model CRUD DTOs ==============

/**
 * DTO for creating a new hotend model
 */
export interface CreateHotendModelDto {
  name: string;
  manufacturerId: string;
  maxTemp?: number;
  isHighFlow?: boolean;
  /** Nozzle interface type - defaults to V6 if not specified */
  nozzleInterface?: NozzleInterfaceType;
  description?: string;
  url?: string;
}

/**
 * DTO for updating an existing hotend model
 */
export interface UpdateHotendModelDto {
  name?: string;
  manufacturerId?: string;
  maxTemp?: number;
  isHighFlow?: boolean;
  nozzleInterface?: NozzleInterfaceType;
  description?: string;
  url?: string;
}

/**
 * DTO for creating a new extruder model
 */
export interface CreateExtruderModelDto {
  name: string;
  manufacturerId: string;
  gearRatio?: string;
  isDirectDrive?: boolean;
  description?: string;
  url?: string;
}

/**
 * DTO for updating an existing extruder model
 */
export interface UpdateExtruderModelDto {
  name?: string;
  manufacturerId?: string;
  gearRatio?: string;
  isDirectDrive?: boolean;
  description?: string;
  url?: string;
}

/**
 * DTO for creating a new toolhead model
 */
export interface CreateToolheadModelDto {
  name: string;
  manufacturerId: string;
  description?: string;
  url?: string;
}

/**
 * DTO for updating an existing toolhead model
 */
export interface UpdateToolheadModelDefDto {
  name?: string;
  manufacturerId?: string;
  description?: string;
  url?: string;
  /** Default hotend ID for this toolhead */
  defaultHotendId?: string | null;
  /** Default extruder ID for this toolhead */
  defaultExtruderId?: string | null;
  /** Default nozzle ID for this toolhead */
  defaultNozzleId?: string | null;
}

/**
 * DTO for creating a new nozzle model
 */
export interface CreateNozzleModelDto {
  name: string;
  manufacturerId: string;
  /** Nozzle diameter in mm - defaults to 0.4 if not specified */
  diameter?: number;
  maxTemp?: number;
  /** The material type of this nozzle - defaults to Brass if not specified */
  nozzleType?: NozzleType | string;
  /** Hardness override - defaults to Auto (derived from nozzleType) */
  hardnessOverride?: NozzleHardnessOverride | string;
  /** Nozzle interface type - defaults to V6 if not specified */
  nozzleInterface?: NozzleInterfaceType;
  description?: string;
  url?: string;
  /**
   * Optional direct reference to a NozzleMaterial row (built-in or custom). When provided,
   * takes precedence over nozzleType and is the only way to select a custom (non-enum)
   * material added via the Materials CRUD.
   */
  nozzleMaterialId?: string;
}

/**
 * DTO for updating an existing nozzle model
 */
export interface UpdateNozzleModelDto {
  name?: string;
  manufacturerId?: string;
  /** Nozzle diameter in mm */
  diameter?: number;
  maxTemp?: number;
  /** The material type of this nozzle */
  nozzleType?: NozzleType | string;
  /** Hardness override - send `Auto` to clear a previously pinned value */
  hardnessOverride?: NozzleHardnessOverride | string;
  nozzleInterface?: NozzleInterfaceType;
  description?: string;
  url?: string;
  /**
   * Optional direct reference to a NozzleMaterial row (built-in or custom). When provided,
   * takes precedence over nozzleType and is the only way to select a custom (non-enum)
   * material added via the Materials CRUD.
   */
  nozzleMaterialId?: string;
}

// ============== Contextual Manufacturer Types ==============

/**
 * Context types for filtering manufacturers by what items they have
 */
export enum CatalogContext {
  Printers = 'Printers',
  Hotends = 'Hotends',
  Extruders = 'Extruders',
  Toolheads = 'Toolheads',
  Nozzles = 'Nozzles'
}

/**
 * Manufacturer with item count for a specific context
 */
export interface ManufacturerWithCount {
  id: string;
  name: string;
  itemCount: number;
}

/**
 * Response DTO grouping manufacturers by whether they have items in a context
 */
export interface ManufacturersByContext {
  withItems: ManufacturerWithCount[];
  withoutItems: ManufacturerWithCount[];
}

/**
 * Toolhead template for a printer model
 * Derived values: nozzleDiameter from NozzleModel, maxFlowRate/maxTemp from HotendModel
 */
export interface PrinterModelToolheadDto {
  id: string;
  name: string;
  index: number;
  nozzleDiameter?: number;     // Derived from NozzleModel.Diameter
  nozzleType?: NozzleType | string;  // Derived from NozzleModel.NozzleMaterial.Name (open string set)
  maxFlowRate?: number;        // Derived from HotendModel.MaxFlowRate
  maxTemp?: number;            // Derived from HotendModel.MaxTemp
  // Component model references (IDs and resolved names from database)
  hotendModelId?: string;
  hotendModelName?: string;
  extruderModelId?: string;
  extruderModelName?: string;
  toolheadModelDefId?: string;
  toolheadModelDefName?: string;
  nozzleModelId?: string;
  nozzleModelName?: string;
  supportedMaterials?: string[];
  isPrimary: boolean;
}

export interface PrinterModelDto {
  id: string;
  name: string;
  manufacturerId: string;
  motionType?: MotionTypeString;
  maxX?: number;
  maxY?: number;
  maxZ?: number;
  defaultBackend?: PrinterBackendString;
  supportedFilamentTypes?: string[];

  // Capability properties (nozzle diameter and max hotend temp are now on toolheads)
  hasHeatedBed?: boolean;
  hasEnclosure?: boolean;
  hasCarbonFilter?: boolean;
  hasHepaFilter?: boolean;
  hasBowdenTube?: boolean;
  hasPtfeLiner?: boolean;
  hasLinearRails?: boolean;
  hasLeadScrews?: boolean;
  hasToolchanger?: boolean;
  hasFilamentCutter?: boolean;
  hasHeatedChamber?: boolean;
  multiMaterial?: boolean;
  supportsAutoLeveling?: boolean;
  maxBedTemp?: number;
  maxPrintSpeed?: number;
  /** Default power consumption in watts for this printer model. */
  defaultWattage?: number;
  /** Default machine hourly rate for cost calculations. */
  defaultHourlyRate?: number;

  /** Default auto-dispatch state for new printers of this model. */
  defaultAutoDispatchState?: AutoDispatchState;
  /** Default start behavior for new printers of this model. */
  defaultStartBehavior?: StartBehavior;

  // Toolhead templates for multi-toolhead printers
  toolheads?: PrinterModelToolheadDto[];
}

// Printer capabilities interface
export interface PrinterCapabilitiesExportDto {
  id: string;
  nozzleDiameter?: number;
  supportedMaterials?: string[];
  maxBuildVolumeX?: number;
  maxBuildVolumeY?: number;
  maxBuildVolumeZ?: number;
  hasHeatedBed: boolean;
  hasEnclosure: boolean;
  multiMaterial: boolean;
  supportsAutoLeveling: boolean;
  maxHotendTemp?: number;
  maxBedTemp?: number;
  currentMaterial?: string;
  currentSpoolId?: number;
  isAvailable: boolean;
  lastUpdated: Date;
}

export interface PrinterCapabilitiesDto {
  id: string;
  printerId: string;
  printerName: string;
  nozzleDiameter?: number;
  supportedMaterials?: string[];
  maxBuildVolumeX?: number;
  maxBuildVolumeY?: number;
  maxBuildVolumeZ?: number;
  hasHeatedBed: boolean;
  hasEnclosure: boolean;
  multiMaterial: boolean;
  maxHotendTemp?: number;
  maxBedTemp?: number;
  currentMaterial?: string;
  currentSpoolId?: number;
  isAvailable: boolean;
  supportsAutoLeveling: boolean;
  maxPrintSpeed?: number;
  lastUpdated: Date;
}

// Toolhead data for reading/editing
export interface ToolheadDto {
  id: string;
  name?: string;
  index: number;
  nozzleDiameter?: number;     // Stored per-printer value (seeded from the nozzle model at creation)
  nozzleType?: NozzleType | string;  // Derived from NozzleModel.NozzleMaterial.Name (open string set)
  maxFlowRate?: number;        // Derived from HotendModel.MaxFlowRate
  maxTemp?: number;            // Derived from HotendModel.MaxTemp
  // Component model references (IDs and resolved names from database)
  hotendModelId?: string;
  hotendModelName?: string;
  extruderModelId?: string;
  extruderModelName?: string;
  toolheadModelDefId?: string;
  toolheadModelDefName?: string;
  nozzleModelId?: string;
  nozzleModelName?: string;
  supportedMaterials?: string[];
  isPrimary: boolean;
  lastUpdated?: Date;
  /**
   * Cumulative print hours accrued while this toolhead was the active tool,
   * from `PrinterDetailsDto.toolheads[i].cumulativePrintHours` on the #711
   * backend (`0bfa50343`). Null on older backends and on new toolheads that
   * have not yet observed a print, or on printers with
   * `supportsPerToolAttribution === false`.
   */
  cumulativePrintHours?: number | null;
  // Multi-toolhead filament tracking
  toolheadType?: ToolheadType | string;
  currentSpoolId?: number;
  currentMaterial?: string;
  currentFilamentColor?: string;
}

// Printer details for edit page
export interface PrinterDetails {
  id: string;
  rowVersion?: string | null;
  name: string;
  serverUrl?: string | null;
  notes?: string;
  manufacturerId?: string;
  manufacturerName?: string;
  modelId?: string;
  modelName?: string;
  modelMotionType?: MotionType;
  modelMaxX?: number;
  modelMaxY?: number;
  modelMaxZ?: number;
  dateAcquired?: Date;
  backend: PrinterBackend;
  apiKey?: string;
  username?: string;
  password?: string;
  cameraStreamUrl?: string;
  cameraSnapshotUrl?: string;
  originalServerUrl?: string;
  ipAddress?: string;
  backendPort?: number | null;
  frontendPort?: number | null;
  /** Assigned Obico ML server ID (managed by backend, not user-facing). */
  obicoServerId?: string | null;
  /** Assigned Obico ML server name (for display). */
  obicoServerName?: string | null;
  /** Whether Obico AI failure detection is enabled for this printer. */
  obicoEnabled?: boolean;
  /** Whether PrintGuard failure detection is enabled for this printer. */
  printGuardEnabled?: boolean;
  /** Power consumption in watts. Overrides the model's default wattage. */
  wattage?: number;
  /** Per-printer machine hourly rate override for cost tracking. */
  machineHourlyRate?: number;
  /** True when at least one stored printer value differs from its linked catalog model and has not been kept. */
  hasCatalogUpdate?: boolean;
  /** Whether this printer inherits dispatch settings from its model. */
  useModelDispatchDefaults?: boolean;
  /** IP address or hostname of a Prusa Buddy camera associated with this printer. */
  buddyCameraIp?: string;
  capabilities?: PrinterCapabilitiesDto;
  toolheads?: ToolheadDto[];
  /**
   * True only for Moonraker printers with a supported multi-physical-tool
   * topology (#711, `0bfa50343`). When false, the backend rejects hour-based
   * maintenance schedules that carry a non-null `toolheadId` with HTTP 400,
   * and per-tool odometers/scoped alerts are not populated. Omitted on
   * older backends — the frontend defaults to treating omission as
   * "unsupported" for the odometer surface but tolerant everywhere else.
   */
  supportsPerToolAttribution?: boolean;
  /**
   * Presentation-only: render the filament box's external spool slot (QidiBox
   * Rack). Defaults to hidden when absent; never changes the slot's spool binding.
   */
  showExternalSpool?: boolean;
}

// ---------------------------------------------------------------------------
// Calibration firmware identity (issue #1616): read-only firmware facts
// echoed on the printer record. The calibration-setup write/read DTOs that
// used to live in this section were removed in #1941. The corresponding
// PUT /api/printers/{id}/calibration-setup server endpoint was removed in #1942.
// ---------------------------------------------------------------------------

export interface CalibrationFirmwareIdentityDto {
  family: string;
  gcodeDialect: string;
  detectionSource: string;
  version?: string | null;
  detectionVersion?: string | null;
  detectionConfidence?: number | null;
  detectedAtUtc?: string | null;
  verified: boolean;
}

/**
 * Outcome of an on-demand firmware re-probe
 * (`POST /printers/{id}/firmware/detect`).
 *
 * `identityVerified` is reported but never *set* by detection: populating the
 * firmware facts and attesting them are separate acts, and only an operator
 * performs the second one.
 */
export interface FirmwareDetectionResultDto {
  succeeded: boolean;
  failure: string;
  family?: string | null;
  version?: string | null;
  detectionConfidence?: number | null;
  detectedAtUtc?: string | null;
  identityVerified: boolean;
}

// Temperature targets
export interface TempTargets {
  hotend: number;
  bed: number;
}

// Dynamic filament presets
export interface FilamentPresets {
  [filamentType: string]: TempTargets;
}

// Filament type management
export interface FilamentType {
  id: string;
  name: string;
  defaultTemperatures: TempTargets;
}

// Health status response shapes (discriminated)
// Basic health (/healthz, /api/healthz)
export interface BasicHealthStatus {
  kind: "basic";
  status: string; // "ok"
}

// Detailed health (/health, /api/health) produced by ASP.NET Core health checks writer
// Property names are camelCased by System.Text.Json (see Program.HealthJsonOptions)
// Note: Backend returns numeric enum values (0=Unhealthy, 1=Degraded, 2=Healthy)
export interface DetailedHealthStatusEntry {
  status: string | number; // Backend sends enum as number, frontend converts to string
  duration: string;
  description?: string;
  data?: Record<string, unknown>;
}

export interface StartupStatus {
  phase: string;
  ready: boolean;
  failed: boolean;
  failureMessage?: string;
  failureStackTrace?: string;
  initStartedUtc?: string;
  initCompletedUtc?: string;
  initDurationMs?: number;
}

export interface DetailedHealthStatus {
  kind: "detailed";
  status: string; // Overall status
  totalChecksDuration: string; // Overall duration
  startup?: StartupStatus; // Startup initialization status
  results: Record<string, DetailedHealthStatusEntry>;
}

// Union used by hooks/components; runtime narrowing via 'kind'
export type HealthStatus = BasicHealthStatus | DetailedHealthStatus;

// Runtime type guard helpers
export function isDetailedHealthStatus(
  h: HealthStatus | undefined | null
): h is DetailedHealthStatus {
  if (!h || h.kind !== "detailed") return false;
  const candidate: unknown = (h as unknown as { results?: unknown }).results;
  return typeof candidate === "object" && candidate !== null;
}

export function isBasicHealthStatus(
  h: HealthStatus | undefined | null
): h is BasicHealthStatus {
  return !!h && h.kind === "basic";
}

export interface FilamentTypeDto {
  id: string;
  name: string;
  defaultTemperatures: TempTargets;
  /** True if the filament contains abrasive materials (e.g., carbon fiber, glass fiber) that require hardened nozzles. */
  isAbrasive: boolean;
  /** True if the filament requires an enclosure for optimal printing (e.g., ABS, ASA, Nylon). */
  needsEnclosure: boolean;
  /** Default price per kilogram in USD for cost estimation. */
  defaultPricePerKg?: number | null;
  /** Default material density in g/cm³ for weight-based cost calculation. */
  defaultDensity?: number | null;
}

export interface CreateFilamentTypeRequest {
  name: string;
  defaultTemperatures: TempTargets;
  /** True if the filament contains abrasive materials requiring hardened nozzles. */
  isAbrasive?: boolean;
  /** True if the filament requires an enclosure for optimal printing. */
  needsEnclosure?: boolean;
  /** Default price per kilogram in USD for cost estimation. */
  defaultPricePerKg?: number | null;
  /** Default material density in g/cm³ for weight-based cost calculation. */
  defaultDensity?: number | null;
}

export interface UpdateFilamentTypeRequest {
  name: string;
  defaultTemperatures: TempTargets;
  /** True if the filament contains abrasive materials requiring hardened nozzles. */
  isAbrasive?: boolean;
  /** True if the filament requires an enclosure for optimal printing. */
  needsEnclosure?: boolean;
  /** Default price per kilogram in USD for cost estimation. */
  defaultPricePerKg?: number | null;
  /** Default material density in g/cm³ for weight-based cost calculation. */
  defaultDensity?: number | null;
}

// ============ Material Cluster Types ============

export interface MaterialClusterMemberDto {
  filamentTypeId: string;
  filamentTypeName: string;
  addedAt: string;
}

export interface MaterialClusterDto {
  id: string;
  name: string;
  description?: string | null;
  createdAt: string;
  updatedAt: string;
  members: MaterialClusterMemberDto[];
}

export interface CreateMaterialClusterRequest {
  name: string;
  description?: string | null;
  filamentTypeIds?: string[];
}

export interface UpdateMaterialClusterRequest {
  name: string;
  description?: string | null;
}

export interface SpoolmanFilamentImportResult {
  importedCount: number;
  skippedCount: number;
  totalSpoolmanMaterials: number;
  importedNames: string[];
}

export interface SpoolmanDiscoveryResult {
  url: string;
  isAvailable: boolean;
  error?: string;
  version?: string;
  responseTime?: number; // in milliseconds
}

// CSV Import/Export
export interface FilamentCsvImportResult {
  createdCount: number;
  updatedCount: number;
  errorCount: number;
  totalRows: number;
  errors: string[];
}

// SpoolmanDB community database types
export interface SpoolmanDbFilamentEntry {
  id: string;
  manufacturer: string;
  name: string;
  material: string;
  density?: number | null;
  weight?: number | null;
  spoolWeight?: number | null;
  spoolType?: string | null;
  diameter?: number | null;
  colorHex?: string | null;
  colorHexes?: string[] | null;
  extruderTemp?: number | null;
  extruderTempRange?: number[] | null;
  bedTemp?: number | null;
  bedTempRange?: number[] | null;
  finish?: string | null;
  translucent?: boolean;
  glow?: boolean;
}

export interface SpoolmanDbMaterialEntry {
  material: string;
  density?: number | null;
  extruderTemp?: number | null;
  bedTemp?: number | null;
}

export interface SpoolmanDbImportRequest {
  filamentIds: string[];
}

export interface SpoolmanDbImportResult {
  createdCount: number;
  updatedCount: number;
  errorCount: number;
  errors: string[];
}

// ─── Open Filament Database types ────────────────────────────────────────

export interface OfdBrand {
  id: string;
  name: string;
  slug: string;
  origin?: string;
  materialCount: number;
  logoSlug?: string;
}

export interface OfdBrandDetail {
  id: string;
  name: string;
  slug: string;
  website?: string;
  origin?: string;
  materials: OfdMaterialSummary[];
}

export interface OfdMaterialSummary {
  id: string;
  material: string;
  slug: string;
  filamentCount: number;
}

export interface OfdFlattenedEntry {
  entryId: string;
  brandName: string;
  filamentName: string;
  material: string;
  colorName: string;
  colorHex?: string;
  density?: number;
  diameter: number;
  weight: number;
  minPrintTemp?: number;
  maxPrintTemp?: number;
  minBedTemp?: number;
  maxBedTemp?: number;
  translucent: boolean;
  glow: boolean;
  matte: boolean;
}

export interface OfdImportRequest {
  entries: OfdFlattenedEntry[];
}

export interface OfdImportResult {
  createdCount: number;
  updatedCount: number;
  errorCount: number;
  errors: string[];
}

export interface UpdateModelRequest {
  name: string;
  motionType?: MotionTypeString;
  maxX?: number;
  maxY?: number;
  maxZ?: number;
  defaultBackend?: PrinterBackendString;
  supportedFilamentTypeIds?: string[];

  // Capability properties (nozzle diameter and max hotend temp are now on toolheads)
  hasHeatedBed?: boolean;
  hasEnclosure?: boolean;
  hasCarbonFilter?: boolean;
  hasHepaFilter?: boolean;
  hasBowdenTube?: boolean;
  hasPtfeLiner?: boolean;
  hasLinearRails?: boolean;
  hasLeadScrews?: boolean;
  hasToolchanger?: boolean;
  hasFilamentCutter?: boolean;
  hasHeatedChamber?: boolean;
  multiMaterial?: boolean;
  supportsAutoLeveling?: boolean;
  maxBedTemp?: number;
  maxPrintSpeed?: number;
  defaultWattage?: number;
  defaultHourlyRate?: number;

  // Auto-dispatch defaults
  defaultAutoDispatchState?: AutoDispatchState;
  defaultStartBehavior?: StartBehavior;

  // Toolhead templates
  toolheads?: PrinterModelToolheadDto[];
}

export interface CreateModelRequest {
  manufacturerId: string;
  name: string;
  motionType?: MotionTypeString;
  maxX?: number;
  maxY?: number;
  maxZ?: number;
  defaultBackend?: PrinterBackendString;
  supportedFilamentTypeIds?: string[];

  // Capability properties (nozzle diameter and max hotend temp are now on toolheads)
  hasHeatedBed?: boolean;
  hasEnclosure?: boolean;
  hasCarbonFilter?: boolean;
  hasHepaFilter?: boolean;
  hasBowdenTube?: boolean;
  hasPtfeLiner?: boolean;
  hasLinearRails?: boolean;
  hasLeadScrews?: boolean;
  hasToolchanger?: boolean;
  hasFilamentCutter?: boolean;
  hasHeatedChamber?: boolean;
  multiMaterial?: boolean;
  supportsAutoLeveling?: boolean;
  maxBedTemp?: number;
  maxPrintSpeed?: number;

  // Toolhead templates
  toolheads?: PrinterModelToolheadDto[];
}

// Resolve hostname/IP utility
export interface ResolveHostnameRequest {
  hostname: string;
}

export interface ResolveHostnameResponse {
  hostname: string;
  ipAddress?: string;
  isResolved: boolean;
  error?: string;
}

// G-code file DTOs
/**
 * Origin of a stored G-code file.
 *
 * WIRE CONTRACT: string. Mirrors `GcodeSource` (src/infra/Domain/CoreEnums.cs:14).
 * NOTE: the member was previously named `Harvest`, which did not match the C#
 * member `Harvested`, and `Generated` was missing entirely.
 */
export enum GcodeSource {
  Upload = 'Upload',
  Harvested = 'Harvested',
  Generated = 'Generated',
}

// Full G-code library file (domain model with metadata)
export interface GcodeLibraryFile {
  id: string;
  fileName: string;
  fileSize: number;
  uploadedAt: Date;
  thumbnailUrl?: string;
  source: GcodeSource;
  sourcePrinterId?: string;
  sourcePrinterName?: string;
  originalPrinterPath?: string;
  lastSeenOnPrinter?: Date;
  description?: string;
  tags?: string[];
  requiredNozzleDiameter?: number;
  requiredMaterial?: string;
  estimatedDuration?: number;
  estimatedFilamentLength?: number;
  estimatedFilamentWeight?: number;
  layerHeight?: number;
  firstLayerTemp?: number;
  bedTemp?: number;
  slicerName?: string;
  slicerVersion?: string;
  slicerSettings?: string;
}

// SignalR job queue event payloads
export interface JobQueueUpdateDto {
  jobs: JobQueuePrintJob[];
  total: number;
  updatedAt: string; // ISO timestamp of snapshot
  // Optional granular delta info (future extension)
  addedIds?: string[];
  updatedIds?: string[];
  removedIds?: string[];
}

// Lightweight file browser entry for hierarchical navigation
export interface GcodeFile {
  id: string; // Unique ID for the gcode file
  path: string;
  fileName: string; // GUID-based filename for internal storage
  name: string; // Original filename uploaded by user (for display)
  fileType?: string; // Canonical extension derived by the API when available
  fileSize: number; // File size in bytes
  uploadedAt: Date; // Upload timestamp
  isDirectory: boolean;
  thumbnailUrl?: string; // URL to thumbnail image
  tags?: Array<{ id: string; name: string; color?: string; description?: string }>; // Tags applied to this gcode file
  requiredMaterial?: string; // Material required for the print
  // Extracted metadata from G-code
  extractedSlicerName?: string;
  extractedSlicerVersion?: string;
  extractedPrintTime?: number;
  extractedFilamentLength?: number;
  extractedNozzleDiameter?: number;
  extractedMaterial?: string;
  extractedPrinterModel?: string;
  extractedPrinterModelName?: string; // Raw extracted printer model name (fallback if resolution failed)
  extractedLayerHeight?: number;
  extractedInfill?: number;
  extractedPerimeters?: number;
  extractedHotendTemp?: number;
  extractedBedTemp?: number;
  // Expanded metadata fields
  totalLayers?: number;
  firstLayerHeight?: number;
  supportEnabled?: boolean;
  toolChangesCount?: number;
  objectDimensionX?: number;
  objectDimensionY?: number;
  objectDimensionZ?: number;
  objectCount?: number;
  retractionLength?: number;
  retractionSpeed?: number;
  topSolidLayers?: number;
  bottomSolidLayers?: number;
  maxVolumetricSpeed?: number;
  ironingEnabled?: boolean;
  // Multi-toolhead filament tracking
  filamentPerExtruderWeightG?: number[];
  filamentPerExtruderLengthMm?: number[];
  filamentPerExtruderColorHex?: string[];
  filamentPerExtruderType?: string[];
  extruderCount?: number;
}

export interface GetGcodeFilesRequest {
  path?: string;
  printerId?: string;
  sortBy?: "name" | "size" | "date";
  sortOrder?: "asc" | "desc";
  search?: string;
}

export interface GetGcodeFilesResponse {
  files: GcodeFile[];
  totalFiles: number;
  totalSize: number;
  page?: number;
  pageSize?: number;
  totalPages?: number;
  totalItems?: number;
  availablePrinterModels?: Array<{ id: string | null; name: string }>;
}

export type UnifiedFileSource = 'Model' | 'Gcode';
export type UnifiedFileTypeFilter = 'all' | 'models' | 'gcode' | 'other';
export type UnifiedFileSortBy = 'name' | 'size' | 'date';
export type UnifiedFileSortOrder = 'asc' | 'desc';

export interface UnifiedFilesQueryRequest {
  page: number;
  pageSize: number;
  search?: string;
  path?: string;
  sortBy: UnifiedFileSortBy;
  sortOrder: UnifiedFileSortOrder;
  filter: UnifiedFileTypeFilter;
  printerId?: string;
}

export interface UnifiedFile {
  source: UnifiedFileSource;
  id: string;
  path: string;
  name: string;
  fileName: string;
  fileSize: number;
  fileType: string;
  uploadedAt: string;
  url: string;
  thumbnailUrl?: string;
  tags?: Array<{ id: string; name: string; color?: string; description?: string }>;
  requiredMaterial?: string;
  extractedSlicerName?: string;
  extractedSlicerVersion?: string;
  extractedPrintTime?: number;
  extractedFilamentLength?: number;
  extractedNozzleDiameter?: number;
  extractedMaterial?: string;
  extractedPrinterModel?: string;
  extractedPrinterModelName?: string;
  extractedLayerHeight?: number;
  extractedInfill?: number;
  extractedPerimeters?: number;
  extractedHotendTemp?: number;
  extractedBedTemp?: number;
}

export interface UnifiedFilesQueryResponse {
  items: UnifiedFile[];
  totalItems: number;
  totalSize: number;
  page: number;
  pageSize: number;
  totalPages: number;
}

// 3D Model file entry (hierarchical browser)
export interface Model3DFile {
  path: string;
  name: string;
  size: number;
  modifiedAt: Date;
  isDirectory: boolean;
  thumbnailUrl?: string;
}

export interface Model3DListResponse {
  files: Model3DFile[];
  totalFiles: number;
  totalSize: number;
  page?: number;
  pageSize?: number;
  totalPages?: number;
  totalItems?: number;
}

export interface Model3DUploadResultDto {
  id: string;
  name: string;
  fileName: string;
  fileSize: number;
  fileType: string;
  uploadedAt: string;
  url: string;
  thumbnailUrl?: string;
  wasExisting: boolean;
  clientUploadId?: string;
  etag: string;
}

export interface Model3DThumbnailUpdateResultDto {
  id: string;
  thumbnailUrl: string;
  etag: string;
}

// G-code library runtime settings
export interface GcodeUploadSettings {
  allowedExtensions: string[];
  dailyUploadLimitBytes: number;
  userUsedBytes: number;
}

// Job queue system
/**
 * Wire contract for `JobQueuePrintJobDto.Status` (infra/Dtos/QueueDtos.cs).
 *
 * The DTO field is a C# `PrintJobStatus?` (infra/Dtos/PrintJobDtos.cs:12), and
 * `PrintJobStatusJsonConverter.Write` (EnumJsonConverters.cs:~92) emits
 * `value.ToString()`, so it arrives as a PascalCase member-name string.
 *
 * This was previously declared as a numeric `JobQueueStatus` with an entirely
 * different member set (Pending/InProgress/...), which matched neither the
 * names nor the ordinals the API sends. It had no comparison sites, so the
 * mismatch was latent rather than user-visible.
 */
export enum PrintJobStatus {
  Queued = 'Queued',
  Assigned = 'Assigned',
  Starting = 'Starting',
  Printing = 'Printing',
  Paused = 'Paused',
  Completed = 'Completed',
  Failed = 'Failed',
  Cancelled = 'Cancelled',
}

export enum PrintJobPriority {
  Low = 'Low',
  Normal = 'Normal',
  High = 'High',
  Urgent = 'Urgent',
}

export interface JobQueuePrintJob {
  id: string;
  rowVersion?: string | null;
  dispatchStateRowVersion?: string | null;
  printerId: string;
  printerName?: string;
  gcodeFileId: string;
  gcodeFileName: string;
  status?: PrintJobStatus;
  priority: PrintJobPriority;
  estimatedDuration?: number;
  queuedAt: Date;
  startedAt?: Date;
  completedAt?: Date;
  failureReason?: string;
  copies: number;
  completedCopies: number;
  remainingCopies: number;
  projectFileId?: string;
  plateIndex?: number | null;
  plateName?: string | null;
  createdAt: Date;
  updatedAt: Date;
  /** Per-toolhead filament usage tracking */
  toolheadUsages?: PrintJobToolheadUsage[];
  dispatchResult?: {
    attemptId?: string | null;
    attemptNumber?: number | null;
    outcome: "InProgress" | "Accepted" | "Rejected" | "FailedBeforeStart" | "Unknown" | "OperatorRecovered";
    backendAcceptedAtUtc?: string | null;
    errorCode?: string | null;
    isRetryable: boolean;
    requiresReconciliation: boolean;
    jobRevision?: string | null;
    dispatchStateRevision?: string | null;
  } | null;
}

export interface QueueEventEnvelope {
  schemaVersion: string;
  eventId: string;
  sequence: number;
  eventType: string;
  occurredAtUtc: string;
  jobId?: string | null;
  printerId?: string | null;
  projectId?: string | null;
  calibrationAttemptId?: string | null;
  jobStatus?: string | null;
  jobKind?: string | null;
  jobRevision?: string | null;
  dispatchStateRevision?: string | null;
  attemptId?: string | null;
  attemptNumber?: number | null;
  attemptOutcome?: string | null;
  bedClearState?: string | null;
  bedClearCommandId?: string | null;
  bedClearExpiresAtUtc?: string | null;
  errorCode?: string | null;
  failureCode?: string | null;
  failureRetryable?: boolean | null;
  failureRequiresReconciliation?: boolean | null;
  payloadJson?: string | null;
  jobLogicalRevision?: number | null;
  dispatchStateLogicalRevision?: number | null;
}

export interface QueueChangeFeed {
  afterSequence: number;
  nextSequence: number;
  hasMore: boolean;
  events: QueueEventEnvelope[];
  /**
   * True only when the server returned 410 Gone because the requested cursor is
   * older than the retention window for queue change events. Callers must treat
   * this as an authoritative "resynchronize" signal, not a silent gap.
   */
  expired?: boolean;
  /** Present when `expired` is true — the sequence a fresh cursor should resume from. */
  currentSequence?: number;
}

export interface QueueSubscriptionResources {
  printerIds: string[];
  jobIds: string[];
  projectIds: string[];
}

/**
 * Current outbox watermark (highest committed sequence) used to seed a fresh
 * client's change-feed cursor without replaying the entire QueueDispatchOutbox
 * history on every page load (issue #1727).
 */
export interface QueueChangeWatermark {
  latestSequence: number;
}

/**
 * Queue overview DTO - provides printer availability and queue status
 * Used for displaying available printers when queueing a print job
 */
export interface QueueOverviewDto {
  printerId: string;
  printerName: string;
  printerModel: string;
  /** Slicer-specific model names that map to this printer's model (e.g., "COREONEL", "MK4IS") */
  modelAliases?: string[];
  isAvailable: boolean;
  queuedJobsCount: number;
  currentJobId?: string;
  currentJobName?: string;
  estimatedCompletionTime?: string;
  nozzleDiameter?: number;
  supportedMaterials?: string[];
}

// API response types
export interface ApiResponse<T> {
  data: T;
  success: boolean;
  message?: string;
}

export interface PagedResponse<T> {
  items: T[];
  totalCount: number;
  page: number;
  pageSize: number;
  totalPages: number;
}

// Error response
export interface ApiError {
  message: string;
  details?: string;
  statusCode: number;
  /**
   * Raw response body preserved from `AxiosError.response.data`. Carries
   * canonical `application/problem+json` and structured conflict payloads
   * (for example, `{ code, detail }` or revision details) that the flattened
   * `message`/`details` fields cannot represent. Optional so existing
   * consumers are unaffected.
   */
  data?: unknown;
  /** True when the underlying error was an axios error. */
  isAxiosError?: boolean;
  /** True when the request was abandoned by the client-side timeout. */
  isTimeout?: boolean;
}

export interface SetupBootstrapResponse {
  baseUrl: string;
}

// Authentication types
export interface LoginRequest {
  // Accept either `username` (legacy) or `usernameOrEmail` (backend contract)
  username?: string;
  usernameOrEmail?: string;
  password: string;
  rememberMe?: boolean;
}

export interface RegisterRequest {
  username: string;
  email: string;
  password: string;
  firstName?: string;
  lastName?: string;
}

export interface AuthenticationResult {
  success: boolean;
  token?: string;
  expires?: string;
  refreshToken?: string;
  refreshTokenExpires?: string;
  expiresAt?: string;
  user?: UserDto;
  error?: string;
}

export interface UserDto {
  id: string;
  username: string;
  email: string;
  firstName?: string;
  lastName?: string;
  isActive: boolean;
  emailConfirmed: boolean;
  lastLogin?: Date;
  createdAt: Date;
  roles: string[];
  permissions: string[];
}

export interface ForgotPasswordRequest {
  email: string;
}

export interface ForgotPasswordResponse {
  success: boolean;
  message: string;
}

export interface ResetPasswordRequest {
  token: string;
  email: string;
  newPassword: string;
  confirmPassword: string;
}

export interface ResetPasswordResponse {
  success: boolean;
  message: string;
}

export interface ChangePasswordRequest {
  currentPassword: string;
  newPassword: string;
  confirmNewPassword: string;
}

export interface DiscoveredPrinterDto {
  ipAddress: string;
  backendPort?: number | null;
  frontendPort?: number | null;
  serverUrl: string;
  backend: PrinterBackend;
  name: string;
  manufacturer?: string;
  model?: string;
  firmware?: string;
  version?: string;
  cameraStreamUrl?: string | null;
  cameraSnapshotUrl?: string | null;
}

// Network discovery settings
export interface NetworkDiscoverySettingsDto {
  networkRanges: string[];
  timeoutMs: number;
  maxConcurrentScans: number;
  ports: number[];
  backends?: PrinterBackend[];
}

// Discovery streaming types
export enum DiscoveryStatus {
  Starting = "Starting",
  Scanning = "Scanning",
  Completed = "Completed",
  Cancelled = "Cancelled",
  Error = "Error",
}

export interface StartDiscoveryRequest {
  backends?: PrinterBackend[];
}

export interface RegisterDiscoveredPrinterRequest {
  discoveryId: string;
  manufacturerId?: string;
  modelId?: string;
  newManufacturerName?: string;
  newModelName?: string;
}

export interface DiscoveryProgressDto {
  sessionId: string;
  totalIps: number;
  scannedIps: number;
  printersFound: number;
  printersExcluded: number;
  progressPercentage: number;
  status: DiscoveryStatus;
  message?: string;
  autoDetectedNetworks?: boolean;
}

export interface DiscoveredPrinterSummaryDto {
  discoveryId: string;
  name: string;
  backend: PrinterBackend;
  manufacturer?: string;
  model?: string;
  discoveredAt: string;
  isReachable: boolean;
}

export interface DiscoveryPrinterFoundDto {
  sessionId: string;
  printer: DiscoveredPrinterSummaryDto;
}

export interface DiscoveryCompletedDto {
  sessionId: string;
  totalPrintersFound: number;
  totalPrintersExcluded: number;
  duration: string;
  wasCancelled?: boolean;
  autoDetectedNetworks?: boolean;
}

// Dispatch upload progress (SignalR)
export interface DispatchUploadProgressDto {
  jobId: string;
  attemptId: string;
  attemptNumber: number;
  sequence: number;
  jobRevision?: string | null;
  dispatchStateRevision?: string | null;
  printerId: string;
  fileName: string;
  bytesSent: number;
  totalBytes: number;
  percentage: number;
  isCompleted: boolean;
  isFailed?: boolean;
  /** Current stage of the upload-and-print workflow. */
  stage?: string;
  /** Error message when isFailed is true. */
  errorMessage?: string;
}

// Printer control types
export interface MoveRequest {
  x?: number;
  y?: number;
  z?: number;
  f?: number;
}

export interface CommandResult {
  success: boolean;
  error?: string;
  message?: string;
  warningCode?: string;
  printerName?: string;
  /**
   * `backend_control_rejected`: the printer proved it refused the command (nothing applied).
   * `backend_control_partially_applied`: an earlier step was applied before a later one was refused.
   * Compare for equality; a non-null code does not by itself mean nothing was applied.
   */
  errorCode?: string;
}

export interface ActiveJobCommandResult extends CommandResult {
  jobId: string;
  status: 'accepted';
  code: 'accepted';
}

/** A point on the build plate, in printer millimetres. */
export interface PrintJobPointDto {
  x: number;
  y: number;
}

export interface PrintJobObjectDto {
  name: string;
  isExcluded: boolean;
  isCurrent: boolean;
  /** Object centre on the plate, when the printer reports it. */
  center?: PrintJobPointDto | null;
  /** Object outline (3+ points), when the printer reports it. */
  polygon?: PrintJobPointDto[] | null;
}

export type PrintJobPlateAreaSource = 'PrintableArea' | 'BuildVolume';

/** Trusted plate outline; absent when the map must be fitted to the objects. */
export interface PrintJobPlateAreaDto {
  source: PrintJobPlateAreaSource;
  polygon: PrintJobPointDto[];
}

export interface PrintObjectRun {
  jobName?: string | null;
  runId?: string | null;
  jobStartTime?: number | null;
}

export interface PrintJobObjectListDto extends PrintObjectRun {
  printerId: string;
  objects: PrintJobObjectDto[];
  printableArea?: PrintJobPlateAreaDto | null;
}

export interface ExcludePrintJobObjectRequest extends PrintObjectRun {
  name: string;
}

// Failure detail for an individual file during multi-upload.
export interface MultiUploadFailure {
  fileName: string;
  error: string;
}

// Response for multi-file upload endpoint.
export interface MultiUploadResponse {
  created: GcodeLibraryFile[];
  failed: MultiUploadFailure[];
  succeededCount: number;
  failedCount: number;
}

// Printer History Types
export interface HistoryListResponse {
  count: number;
  jobs: HistoryJob[];
}

export interface HistoryJob {
  jobId: string;
  exists: boolean;
  endTime?: number;
  filamentUsed: number;
  filename: string;
  metadata: Record<string, unknown>;
  printDuration: number;
  status: string;
  startTime: number;
  totalDuration: number;
  user: string;
  auxiliaryData?: AuxiliaryData[];
  thumbnailUrl?: string;
}

export interface AuxiliaryData {
  provider: string;
  name: string;
  value: unknown;
  description: string;
  units?: string;
}

export interface HistoryTotals {
  jobTotals: JobTotals;
  auxiliaryTotals?: AuxiliaryTotals[];
}

export interface JobTotals {
  totalJobs: number;
  totalPrintTime: number;
  totalFilament: number;
  longestJob: number;
  longestPrint: number;
}

export interface AuxiliaryTotals {
  provider: string;
  name: string;
  totalValue: number;
  description: string;
  units?: string;
}

// File Consistency Types
export enum FileHealthStatus {
  Unknown = 'Unknown',
  Healthy = 'Healthy',
  Missing = 'Missing',
  Corrupted = 'Corrupted',
  Inaccessible = 'Inaccessible',
}

export enum FileAuditType {
  Model3D = 'Model3D',
  GcodeFile = 'GcodeFile',
  OrphanedFiles = 'OrphanedFiles',
  FullAudit = 'FullAudit',
}

export interface FileHealthSummaryDto {
  totalModel3DFiles: number;
  model3DHealthy: number;
  model3DMissing: number;
  model3DCorrupted: number;
  totalGcodeFiles: number;
  gcodeHealthy: number;
  gcodeMissing: number;
  gcodeCorrupted: number;
  lastHealthyAuditDate?: string;
  overallHealthPercentage: number;
}

export interface FileHealthAuditDto {
  auditId: string;
  auditDate: string;
  auditType: FileAuditType;
  filesChecked: number;
  validCount: number;
  missingCount: number;
  corruptedCount: number;
  orphanedCount: number;
  hasIssues: boolean;
  summaryMessage: string;
  missingFileIds?: string[];
  corruptedFileIds?: string[];
  orphanedPaths?: string[];
}

export interface FileIssuesSummaryDto {
  missingFiles: Array<{
    id: string;
    fileName: string;
    fileType: string;
    lastHealthCheckDate?: string;
  }>;
  corruptedFiles: Array<{
    id: string;
    fileName: string;
    fileType: string;
    lastVerificationResult?: string;
  }>;
  inaccessibleFiles: Array<{
    id: string;
    fileName: string;
    fileType: string;
    lastHealthCheckDate?: string;
  }>;
  totalIssues: number;
}

export interface FileHealthDetailDto {
  fileId: string;
  fileName: string;
  fileType: string; // "Model3D" or "GcodeFile"
  filePath?: string;
  fileSize?: number;
  currentHealthStatus: FileHealthStatus;
  lastHealthCheckDate?: string;
  lastVerificationResult?: string;
  verificationHistory: Array<{
    date: string;
    status: FileHealthStatus;
    details?: string;
  }>;
}

// GCode Upload Progress - emitted via SignalR during multi-file uploads
export interface GcodeUploadFailureSummary {
  fileName: string;
  error: string;
}

export interface GcodeUploadProgressDto {
  sessionId: string;
  totalFiles: number;
  processedCount: number;
  currentFileName?: string | null;
  successfulFiles?: string[] | null;
  failedFiles?: GcodeUploadFailureSummary[] | null;
  errorMessage?: string | null;
}

// ============= PRINT QUEUE TYPES =============

export interface QueuedPrintJobDto {
  id: string;
  /** Set when a History rerun retry returned the copy an earlier attempt already queued. */
  replayedExistingCopy?: boolean;
  rowVersion?: string | null;
  name: string;
  gcodeFileId?: string | null;
  fileName?: string; // Original G-code filename for display
  assignedPrinterId?: string;
  jobKind?: 'Standard' | 'FilamentCalibration';
  calibrationProjectId?: string | null;
  status: string;
  priority: PrintJobPriority;
  queuePosition: number;
  requiredNozzleDiameter?: number;
  requiredMaterialType?: string;
  requiredCapabilities?: string[];
  estimatedPrintTimeSeconds?: number;
  estimatedFilamentUsageGrams?: number;
  actualStartTimeUtc?: string;
  actualEndTimeUtc?: string;
  actualPrintTimeSeconds?: number;
  actualFilamentUsageGrams?: number;
  failureReason?: string;
  createdAtUtc: string;
  updatedAtUtc: string;
  queuedAtUtc: string;
  deadlineAtUtc?: string;
  wasSeededFromHistory?: boolean;
  notes?: string;
  tags?: string[];
  projectId?: string;
  projectName?: string;
  /** Spoolman filament ID */
  spoolmanFilamentId?: number;
  /** Filament name from Spoolman */
  filamentName?: string;
  /** Filament vendor from Spoolman */
  filamentVendor?: string;
  /** Filament color hex from Spoolman */
  filamentColor?: string;
  /** Number of copies to print */
  copies: number;
  /** Number of copies completed so far */
  completedCopies: number;
  /** Remaining copies (copies - completedCopies) */
  remainingCopies: number;
  /** Link to project file this job was created from */
  projectFileId?: string;
  /** Estimated cost of the print job */
  estimatedCost?: number;
  /** Actual cost of the print job */
  actualCost?: number;
  /** URL to the G-code file thumbnail image */
  thumbnailUrl?: string;
  /** Per-toolhead filament usage tracking */
  toolheadUsages?: PrintJobToolheadUsage[];
  dispatchResult?: DispatchAttemptResultDto | null;
  /**
   * Dispatcher-derived printer compatibility (issue #3280). Present only for
   * unassigned `Queued` jobs on the queue list and job-detail endpoints.
   */
  compatibility?: PrinterCompatibilitySummaryDto | null;
}

/** Job constraints the dispatcher evaluated for a compatibility summary. */
export interface PrinterCompatibilityBasisDto {
  requiredMaterial?: string | null;
  requiredNozzleDiameter?: number | null;
  requiresEnclosure: boolean;
  requiresHardenedNozzle: boolean;
  printerGroupId?: string | null;
  /** Always false today: dispatch treats build-volume fit as a soft preference. */
  buildVolumeEnforced: boolean;
}

/** Count of printers eliminated by one dispatch constraint (e.g. `MaterialMatch`). */
export interface PrinterCompatibilityExclusionDto {
  constraint: string;
  printerCount: number;
}

/** Authoritative printer-compatibility summary for an unassigned queued job (issue #3280). */
export interface PrinterCompatibilitySummaryDto {
  /** Enabled printers the dispatcher evaluated. */
  evaluatedPrinterCount: number;
  /** Printers passing every hard dispatch constraint except transient availability. */
  compatiblePrinterCount: number;
  /** Compatible printers auto-dispatch would accept now (available and at/above the minimum score threshold). */
  readyPrinterCount: number;
  basis: PrinterCompatibilityBasisDto;
  excludedBy: PrinterCompatibilityExclusionDto[];
}

export type MoveQueuedJobPositionRequest =
  | {
      beforeJobId: string;
      beforeJobETag: string;
      afterJobId?: never;
      afterJobETag?: never;
    }
  | {
      afterJobId: string;
      afterJobETag: string;
      beforeJobId?: never;
      beforeJobETag?: never;
    };

export interface QueueGcodeFileMetaDto {
  id: string;
  name: string; // Original filename for display
  fileName: string; // GUID-based filename on disk
  fileSizeBytes: number;
  materialType?: string;
  nozzleDiameter?: number;
  estimatedPrintTimeSeconds?: number;
  estimatedFilamentUsageGrams?: number;
  createdAtUtc: string;
  thumbnailUrl?: string;
}

export interface QueuePrinterMetaDto {
  id: string;
  rowVersion?: string | null;
  name: string;
  modelName: string;
  status: string;
  isOnline: boolean;
}

export interface QueuedPrintJobWithFileMetaDto {
  job: QueuedPrintJobDto;
  hasPendingBedClear?: boolean;
  gcodeFile?: QueueGcodeFileMetaDto;
  assignedPrinter?: QueuePrinterMetaDto;
  dispatchStateRowVersion?: string | null;
  estimatedStartTime?: string;
  estimatedCompletionTime?: string;
}

/**
 * Compact per-printer queue summary from the batched fleet endpoint
 * (`GET /api/job-queue-analytics/printer-summaries`, #1146 item 9). Replaces
 * the N per-printer `GET /api/job-queue-analytics/printer/{id}` calls the
 * compact printer grid previously made only to derive the "X of Y" queue
 * label. `printingPosition` is the 1-based position of the printing job
 * among this printer's active (queued or printing) jobs, ordered the same
 * way as the queue itself (priority desc, queued-time asc, id asc); it is
 * `null` when nothing is currently printing. Printers with no active job are
 * simply absent from the response — there is no "zero" entry.
 */
export interface PrinterQueueSummaryDto {
  printerId: string;
  queuedCount: number;
  printingCount: number;
  printingPosition: number | null;
}

export type DispatchAttemptOutcome =
  | 'Accepted'
  | 'Rejected'
  | 'FailedBeforeStart'
  | 'Unknown'
  | 'InProgress'
  | 'OperatorRecovered';

export interface DispatchAttemptResultDto {
  attemptId?: string | null;
  attemptNumber?: number | null;
  outcome: DispatchAttemptOutcome;
  backendAcceptedAtUtc?: string | null;
  errorCode?: string | null;
  errorDetail?: string | null;
  isRetryable: boolean;
  requiresReconciliation: boolean;
  jobRevision?: string | null;
  dispatchStateRevision?: string | null;
}

export type DispatchClientResult =
  | {
      kind: 'accepted' | 'reconciliation';
      httpStatus: 200 | 202;
      job: QueuedPrintJobDto;
      dispatch: DispatchAttemptResultDto;
    }
  | {
      kind: 'conflict' | 'stale' | 'unavailable';
      /** 400 is a typed dispatch-claim denial (e.g. printer_busy_telemetry). */
      httpStatus: 400 | 409 | 412 | 503;
      errorCode: string;
      detail?: string;
      /** Telemetry state observed by the backend when a telemetry gate denied dispatch. */
      observedPrinterState?: string;
      /** The previous job holding this printer, never the job that just failed to start. */
      recovery?: DispatchReconciliationRequiredError;
      job?: QueuedPrintJobDto;
    };

export interface QueueStatsDto {
  totalQueued: number;
  totalPrinting: number;
  totalPaused: number;
  averageWaitTimeMinutes: number;
  estimatedQueueCompletionUtc?: string;
  staffedCompletionUtc?: string;
  assumptions: QueuePlanningAssumptionsDto;
  byModel: Record<string, QueuePrinterModelStatsDto>;
}

export interface QueuePlanningAssumptionsDto {
  workdayStartHourUtc: number;
  workdayEndHourUtc: number;
  bedClearMinutes: number;
}
export interface QueuePrinterModelStatsDto {
  modelName: string;
  totalQueued: number;
  currentlyPrinting: number;
  oldestQueuedAtUtc?: string;
  averageQueueWaitMinutes: number;
}

export interface QueueHistoryPageDto {
  entries: QueueHistoryEntryDto[];
  totalCount: number;
  currentPage: number;
  pageSize: number;
  stats: QueueHistoryStatsDto;
}

export interface QueueHistoryStatsDto {
  totalCompleted: number;
  totalFailed: number;
  totalCancelled: number;
  successRate: number;
  averageDurationMinutes: number;
  totalPrintTimeMinutes: number;
}

export interface HistoryRerunIdentity {
  readonly fileVersion: string;
  readonly printerVersion: string;
}

export interface QueueHistoryEntryDto {
  id: string;
  /** Opaque file and printer selection, independent of edits to the job. */
  rerunIdentity?: HistoryRerunIdentity | null;
  jobName: string;
  printerName: string;
  status: string;
  completionPercentage: number;
  startedAtUtc: string;
  completedAtUtc?: string;
  actualPrintTimeSeconds: number;
  failureReason?: string;
  toolheadUsages?: PrintJobToolheadUsage[];
  /**
   * UTC timestamp when the completed job was harvested into printed-part stock
   * (#722/#741). Null when unharvested.
   */
  harvestedAt?: string | null;
}

export interface TimelineEventDto {
  jobId: string;
  jobName: string;
  printerName: string;
  state: string;
  enteredAtUtc: string;
  exitedAtUtc?: string;
  durationSeconds?: number;
  estimatedDurationSeconds?: number;
  variancePercent?: number;
}

export interface StateTransitionDto {
  fromState: string;
  toState: string;
  transitionedAtUtc: string;
  durationInStateSeconds?: number;
  notes?: string;
}

export interface JobStateHistoryDto {
  jobId: string;
  jobName: string;
  transitions: StateTransitionDto[];
  totalDurationSeconds?: number;
  estimatedDurationSeconds?: number;
  variancePercent?: number;
}

export interface DurationStatsDto {
  printerId: string;
  printerName: string;
  totalJobs: number;
  averageEstimatedSeconds?: number;
  averageActualSeconds?: number;
  accuracyPercent?: number;
  variancePercent?: number;
  minActualSeconds?: number;
  maxActualSeconds?: number;
}

export interface DurationAnalyticsDto {
  totalJobs: number;
  averageEstimatedSeconds?: number;
  averageActualSeconds?: number;
  overallAccuracyPercent?: number;
  overallVariancePercent?: number;
  byPrinter: Record<string, DurationStatsDto>;
  topPerformers: DurationStatsDto[];
  needsAttention: DurationStatsDto[];
}

export interface EnqueueQueueJobRequest {
  gcodeFileId: string;
  priority?: number;
  assignedPrinterId?: string;
  requiredNozzleDiameter?: number;
  requiredMaterialType?: string;
}

export interface UpdateQueueJobRequest {
  priority?: number;
  assignedPrinterId?: string;
  status?: string;
  failureReason?: string;
}

export interface MoveQueuedJobRequest {
  beforeJobId?: string;
  beforeJobETag?: string;
  afterJobId?: string;
  afterJobETag?: string;
}

export interface BulkCancelQueueJobsRequest {
  jobIds: string[];
}

export interface QueueBulkOperationResultDto {
  totalRequested: number;
  successfulCount: number;
  failedCount: number;
  failures: QueueOperationFailureDto[];
  warnings?: Array<{ itemId: string; warningCode: string; message: string }>;
  completedAtUtc: string;
}

export interface QueueOperationFailureDto {
  itemId: string;
  errorMessage: string;
  errorCode?: string;
}

// Background Service Status Types
export interface BackgroundServiceStatus {
  serviceId: string;
  displayName: string;
  description?: string;
  category?: string;
  icon?: string;
  isRunning: boolean;
  isEnabled: boolean;
  lastRunTime?: string;
  nextRunTime?: string;
  lastError?: string;
  lastErrorTime?: string;
  successfulRuns: number;
  failedRuns: number;
  intervalSeconds?: number;
}

export interface CategorySummary {
  total: number;
  running: number;
  withErrors: number;
}

export interface BackgroundServicesSummary {
  totalServices: number;
  runningServices: number;
  enabledServices: number;
  disabledServices: number;
  servicesWithErrors: number;
  byCategory: Record<string, CategorySummary>;
}

// Camera Types - for standalone webcam management

export enum CameraSource {
  Standalone = 'Standalone',
  Moonraker = 'Moonraker',
  PrusaLink = 'PrusaLink',
  OctoPrint = 'OctoPrint',
  SDCP = 'SDCP',
  FlashForge = 'FlashForge',
}

export enum CameraType {
  General = 'General',
  Bed = 'Bed',
  Nozzle = 'Nozzle',
  Wide = 'Wide',
  Timelapse = 'Timelapse',
}

export enum CameraHealthStatus {
  Unknown = 'Unknown',
  Healthy = 'Healthy',
  Degraded = 'Degraded',
  Unhealthy = 'Unhealthy',
}

export interface CameraDto {
  id: string;
  name: string;
  description?: string;
  streamConfigured: boolean;
  snapshotConfigured: boolean;
  accessMode?: CameraAccessMode;
  streamFormat?: CameraStreamFormat;
  snapshotStrategy?: CameraSnapshotStrategy;
  isEnabled: boolean;
  sortOrder: number;
  location?: string;
  createdAt: string;
  updatedAt?: string;
  isStandalone: boolean;
  /** Primary linked printer (compatibility; prefer printerIds/printers). */
  printerId?: string;
  printerName?: string;
  /** All linked printer ids, primary first. */
  printerIds: string[];
  /** Linked printers, primary first. */
  printers: CameraPrinterSummary[];
  /** Explicit location (only meaningful when the camera is not linked to exactly one printer). */
  locationId?: string | null;
  /** Location derived from the single linked printer, or the explicit locationId otherwise. */
  effectiveLocationId?: string | null;
  effectiveLocationName?: string | null;
  /** True when exactly one printer is linked and the location is derived from it. */
  isLocationDerived: boolean;
  /** True once a user edited an auto-discovered camera; sync no longer overwrites it. */
  userModified: boolean;
  source: CameraSource;
  cameraType: CameraType;
  healthStatus: CameraHealthStatus;
  lastHealthCheck?: string;
}

export type BedClearDetectorVerdict = 'Unknown' | 'Clear' | 'Occupied';
export type BedClearGroundTruth = 'Clear' | 'Occupied';
export type BedClearEvaluationState = 'Pending' | 'Processing' | 'Complete';

export interface BedClearEvaluationDto {
  id: string;
  printerId: string;
  cameraId?: string | null;
  printJobId?: string | null;
  bedTypeId?: string | null;
  sourceAcknowledgementId?: string | null;
  acknowledgedBySubject: string;
  acknowledgedAtUtc: string;
  capturedAtUtc?: string | null;
  isReferenceEligible: boolean;
  toolheadX?: number | null;
  toolheadY?: number | null;
  toolheadZ?: number | null;
  state: BedClearEvaluationState;
  verdict: BedClearDetectorVerdict;
  score?: number | null;
  reasonCode?: string | null;
  groundTruth?: BedClearGroundTruth | null;
  groundTruthBySubject?: string | null;
  groundTruthAtUtc?: string | null;
  isActiveReference: boolean;
  hasImage: boolean;
}

export interface BedClearDetectorMetricsDto {
  sampleCount: number;
  independentlyLabeledCount: number;
  agreementRate?: number | null;
  independentlyLabeledOccupiedCount: number;
  falseClearCount: number;
  falseClearRate?: number | null;
}

export interface CameraPrinterSummary {
  id: string;
  name: string;
  isPrimary: boolean;
}

/** Optional filters for GET /api/cameras, /api/cameras/enabled and /api/cameras/display. */
export interface CameraListFilter {
  printerId?: string;
  /** Matches the camera's effective location. */
  locationId?: string;
}

export interface LinkCameraPrinterRequest {
  isPrimary?: boolean;
}

export type CameraPrinterRemovalResult = 'Unlinked' | 'Deleted';

export interface RemoveCameraFromPrinterResponse {
  result: CameraPrinterRemovalResult;
}

export interface CreateCameraDto {
  name: string;
  description?: string;
  streamUrl?: string;
  snapshotUrl?: string;
  isEnabled?: boolean;
  sortOrder?: number;
  location?: string;
  printerId?: string;
  /** Linked printers; the first entry becomes primary unless isPrimary=false. Replaces the link set on update. */
  printerIds?: string[];
  isPrimary?: boolean;
  /** Ignored (and cleared) when exactly one printer is linked. */
  locationId?: string | null;
  source?: CameraSource;
  cameraType?: CameraType;
}

export interface CameraConfigDto {
  id: string;
  streamUrl: string | null;
  snapshotUrl: string | null;
  streamUrlHasCredentials: boolean;
  snapshotUrlHasCredentials: boolean;
}

export interface UpdateCameraDto {
  name?: string;
  description?: string;
  streamUrl?: string;
  snapshotUrl?: string;
  isEnabled?: boolean;
  sortOrder?: number;
  location?: string;
  printerId?: string | null;
  /** Ordered link edits relative to originalPrinterIds. A concurrent printer can stay first; use representativePrinterId to choose explicitly. */
  printerIds?: string[];
  /** Ordered visible links when editing began. With printerIds, saves only changes from this list. */
  originalPrinterIds?: string[];
  /** Explicit representative selection; must be included in printerIds. Omit to preserve current/concurrent intent. */
  representativePrinterId?: string;
  isPrimary?: boolean;
  /** Ignored (and cleared) when exactly one printer is linked. */
  locationId?: string | null;
  /** Explicitly clears locationId (when not derived from a single printer). */
  clearLocationId?: boolean;
  source?: CameraSource;
  cameraType?: CameraType;
}

export interface DetectCameraEndpointsRequest {
  printerId: string;
}

export interface DetectCameraEndpointsResponse {
  streamUrl?: string;
  snapshotUrl?: string;
  source?: CameraSource;
  cameraType?: CameraType;
  message?: string;
}

export interface ToggleCameraDto {
  isEnabled: boolean;
}

// Combined camera view - shows both standalone and printer-attached cameras
export interface DisplayCameraDto {
  id: string;
  name: string;
  description?: string;
  streamUrl?: string;
  snapshotUrl?: string;
  accessMode?: CameraAccessMode;
  streamFormat?: CameraStreamFormat;
  snapshotStrategy?: CameraSnapshotStrategy;
  isEnabled: boolean;
  sortOrder: number;
  location?: string;
  isStandalone: boolean;
  /** Primary linked printer (compatibility; prefer printerIds/printers). */
  printerId?: string;
  printerName?: string;
  /** All linked printer ids, primary first. */
  printerIds: string[];
  /** Linked printers, primary first. */
  printers: CameraPrinterSummary[];
  /** Explicit location (only meaningful when the camera is not linked to exactly one printer). */
  locationId?: string | null;
  /** Location derived from the single linked printer, or the explicit locationId otherwise. */
  effectiveLocationId?: string | null;
  effectiveLocationName?: string | null;
  /** True when exactly one printer is linked and the location is derived from it. */
  isLocationDerived: boolean;
  printerState?: string;
  isPrinterOnline?: boolean;
  source: CameraSource;
  cameraType: CameraType;
  healthStatus: CameraHealthStatus;
  lastHealthCheck?: string;
  healthMessage?: string;
}

// ============== Print Project Types ==============

/**
 * Status of a print project
 */
export enum PrintProjectStatus {
  Open = 'Open',
  InProgress = 'InProgress',
  Completed = 'Completed',
  Cancelled = 'Cancelled',
  OnHold = 'OnHold'
}

/**
 * Color requirement for a file in a project
 */
export enum PrintColorRequirement {
  Base = 'Base',
  Accent = 'Accent',
  Custom = 'Custom'
}

/**
 * Status of a file within a project
 */
export enum PrintProjectFileStatus {
  Pending = 'Pending',
  Printing = 'Printing',
  Completed = 'Completed',
  Skipped = 'Skipped'
}

/**
 * Summary DTO for displaying projects in lists
 */
export interface PrintProjectListDto {
  id: string;
  name: string;
  description?: string;
  status: PrintProjectStatus;
  priority: number;
  dueDate?: string;
  totalFiles: number;
  completedFiles: number;
  totalPrints: number;
  completedPrints: number;
  estimatedTotalCost?: number | null;
  completedCost?: number | null;
  createdAt: string;
  completedAt?: string;
  progressPercent: number;
}

/**
 * Detailed DTO for single project view with all files
 */
export interface PrintProjectDetailDto {
  id: string;
  name: string;
  description?: string;
  status: PrintProjectStatus;
  priority: number;
  dueDate?: string;
  notes?: string;
  createdAt: string;
  updatedAt: string;
  completedAt?: string;
  files: PrintProjectFileDto[];
  totalPrints: number;
  completedPrints: number;
  progressPercent: number;
  estimatedTotalCost?: number | null;
  completedCost?: number | null;
}

/**
 * DTO for a file within a project
 */
export interface PrintProjectFileDto {
  id: string;
  gcodeFileId: string;
  fileName: string;
  thumbnailUrl?: string;
  spoolmanFilamentId?: number | null;
  materialRequirement?: string;
  printCount: number;
  printedCount: number;
  status: PrintProjectFileStatus;
  sortOrder: number;
  notes?: string;
  lastPrintedAt?: string;
  lastPrintJobId?: string;
  isComplete: boolean;
  remainingPrints: number;
  // Gcode metadata for time/material estimation
  estimatedPrintTimeMinutes?: number | null;
  estimatedFilamentLengthMm?: number | null;
  estimatedFilamentWeightG?: number | null;
  requiredMaterial?: string | null;
  requiredNozzleDiameter?: number | null;
  extractedPrinterModelName?: string | null;
  remainingPrintTimeMinutes?: number | null;
  estimatedCostPerCopy?: number | null;
  estimatedFileCost?: number | null;
  plateIndex?: number | null;
  plateName?: string | null;
}

/**
 * Request to create a new print project
 */
export interface CreatePrintProjectRequest {
  name: string;
  description?: string;
  priority?: number;
  dueDate?: string;
  notes?: string;
  files?: AddFileToProjectRequest[];
}

/**
 * Request to update an existing print project
 */
export interface UpdatePrintProjectRequest {
  name?: string;
  description?: string;
  status?: PrintProjectStatus;
  priority?: number;
  dueDate?: string;
  notes?: string;
}

/**
 * Request to add a file to a project
 */
export interface AddFileToProjectRequest {
  gcodeFileId: string;
  spoolmanFilamentId?: number | null;
  materialRequirement?: string;
  printCount?: number;
  notes?: string;
  plateIndex?: number | null;
  plateName?: string | null;
}

/**
 * Request to update a file within a project
 */
export interface UpdateProjectFileRequest {
  spoolmanFilamentId?: number | null;
  materialRequirement?: string;
  printCount?: number;
  printedCount?: number;
  status?: PrintProjectFileStatus;
  sortOrder?: number;
  notes?: string;
  plateIndex?: number | null;
  plateName?: string | null;
}

/**
 * Progress summary for a project
 */
export interface PrintProjectProgressDto {
  projectId: string;
  projectName: string;
  status: PrintProjectStatus;
  totalFiles: number;
  completedFiles: number;
  totalPrints: number;
  completedPrints: number;
  progressPercent: number;
  fileProgress: FileProgressDto[];
}

/**
 * Progress summary for a single file within a project
 */
export interface FileProgressDto {
  fileId: string;
  fileName: string;
  status: PrintProjectFileStatus;
  printCount: number;
  printedCount: number;
  isComplete: boolean;
}

/**
 * Request to queue all pending files from a project to the job queue
 */
export interface QueueProjectRequest {
  assignedPrinterId?: string | null;
  groupByMaterial?: boolean;
  groupByColor?: boolean;
  priority?: number;
}

/**
 * Result of queueing a project's files
 */
export interface QueueProjectResultDto {
  projectId: string;
  projectName: string;
  totalJobsQueued: number;
  totalPrintsQueued: number;
  estimatedTotalTimeMinutes?: number | null;
  queuedFiles: QueuedProjectFileDto[];
}

/**
 * A single file that was queued from a project
 */
export interface QueuedProjectFileDto {
  projectFileId: string;
  printJobId: string;
  fileName: string;
  materialType?: string | null;
  colorHex?: string | null;
  printCount: number;
  estimatedPrintTimeMinutes?: number | null;
  queueOrder: number;
}

// Print Project Templates
export interface PrintProjectTemplateListDto {
  id: string;
  name: string;
  description: string | null;
  category: string | null;
  fileCount: number;
  totalPrintCount: number;
  isSystemTemplate: boolean;
  sortOrder: number;
}

export interface PrintProjectTemplateDetailDto {
  id: string;
  name: string;
  description: string | null;
  category: string | null;
  defaultPriority: number;
  defaultNotes: string | null;
  isSystemTemplate: boolean;
  sortOrder: number;
  files: PrintProjectTemplateFileDto[];
  createdAt: string;
  updatedAt: string;
}

export interface PrintProjectTemplateFileDto {
  id: string;
  name: string;
  fileNamePattern: string | null;
  colorRequirement: PrintColorRequirement;
  materialRequirement: string | null;
  printCount: number;
  sortOrder: number;
  notes: string | null;
}

export interface CreatePrintProjectTemplateRequest {
  name: string;
  description?: string;
  category?: string;
  defaultPriority?: number;
  defaultNotes?: string;
  files?: CreateTemplateFileRequest[];
}

export interface CreateTemplateFileRequest {
  name: string;
  fileNamePattern?: string;
  colorRequirement?: PrintColorRequirement;
  materialRequirement?: string;
  printCount?: number;
  notes?: string;
}

/**
 * Spoolman spool (matches backend SpoolmanSpoolDto serialized with camelCase)
 */
export interface SpoolmanSpool {
  id: number;
  name: string;
  material: string;
  remainingWeightG?: number | null;
  colorHex?: string | null;
  inUse: boolean;
  filamentName?: string | null;
  vendor?: string | null;
  registeredAt?: string | null;
  firstUsedAt?: string | null;
  lastUsedAt?: string | null;
  initialWeightG?: number | null;
  usedWeightG?: number | null;
  spoolWeightG?: number | null;
  remainingLengthMm?: number | null;
  usedLengthMm?: number | null;
  location?: string | null;
  lotNumber?: string | null;
  archived?: boolean | null;
  usedPercent?: number | null;
  remainingPercent?: number | null;
  price?: number | null;
  comment?: string | null;
}

/** Distinct material, vendor, and location values across all spools. */
export interface SpoolFilterOptions {
  materials: string[];
  vendors: string[];
  locations: string[];
}

/** Distinct material and vendor values across all filament types. */
export interface FilamentFilterOptions {
  materials: string[];
  vendors: string[];
}

/**
 * Spoolman filament type/product definition (matches backend SpoolmanFilamentDto).
 * Represents the filament product class (e.g., "PolyTerra PLA Charcoal Black"),
 * not a physical spool instance.
 */
export interface SpoolmanFilament {
  id: number;
  name?: string | null;
  material?: string | null;
  colorHex?: string | null;
  vendor?: string | null;
  density?: number | null;
  diameter?: number | null;
  weight?: number | null;
  spoolWeight?: number | null;
  price?: number | null;
  settingsExtruderTemp?: number | null;
  settingsBedTemp?: number | null;
  articleNumber?: string | null;
  comment?: string | null;
  multiColorHexes?: string | null;
  externalId?: string | null;
}

/**
 * Spoolman vendor record.
 */
export interface SpoolmanVendor {
  id: number;
  name: string;
  externalId?: string | null;
}

/**
 * Spoolman material definition (e.g. PLA, PETG, ASA).
 */
export interface SpoolmanMaterial {
  id: number;
  name: string;
  density?: number | null;
  colorHex?: string | null;
}

/**
 * Request to bulk-update a set of filaments in Spoolman.
 * Only non-null/undefined fields are applied to each filament.
 */
export interface SpoolmanBulkUpdateFilamentsRequest {
  filamentIds: number[];
  vendorId?: number | null;
  material?: string | null;
  price?: number | null;
  settingsExtruderTemp?: number | null;
  settingsBedTemp?: number | null;
  comment?: string | null;
}

/**
 * Result of a bulk filament update.
 */
export interface SpoolmanBulkUpdateResult {
  updatedCount: number;
  errorCount: number;
  errors: string[];
}

/** Fresh references to review before permanently deleting a Spoolman filament. */
export interface SpoolmanFilamentDeletePreview {
  activeSpoolCount: number;
  archivedSpoolIds: number[];
}

/** Per-ID outcome of a local-library bulk delete (`DELETE /api/gcode-files` or `DELETE /api/3d-models`). */
export type BulkDeleteItemStatus =
  | 'Deleted'
  | 'DeletedCleanupIncomplete'
  | 'NotFound'
  | 'Blocked'
  | 'Failed'
  | 'Unknown';

export interface BulkDeleteItemResult {
  id: string;
  status: BulkDeleteItemStatus;
  /** Stable reason code such as `ActiveJobs` or `StorageFailed`; never a path or exception text. */
  reason?: string;
}

/** Response of `DELETE /api/gcode-files`; counts are over distinct requested IDs. */
export interface DeleteGcodeFilesResponse {
  deleted: number;
  totalRequested: number;
  results: BulkDeleteItemResult[];
}

/** Response of `DELETE /api/3d-models`; counts are over distinct requested IDs. */
export interface DeleteModel3dFilesResponse {
  deleted: number;
  errors: number;
  total: number;
  results: BulkDeleteItemResult[];
}

/**
 * Request to bulk-delete filaments from Spoolman.
 */
export interface SpoolmanBulkDeleteRequest {
  filamentIds: number[];
}

/**
 * Request to update (PATCH) a single filament in Spoolman.
 * Only non-null/undefined fields are applied.
 */
export interface SpoolmanUpdateFilamentRequest {
  name?: string | null;
  vendorId?: number | null;
  material?: string | null;
  density?: number | null;
  diameter?: number | null;
  weight?: number | null;
  spoolWeight?: number | null;
  settingsExtruderTemp?: number | null;
  settingsBedTemp?: number | null;
  colorHex?: string | null;
  externalId?: string | null;
  comment?: string | null;
  price?: number | null;
  articleNumber?: string | null;
  multiColorHexes?: string | null;
}

// ============ Spool CRUD Types ============

/**
 * Request to create or update (PATCH) a single spool in Spoolman.
 * Only non-null/undefined fields are applied.
 */
export interface SpoolmanUpdateSpoolRequest {
  filamentId?: number | null;
  remainingWeight?: number | null;
  initialWeight?: number | null;
  spoolWeight?: number | null;
  location?: string | null;
  lotNumber?: string | null;
  price?: number | null;
  comment?: string | null;
  archived?: boolean | null;
}

/** Alias for clarity: same shape as update but filamentId is required for create. */
export type SpoolmanCreateSpoolRequest = SpoolmanUpdateSpoolRequest;

/**
 * Request to bulk-update multiple spools in Spoolman.
 */
export interface SpoolmanBulkUpdateSpoolsRequest {
  spoolIds: number[];
  location?: string | null;
  lotNumber?: string | null;
  price?: number | null;
  comment?: string | null;
  archived?: boolean | null;
}

// ============ Connection Diagnostics Types ============

export type PrinterConnectionState = 'Connected' | 'Reconnecting' | 'Offline' | 'Degraded';

export interface ConnectionStateTransition {
  timestampUtc: string;
  fromState: PrinterConnectionState;
  toState: PrinterConnectionState;
  reason: string | null;
}

export interface PrinterConnectionHealthDto {
  printerId: string;
  printerName: string;
  backend: string;
  connectionState: PrinterConnectionState;
  lastConnectedUtc: string | null;
  lastDisconnectedUtc: string | null;
  reconnectAttempts: number;
  totalReconnects: number;
  consecutiveFailures: number;
  uptimePercent: number;
  connectionMode: string | null;
  recentTransitions: ConnectionStateTransition[];
}

export interface ConnectionDiagnosticsResponse {
  printers: PrinterConnectionHealthDto[];
  totalPrinters: number;
  connectedCount: number;
  reconnectingCount: number;
  offlineCount: number;
  degradedCount: number;
  timestampUtc: string;
}

// ============================================================================
// NFC Devices
// ============================================================================

export interface NfcDeviceDto {
  id: string;
  name: string;
  ipAddress?: string;
  printerId?: string;
  printerName?: string;
  firmwareVersion?: string;
  wifiRssi?: number;
  nfcReaderOk: boolean;
  freeHeap?: number;
  isOnline: boolean;
  lastHeartbeat?: string;
  lastScanAt?: string;
  lastScannedSpoolId?: number;
  createdAt: string;
  updatedAt?: string;
}

export interface CreateNfcDeviceDto {
  name: string;
  ipAddress?: string;
  printerId?: string;
  firmwareVersion?: string;
}

export interface UpdateNfcDeviceDto {
  name?: string;
  printerId?: string;
}

export interface NfcScanHistoryDto {
  id: string;
  nfcDeviceId: string;
  deviceName?: string;
  spoolId?: number;
  tagFormat: string;
  materialType?: string;
  brandName?: string;
  action?: string;
  scannedAt: string;
}

// Monitoring
export interface MonitoringServiceStatus {
  available: boolean;
  url?: string;
  error?: string;
}

export interface MonitoringStatusDto {
  grafana: MonitoringServiceStatus;
  jaeger: MonitoringServiceStatus;
  prometheus: MonitoringServiceStatus;
}


export interface FailureDetectionPrinterStatusDto {
  printerId: string;
  printerName: string;
  state: string;
  reason: string;
  isPrinting: boolean;
  jobName?: string;
  fileName?: string;
  detectionSource: string;
  detectionTarget?: string;
  snapshotUrl?: string;
  lastAnalyzedAt?: string;
  lastOutcome: string;
  lastConfidence?: number;
  lastFailureDetectedAt?: string;
  providers?: FailureDetectionProviderStatusDto[];
}

export interface FailureDetectionProviderStatusDto {
  provider: string;
  state: string;
  reason: string;
  lastAnalyzedAt?: string;
  lastOutcome: string;
  lastConfidence?: number;
  lastFailureDetectedAt?: string;
  analysisMode: string;
}

export interface FailureDetectionMonitorStatusDto {
  monitoringEnabled: boolean;
  confidenceThreshold: number;
  scanIntervalSeconds: number;
  configuredPrinterCount: number;
  activelyMonitoredPrinterCount: number;
  lastAnalyzedPrinterCount: number;
  lastFailureCount: number;
  lastScanStartedAt?: string;
  lastScanCompletedAt?: string;
  lastError?: string;
  printers: FailureDetectionPrinterStatusDto[];
}

export interface MonitoringMetricsSummaryDto {
  requestsPerSecond: number;
  apiCallsLast24h: number;
  topEndpointName: string;
  topEndpointRequestsPerSecond: number;
  errorRatePercent: number;
  clientErrorRatePercent: number;
  p95LatencyMs: number;
  p99LatencyMs: number;
  memoryUsageMb: number;
  activePrinters: number;
  printerSuccessRatePercent: number;
  fileOperationsLast24h: number;
  averageFileSizeMbLast24h: number;
  databaseOperationsLast24h: number;
  slicerJobsLast24h: number;
  slicerSuccessRatePercent: number;
  failureDetectionConfiguredPrinters: number;
  timestamp: string;
}

// ── Webhooks ──────────────────────────────────────────────────

export interface WebhookSubscription {
  id: string;
  name: string;
  url: string;
  hasSecret: boolean;
  eventTypes: string;
  isActive: boolean;
  consecutiveFailures: number;
  maxConsecutiveFailures: number;
  createdAt: string;
  lastDeliveryAt?: string;
  lastSuccessAt?: string;
}

export interface CreateWebhookDto {
  name: string;
  url: string;
  secret?: string;
  eventTypes?: string;
  isActive?: boolean;
  maxConsecutiveFailures?: number;
}

export interface UpdateWebhookDto {
  name?: string;
  url?: string;
  secret?: string;
  eventTypes?: string;
  isActive?: boolean;
  maxConsecutiveFailures?: number;
}

export interface WebhookDelivery {
  id: string;
  eventType: string;
  statusCode?: number;
  success: boolean;
  errorMessage?: string;
  attempt: number;
  durationMs?: number;
  createdAt: string;
}

// ── Dispatch recovery (indeterminate pre-start claims) ─────────

/** GET /api/dispatch/{printerId}/reconciliation resource. */
export interface DispatchReconciliation {
  printerId: string;
  printerName?: string | null;
  hasIndeterminateClaim: boolean;
  jobId?: string | null;
  jobName?: string | null;
  canMarkFinished?: boolean;
  dispatchAttemptId?: string | null;
  claimRevision?: number | null;
  claimAgeSeconds?: number | null;
  escalationLevel?: string | null;
  senderSettled?: boolean | null;
  /** The file the printer is printing when it matches this claim; offers the operator confirmation. */
  printingMatchFileName?: string | null;
  recoveryPermission: boolean;
}

/** POST /api/dispatch/{printerId}/reconciliation/confirm-started body. */
export interface DispatchConfirmStartedRequest {
  dispatchAttemptId: string;
  claimRevision: number;
  clientReportedAtUtc?: string;
}

/** GET reconciliation resource plus the state ETag required by recover. */
export interface DispatchReconciliationSnapshot {
  reconciliation: DispatchReconciliation;
  etag: string;
}

export interface DispatchRecoveryRequest {
  dispatchAttemptId: string;
  claimRevision: number;
  physicalCheckConfirmed: boolean;
  senderIsolationConfirmed?: boolean;
  completedPrintConfirmed?: boolean;
  note?: string;
  clientReportedAtUtc?: string;
}

/** 409 body returned by job cancel/abort while a dispatch claim awaits reconciliation. */
export interface DispatchReconciliationRequiredError {
  error: 'dispatch_reconciliation_required';
  detail: string;
  jobId: string;
  printerId: string;
  printerName: string | null;
  dispatchAttemptId: string;
}

// ── Auto-Dispatch ──────────────────────────────────────────────

export type AutoDispatchState = 'None' | 'PendingReady' | 'Ready';

export type AutoDispatchEffectiveState = AutoDispatchState | 'Starting' | 'Printing' | 'Paused';

export type StartBehavior = 'Manual' | 'AutoStart' | 'WaitForConfirmation';

export interface SetModelDispatchDefaultsRequest {
  defaultAutoDispatchState: AutoDispatchState;
  defaultStartBehavior?: StartBehavior;
}

export interface ApplyModelDefaultsResult {
  updatedCount: number;
  skippedCount: number;
}

export interface AutoDispatchStatus {
  printerId: string;
  enabled: boolean;
  state: AutoDispatchEffectiveState;
  queueDepth: number;
  printerName?: string;
  isReady?: boolean;
  currentJobName?: string;
  lastActivity?: string;
  bedPreConfirmed?: boolean;
  dispatchStateETag?: string | null;
  printerETag?: string | null;
  nextJobId?: string | null;
  nextJobName?: string | null;
  nextJobETag?: string | null;
  nextJobKind?: 'Standard' | 'FilamentCalibration' | null;
  nextJobPrinterConfigRevision?: number | null;
  readyGateChecks?: ReadyGateCheck[];
  attentionMessage?: string;
  attentionReason?: string;
  operatorAction?: string;
}

export interface AutoDispatchNextJob {
  id: string;
  name: string;
  estimatedFilamentUsageG?: number;
  requiredMaterialType?: string;
  estimatedPrintTime?: string;
  jobKind: 'Standard' | 'FilamentCalibration';
  jobETag?: string | null;
  expectedPrinterConfigRevision?: number | null;
}

export interface FilamentCheckResult {
  outcome?: 'Compatible' | 'Incompatible' | 'Unknown';
  sufficient: boolean;
  remainingWeightG?: number;
  requiredWeightG?: number;
  loadedMaterial?: string;
  requiredMaterial?: string;
  materialMismatch: boolean;
  message?: string;
}

export interface AutoDispatchReadyResult {
  status: AutoDispatchStatus;
  nextJob?: AutoDispatchNextJob;
  filamentCheck?: FilamentCheckResult;
  dispatchInitiated?: boolean;
  requiresFilamentOverride?: boolean;
  filamentOverrideApplied?: boolean;
  filamentCheckETag?: string | null;
  filamentCheckChanged?: boolean;
  dispatchOutcome?: 'Accepted' | 'Unknown' | 'Rejected' | 'FailedBeforeStart' | null;
  dispatchReconciliationPending?: boolean;
}

export type BedClearAcknowledgementResult =
  | {
      kind: 'accepted' | 'replayed';
      httpStatus: 200 | 202;
      jobETag?: string | null;
      dispatchStateETag?: string | null;
      message?: string;
    }
  | {
      kind: 'conflict' | 'stale' | 'incompatible' | 'unavailable';
      httpStatus: 409 | 412 | 422 | 503;
      errorCode: string;
      detail?: string;
    };

/**
 * Printer-level operator bed-clear confirmation (GET/POST /api/auto-dispatch/{printerId}/bed-clear).
 */
export interface PrinterBedClearStatus {
  printerId: string;
  confirmed: boolean;
  confirmationId?: string | null;
  confirmedAtUtc?: string | null;
  confirmedAfterPrintJobId?: string | null;
  dispatchInitiated: boolean;
}

// ── Printer Groups ──────────────────────────────────────────────

/**
 * Basic printer group DTO with printer count
 */
export interface PrinterGroup {
  id: string;
  name: string;
  description?: string;
  createdDate: string;
  updatedDate: string;
  printerCount: number;
}

/**
 * Detailed printer group DTO with assigned printers
 */
export interface PrinterGroupDetail {
  id: string;
  name: string;
  description?: string;
  createdDate: string;
  updatedDate: string;
  printers: PrinterGroupPrinter[];
}

/**
 * Printer DTO within a printer group
 */
export interface PrinterGroupPrinter {
  id: string;
  name: string;
  backend: PrinterBackend;
  isAvailable: boolean;
  inMaintenance: boolean;
}

/**
 * Request DTO for creating a printer group
 */
export interface CreatePrinterGroupRequest {
  name: string;
  description?: string;
}

/**
 * Request DTO for updating a printer group
 */
export interface UpdatePrinterGroupRequest {
  name: string;
  description?: string;
}

// ============ Printer Group Access Control ============

/**
 * Access levels for printer group operations.
 * Higher values imply all lower-level permissions.
 */
export enum PrinterGroupAccessLevel {
  View = 'View',
  Submit = 'Submit',
  Manage = 'Manage',
}

/**
 * A single access rule for a printer group
 */
export interface PrinterGroupAccessRule {
  id: string;
  roleId: string;
  roleName: string;
  accessLevel: PrinterGroupAccessLevel;
  createdDate: string;
}

/**
 * Request item for setting access rules
 */
export interface SetAccessRuleItem {
  roleId: string;
  accessLevel: PrinterGroupAccessLevel;
}

/**
 * Request DTO for setting access rules on a printer group
 */
export interface SetAccessRulesRequest {
  rules: SetAccessRuleItem[];
}

/**
 * A single resource:action permission grant/deny carried by a role (camelCase mirror of the
 * backend's PermissionDto).
 */
export interface PermissionDto {
  resource: string;
  action: string;
  granted: boolean;
}

/**
 * Role DTO for access control UI. `permissions` is the server-side source of truth for what a
 * role grants; consumers must derive behavior from this data rather than from `name` (#1456).
 */
export interface RoleDto {
  id: string;
  name: string;
  displayName: string;
  description?: string;
  isSystemRole: boolean;
  isActive: boolean;
  permissions?: PermissionDto[];
}

// ============ Role Management Types (#1455) ============
// Mirrors Farm.Infrastructure.Contracts.Roles.RoleSummaryDto / RoleDetailDto and
// Farm.Infrastructure.Dtos.{PermissionCatalogDto,RolePermissionsDto} exactly (camelCase).

/** Summary view of a role for list endpoints. `GET /api/admin/roles`. */
export interface RoleSummary {
  id: string;
  name: string;
  displayName: string;
  description?: string;
  isSystemRole: boolean;
  isActive: boolean;
  memberCount: number;
  /**
   * Count of stored grant rows. Undercounts real authority when `hasImplicitTotalAccess` is set —
   * that role stores one `{resource}:admin` row per resource yet effectively holds every finer
   * action too. Present total access instead of this number for such roles.
   */
  permissionCount: number;
  /**
   * True only for `farm_admin`, whose authority comes from a hard-coded role bypass rather than
   * stored grants. Use this instead of matching on `name` (#1456).
   */
  hasImplicitTotalAccess: boolean;
  createdAt: string;
  updatedAt: string;
}

/** Full detail view of a single role, including its resolved permission grants. */
export interface RoleDetail extends RoleSummary {
  permissions: PermissionDto[];
}

/** Request to create a new custom role. `POST /api/admin/roles`. */
export interface CreateCustomRoleRequest {
  /** Immutable slug, must match `^[a-z][a-z0-9_]{2,49}$`, unique, no `farm_` prefix. */
  name: string;
  displayName: string;
  description?: string;
  /** Initial permissions in `resource:action` format. Ignored if `copyFromRoleId` is set. */
  permissions?: string[];
  /** Clone an existing role's permission set instead of using `permissions`. */
  copyFromRoleId?: string;
}

/** Request to update an existing role. `PUT /api/admin/roles/{id}`. Name is immutable. */
export interface UpdateCustomRoleRequest {
  /** Optional echo-check only — a mismatch against the current name is rejected. */
  name?: string;
  displayName?: string;
  description?: string;
  isActive?: boolean;
}

/** 409 response body when deleting a role that still has members. */
export interface RoleHasMembersError {
  error: string;
  memberCount: number;
}

/** Tri-state grant status of a single permission for a single role. */
export type RolePermissionGrantStatus = 'Absent' | 'Granted' | 'Denied';

/** A single HTTP route gated by a permission. */
export interface PermissionRoute {
  method: string;
  template: string;
}

/** A single enforced `resource:action` permission and the routes it gates. */
export interface PermissionCatalogEntry {
  resource: string;
  action: string;
  permission: string;
  actionDisplayName?: string;
  actionDescription?: string;
  /** Whether `{resource}:admin` subsumes this permission. Always false for `admin` itself. */
  impliedByAdmin: boolean;
  routes: PermissionRoute[];
}

/** A single resource and the enforced permissions gating operations on it. */
export interface PermissionResourceGroup {
  resource: string;
  displayName?: string;
  description?: string;
  permissions: PermissionCatalogEntry[];
}

/** A resource/action row present in the DB catalog with no enforcing endpoint. */
export interface OrphanedPermissionEntry {
  resource: string;
  action: string;
  permission: string;
  resourceDisplayName?: string;
  actionDisplayName?: string;
}

/** Full enforced-permission catalog. `GET /api/admin/permissions/catalog`. */
export interface PermissionCatalog {
  generatedAt: string;
  resources: PermissionResourceGroup[];
  orphanedCatalogEntries: OrphanedPermissionEntry[];
}

/** A single enforced permission and this role's grant status for it. */
export interface RolePermissionEntry {
  resource: string;
  action: string;
  permission: string;
  actionDisplayName?: string;
  actionDescription?: string;
  impliedByAdmin: boolean;
  status: RolePermissionGrantStatus;
}

/** A single resource and this role's grant status for each permission gating it. */
export interface RolePermissionResourceGroup {
  resource: string;
  displayName?: string;
  description?: string;
  permissions: RolePermissionEntry[];
}

/** A role's current permission grants joined against the derived catalog. */
export interface RolePermissions {
  roleId: string;
  roleName: string;
  roleDisplayName: string;
  isSystemRole: boolean;
  /** False only for `farm_admin`, whose access is implicit and cannot be edited. */
  isEditable: boolean;
  /**
   * True only for `farm_admin`, whose authority comes from a hard-coded role bypass rather than
   * from stored grants. When true, every entry in `resources` reports `Granted` because that is
   * the role's real effective authority.
   */
  hasImplicitTotalAccess: boolean;
  /** Optimistic concurrency token — echo back on `PUT`; a mismatch returns 409. */
  updatedAt: string;
  resources: RolePermissionResourceGroup[];
}

/** Full-replacement request body for `PUT /api/admin/roles/{id}/permissions`. */
export interface UpdateRolePermissionsRequest {
  updatedAt: string;
  permissions: string[];
}

/** Response for a successful role-permissions update. */
export interface UpdateRolePermissionsResponse {
  role: RolePermissions;
  revokedSessionCount: number;
}

// ============ Bed Type Types ============

/**
 * Bed surface type DTO
 */
export interface BedType {
  id: string;
  name: string;
  description?: string;
  isSystem: boolean;
  color?: string;
  createdDate: string;
  updatedDate: string;
}

/**
 * Request DTO for creating a bed type
 */
export interface CreateBedTypeRequest {
  name: string;
  description?: string;
  color?: string;
}

/**
 * Request DTO for updating a bed type
 */
export interface UpdateBedTypeRequest {
  name: string;
  description?: string;
  color?: string;
}

/**
 * System platform capabilities — reports which features are available
 * on the current hardware (e.g. ARM/Raspberry Pi may disable slicing).
 */
/**
 * Operator feature flags returned by `GET /api/system/capabilities` under
 * `operatorFeatures`. Backend contract (#725) is that clients MUST tolerate
 * missing flags in older/newer server responses and fall back to the
 * documented defaults, so every field here is optional. When a flag is
 * omitted the frontend should behave as if the feature is enabled unless
 * the feature-specific default says otherwise.
 *
 * The `multiSlotFallbackEnabled` flag is the gate #711 uses to hide
 * per-toolhead maintenance data (scoped alerts, scoped deployments, and the
 * per-tool analytics slice). When it is `false` the per-tool maintenance UI
 * should collapse to a printer-wide view even for multi-hotend printers.
 */
export interface OperatorFeatureFlags {
  /** Unified attention/exception feed and typed action endpoints (#707). Default true. */
  attentionEnabled?: boolean;
  /** APNs registration and delivery for operator alerts (#708). Default false. */
  nativePushEnabled?: boolean;
  /** Coverage/runout calculations exposed to clients (#709). Default true. */
  filamentCoverageEnabled?: boolean;
  /** Per-tool requirements, swap validation, and guided swap flow (#710). Default true. */
  guidedSwapEnabled?: boolean;
  /** Fallback groups, per-tool maintenance, and dispatch loadout (#711). Default true. */
  multiSlotFallbackEnabled?: boolean;
  /** Shift compiler and Tasks feed (#713). Default true. */
  shiftPlanEnabled?: boolean;
  /** Printed-part stock, bins, harvest, and scan/inventory API (#714). Default true. */
  printedPartsInventoryEnabled?: boolean;
  /** Idempotent write queue and offline replay (#715). Default true. */
  offlineWriteReplayEnabled?: boolean;
}

export interface SystemCapabilities {
  architecture: string;
  slicingEnabled: boolean;
  modelFilesEnabled: boolean;
  thumbnailGenerationEnabled: boolean;
  gcodeUploadEnabled: boolean;
  clientThumbnailUploadEnabled: boolean;
  idempotentModelUploadEnabled: boolean;
  modelThumbnailReplacementEnabled: boolean;
  platformNote?: string;
  /**
   * Operator feature flags — populated once #711/#725 ship. Older API builds
   * omit this field entirely; the frontend must tolerate the absence and use
   * per-flag defaults (see {@link OperatorFeatureFlags}).
   */
  operatorFeatures?: OperatorFeatureFlags;
}

export enum SystemServiceHealth {
  Healthy = 'Healthy',
  Degraded = 'Degraded',
  Critical = 'Critical'
}

export interface SystemAppInfo {
  version: string;
  uptime: string;
  hostname: string;
}

export interface SystemCpuInfo {
  cores: number;
  usagePercent: number;
}

export interface SystemMemoryInfo {
  usedBytes: number;
  totalBytes: number;
}

export interface SystemDiskInfo {
  usedBytes: number;
  totalBytes: number;
  archiveBytes: number;
  databaseBytes: number;
}

export interface SystemServiceInfo {
  name: string;
  version: string;
  engineVersion?: string | null;
  health: SystemServiceHealth;
}

export interface SystemDatabaseInfo {
  migrationHeads?: string[];
  engine: string;
  version: string;
  printerCount: number;
  archiveCount: number;
}

export interface SystemInfo {
  app: SystemAppInfo;
  cpu: SystemCpuInfo;
  memory: SystemMemoryInfo;
  disk: SystemDiskInfo;
  services: SystemServiceInfo[];
  database: SystemDatabaseInfo;
}

// ============ Dispatch History Types ============

export interface DispatchHistoryDto {
  id: string;
  printJobId: string;
  jobName?: string;
  printerId: string;
  printerName?: string;
  action: string; // "Suggested" | "Dispatched" | "Rejected" | "Failed"
  score?: number;
  reason?: string;
  createdAtUtc: string;
}

export interface DispatchHistoryPageDto {
  items: DispatchHistoryDto[];
  totalCount: number;
  page: number;
  pageSize: number;
}

// ============ Notification Types ============

export enum NotificationType {
  JobStarted = 'JobStarted',
  JobCompleted = 'JobCompleted',
  JobFailed = 'JobFailed',
  JobPaused = 'JobPaused',
  JobResumed = 'JobResumed',
  QueueAlert = 'QueueAlert',
  SystemAlert = 'SystemAlert'
}

export enum NotificationFrequency {
  RealTime = 'RealTime',
  Hourly = 'Hourly',
  Daily = 'Daily',
  Weekly = 'Weekly',
  Never = 'Never'
}

export enum NotificationPreferenceEventType {
  // Wire tokens are PascalCase per #708 shared web preference contract.
  // Backend uses `new JsonStringEnumConverter()` with NO naming policy
  // override (src/api/Startup/ControllerStartup.cs), so enum members
  // serialize as their raw C# names. Sending camelCase would 400.
  // Adding new tokens requires updating operatorCategories.ts + the
  // backend enum in NotificationsController.cs simultaneously — see #708.
  JobStarted = 'JobStarted',
  JobCompleted = 'JobCompleted',
  JobFailed = 'JobFailed',
  JobPaused = 'JobPaused',
  // Operator alert categories introduced by F3 (#708). Legacy servers that do
  // not advertise these tokens in
  // GET /notifications/preferences/capabilities must never receive them —
  // see features/notifications/preferencesAdapter.
  //
  // PrinterFailure is intentionally NOT rendered as a visible row in the
  // #716 UI scope (see OPERATOR_EVENT_ROWS in operatorCategories.ts), but is
  // enumerated here so hydrate can pass its server-returned row through
  // opaquely and buildSavePayload will forward it back verbatim when the
  // server advertises support.
  PrinterFailure = 'PrinterFailure',
  FilamentRunout = 'FilamentRunout',
  HarvestReady = 'HarvestReady',
  MaintenanceDue = 'MaintenanceDue',
  PrinterOffline = 'PrinterOffline'
}

/**
 * Capability probe response from `GET /notifications/preferences/capabilities` (introduced
 * by #708). Legacy servers respond 404, which the client treats as
 * "supportedEventTypes = the classic four job tokens only" so that unknown
 * operator strings are never sent back on `PUT /notifications/preferences`.
 *
 * The `supportedEventTypes` array is a bag of raw enum strings so a
 * forward-compatible client that has not yet updated its
 * `NotificationPreferenceEventType` union does not lose values.
 */
export interface NotificationCapabilitiesResponse {
  supportedEventTypes: string[];
}

export interface NotificationEventChannelPreferenceDto {
  eventType: NotificationPreferenceEventType;
  inApp: boolean;
  email: boolean;
  push: boolean;
  telegram: boolean;
}

export interface NotificationDto {
  id: string;
  userId: string;
  jobId?: string;
  type: NotificationType;
  subject: string;
  body: string;
  isRead: boolean;
  createdAt: string;
  readAt?: string;
  expiresAt?: string;
}

export interface NotificationPreferencesDto {
  userId: string;
  enableEmailNotifications: boolean;
  enablePushNotifications: boolean;
  enableInAppNotifications: boolean;
  enableTelegramNotifications: boolean;
  notifyOnCompletion: boolean;
  notifyOnFailure: boolean;
  notifyOnStart: boolean;
  notifyOnPause: boolean;
  eventChannelPreferences: NotificationEventChannelPreferenceDto[];
  frequency: NotificationFrequency;
  retentionDays: number;
}

export interface UpdateNotificationPreferencesRequest {
  enableEmailNotifications: boolean;
  enablePushNotifications: boolean;
  enableInAppNotifications: boolean;
  enableTelegramNotifications: boolean;
  notifyOnCompletion: boolean;
  notifyOnFailure: boolean;
  notifyOnStart: boolean;
  notifyOnPause: boolean;
  eventChannelPreferences?: NotificationEventChannelPreferenceDto[];
  frequency: NotificationFrequency;
  retentionDays?: number;
}

export interface UnreadCountResponse {
  unreadCount: number;
}

export interface TelegramSettingsDto {
  enabled: boolean;
  chatId: string;
  includeSnapshots: boolean;
  botTokenMasked: string;
}

export interface UpdateTelegramSettingsRequest {
  enabled: boolean;
  chatId?: string;
  includeSnapshots: boolean;
  botToken?: string;
}

export interface TelegramTestResult {
  success: boolean;
  message: string;
}

// ============== Job Scheduling ==============

export type RecurrenceType = 'once' | 'daily' | 'weekly' | 'monthly';
export type RecurrencePattern = 'Daily' | 'Weekly' | 'Monthly';
export type ScheduleStatus =
  | 'active'
  | 'paused'
  | 'completed'
  | 'reauthorizationRequired';

export interface ScheduledJob {
  id: string;
  jobId: string;
  jobName: string;
  printerName: string;
  printerId?: string | null;
  scheduledStartTimeUtc: string;
  scheduledLocalTime: string;
  timeZone: string;
  recurrencePattern?: RecurrencePattern | null;
  recurrenceInterval: number;
  recurrenceEndTimeUtc?: string | null;
  isActive: boolean;
  isPaused: boolean;
  requiresOperatorReauthorization: boolean;
  status: ScheduleStatus;
}

export interface JobExecution {
  id: string;
  occurrenceJobId?: string | null;
  dispatchAttemptId?: string | null;
  scheduledExecutionTime: string;
  actualStartTime?: string | null;
  status: string;
  message?: string | null;
  durationSeconds?: number | null;
}

export interface ScheduleJobRequest {
  scheduledLocalTime: string;
  timeZone: string;
  recurrencePattern?: RecurrencePattern | null;
  recurrenceInterval: number;
  recurrenceEndLocalTime?: string | null;
}

export type RescheduleJobRequest = ScheduleJobRequest;

export interface MarkMultipleAsReadRequest {
  notificationIds: string[];
}

// ============ Cost Tracking Types ============

/** Settings that control how print job costs are calculated. */
export interface CostTrackingSettings {
  rowVersion?: string;
  enableAutomaticCostCalculation: boolean;
  electricityRatePerKwh: number;
  averagePrinterWattage: number;
  defaultMachineHourlyRate: number;
  laborMarkupPercent: number;
  profitMarginTargetPercent: number;
}

export interface CostSummary {
  totalCostUsd: number;
  averageCostPerJobUsd: number;
  jobsWithCostData: number;
  totalMaterialCostUsd: number;
  totalEnergyCostUsd: number;
  totalMachineTimeCostUsd: number;
  totalLaborCostUsd: number;
  mostExpensiveMaterial?: string;
  mostExpensiveMaterialCost: number;
}

export interface CostByPrinter {
  printerId: string;
  printerName: string;
  totalCostUsd: number;
  averageCostPerJobUsd: number;
  jobCount: number;
  materialCostUsd: number;
  energyCostUsd: number;
  machineTimeCostUsd: number;
  laborCostUsd: number;
}

export interface CostByMaterial {
  materialType: string;
  totalCostUsd: number;
  averageCostPerJobUsd: number;
  jobCount: number;
  totalFilamentUsageGrams: number;
}

export interface CostByJob {
  jobId: string;
  jobName: string;
  printerName?: string;
  filamentName?: string;
  materialType?: string;
  filamentUsedGrams?: number;
  totalCostUsd: number;
  materialCostUsd: number;
  energyCostUsd: number;
  machineTimeCostUsd: number;
  laborCostUsd: number;
  printTimeSeconds?: number;
  completedAt?: string;
}

export interface CostByJobPage {
  items: CostByJob[];
  nextCursor: string | null;
}

export interface CostOverTime {
  date: string;
  totalCostUsd: number;
  materialCostUsd: number;
  energyCostUsd: number;
  machineTimeCostUsd: number;
  laborCostUsd: number;
  jobCount: number;
}

// ============ Auto-Dispatch Dashboard Types ============

export interface ReadyGateCheck {
  name: string;
  passed: boolean;
  message: string;
  checkedAt: string;
}

export interface AutoDispatchDetailedStatus extends AutoDispatchStatus {
  printerName: string;
  isReady: boolean;
  readyGateChecks: ReadyGateCheck[];
}

export interface AutoDispatchGlobalStatus {
  globalEnabled: boolean;
  printers: AutoDispatchDetailedStatus[];
}

// ============== Obico ML Server Management ==============

/**
 * Obico ML server configuration for failure detection
 */
export interface ObicoServer {
  id: string;
  name: string;
  url: string;
  isEnabled: boolean;
  hasApiKey: boolean;
  maxConcurrentAnalyses: number;
  activePrintCount?: number;
  createdAt: string;
  updatedAt: string;
}

/**
 * Request to create a new Obico server
 */
export interface CreateObicoServerRequest {
  name: string;
  url: string;
  apiKey?: string;
  isEnabled?: boolean;
  maxConcurrentAnalyses?: number;
}

/**
 * Request to update an existing Obico server
 */
export interface UpdateObicoServerRequest {
  name?: string;
  url?: string;
  apiKey?: string | null;
  isEnabled?: boolean;
  maxConcurrentAnalyses?: number;
}

// ============ Obico ML Server Types ============

/**
 * Obico ML API server for AI-powered print failure detection.
 */
export interface ObicoServerDto {
  id: string;
  name: string;
  url: string;
  isEnabled: boolean;
  hasApiKey: boolean;
  maxConcurrentAnalyses: number;
  activePrintCount?: number;
  createdAt: string;
  updatedAt: string;
}

/**
 * DTO for creating a new Obico ML server.
 */
export interface CreateObicoServerDto {
  name: string;
  url: string;
  apiKey?: string;
  isEnabled?: boolean;
  maxConcurrentAnalyses?: number;
}

/**
 * DTO for updating an existing Obico ML server.
 */
export interface UpdateObicoServerDto {
  name?: string;
  url?: string;
  apiKey?: string | null;
  isEnabled?: boolean;
  maxConcurrentAnalyses?: number;
}

/**
 * Health check result for an Obico server
 */
export interface ObicoServerHealthResponse {
  healthy: boolean;
  latencyMs: number;
  errorMessage?: string;
}

/**
 * SignalR event payload for print failure detection.
 * Broadcast when Obico ML detects a potential print failure.
 */
export interface FailureDetectionEvent {
  /** Persisted incident identifier when available */
  id?: string;
  /** Provider that reported the failure */
  provider: string;
  /** Printer ID where failure was detected */
  printerId: string;
  /** Printer name for display */
  printerName: string;
  /** Job ID if available */
  jobId?: string;
  /** Active job display name when available */
  jobName?: string;
  /** Active print file name when available */
  fileName?: string;
  /** Confidence score from 0.0 to 1.0 */
  confidence: number;
  /** Detection timestamp (ISO 8601) */
  detectedAt: string;
  /** Snapshot URL used for the detection */
  snapshotUrl?: string;
  /** Whether the print was automatically paused */
  autoPaused: boolean;
}

export interface TimezoneInfo {
  id: string;
  displayName: string;
  offset: string;
}

// ── Slicer Profile DTOs ──────────────────────────────────────────────────

export interface MachineProfileDto {
  name: string;
  manufacturer: string;
  description?: string;
  printer_model?: string;
  printerVariant?: string;
  instantiation: boolean;
  inherits?: string;
  nozzleDiameter?: number;
  nozzleType?: string;
  /** High-flow (HF) hotend variant flag, derived once backend-side (#1780) since some
   * vendor bundles (e.g. Prusa CORE One / CORE One L) never populate nozzleType. */
  isHighFlowNozzle: boolean;
  buildVolumeX?: number;
  buildVolumeY?: number;
  buildVolumeZ?: number;
  printableArea?: string;
  maxPrintSpeed?: number;
  motionType?: string;
  gcodeDialect?: string;
  hasHeatedBed?: boolean;
  hasHeatedChamber?: boolean;
  maxBedTemperature?: number;
  maxHotendTemperature?: number;
  extruderCount: number;
  supportMultiMaterial?: boolean;
  retractionLength?: number;
  retractionSpeed?: number;
  retractionLiftZ?: number;
  detractionSpeed?: number;
  bedType?: string;
  bedShape?: string;
  startGcode?: string;
  endGcode?: string;
  maxAccelerationX?: number;
  maxAccelerationY?: number;
  maxFeedrateX?: number;
  maxFeedrateY?: number;
  settings: Record<string, unknown>;
}

export interface FilamentProfileDto {
  name: string;
  material: string;
  manufacturer?: string;
  description?: string;
  color?: string;
  compatible_printers: string[];
  instantiation: boolean;
  inherits?: string;
  nozzleTemperature: number;
  bedTemperature: number;
  firstLayerNozzleTemperature?: number;
  firstLayerBedTemperature?: number;
  chamberTemperature?: number;
  maxVolumetricSpeed?: number;
  flowRatio?: number;
  printSpeed: number;
  enablePressureAdvance?: boolean;
  pressureAdvance?: number;
  retractionLength?: number;
  retractionSpeed?: number;
  detractionSpeed?: number;
  enableFanCooling?: boolean;
  minFanSpeed?: number;
  maxFanSpeed?: number;
  bridgeFanSpeed?: number;
  density?: number;
  cost?: number;
  startGcode?: string;
  endGcode?: string;
  settings: Record<string, unknown>;
}

export interface ProcessProfileDto {
  name: string;
  quality: string;
  description?: string;
  compatible_printers: string[];
  instantiation: boolean;
  inherits?: string;
  layerHeight: number;
  firstLayerHeight: number;
  topLayers: number;
  bottomLayers: number;
  wallCount: number;
  infillPercentage: number;
  infillPattern?: string;
  printSpeed: number;
  firstLayerPrintSpeed: number;
  outerWallSpeed?: number;
  innerWallSpeed?: number;
  infillSpeed?: number;
  topSurfaceSpeed?: number;
  travelSpeed?: number;
  bedAdhesion?: string;
  supports: boolean;
  supportType?: string;
  supportDensity?: number;
  supportAngle?: number;
  seamPosition?: string;
  enableIroning?: boolean;
  nozzleTemp?: number;
  bedTemp?: number;
  firstLayerNozzleTemp?: number;
  firstLayerBedTemp?: number;
  retractionLength?: number;
  retractionSpeed?: number;
  lineWidthDefault?: number;
  lineWidthOuterWall?: number;
  lineWidthInnerWall?: number;
  defaultAcceleration?: number;
  outerWallAcceleration?: number;
  settings: Record<string, unknown>;
}

// ── Profile Schema Types (schema-driven settings editor) ─────────────────

export interface ProfileFieldMetadata {
  key: string;
  label: string;
  fieldType: 'number' | 'integer' | 'boolean' | 'string' | 'enum';
  category: string;
  description?: string;
  defaultValue?: unknown;
  min?: number;
  max?: number;
  step?: number;
  unit?: string;
  options?: EnumOption[];
  isAdvanced: boolean;
  // Engine-version awareness (issue #578). All optional — legacy backends may omit them.
  minEngineVersion?: string;
  maxEngineVersion?: string;
  renamedFromKey?: string;
  renamedInVersion?: string;
}

export interface EnumOption {
  value: string;
  label: string;
}

export interface ProfileTypeSchema {
  profileType: string;
  categories: string[];
  fields: ProfileFieldMetadata[];
}

export interface ProfileSchemasResponse {
  process: ProfileTypeSchema;
  machine: ProfileTypeSchema;
  filament: ProfileTypeSchema;
}

// ── Print Quotas & User Balances ─────────────────────────────────────────

export type QuotaType = 'Cost' | 'Count' | 'Weight';
export type QuotaPeriodType = 'Daily' | 'Weekly' | 'Monthly' | 'Semester' | 'Manual';
export type BalanceTransactionType = 'Credit' | 'Debit' | 'Refund' | 'JobCharge';

export interface QuotaDto {
  id: string;
  userId: string | null;
  groupName: string | null;
  quotaType: QuotaType;
  limitAmount: number;
  usedAmount: number;
  periodType: QuotaPeriodType;
  resetAt: string | null;
  isActive: boolean;
  notes: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface CreateQuotaRequest {
  userId?: string;
  groupName?: string;
  quotaType: QuotaType;
  limitAmount: number;
  periodType: QuotaPeriodType;
  isActive?: boolean;
  notes?: string;
}

export interface UpdateQuotaRequest {
  limitAmount?: number;
  periodType?: QuotaPeriodType;
  isActive?: boolean;
  notes?: string;
}

export interface CheckQuotaRequest {
  userId: string;
  estimatedCost?: number;
  jobCount?: number;
  estimatedWeightGrams?: number;
}

export interface QuotaCheckResult {
  allowed: boolean;
  deniedReason: string | null;
  quotaId: string | null;
}

export interface UserBalanceDto {
  id: string;
  userId: string;
  balanceAmount: number;
  currency: string;
  lastUpdated: string;
}

export interface BalanceTransactionDto {
  id: string;
  transactionType: BalanceTransactionType;
  amount: number;
  printJobId: string | null;
  description: string | null;
  performedBy: string | null;
  createdAt: string;
}

export interface BalanceAdjustRequest {
  amount: number;
  description?: string;
}

// ============ Custom Field Types ============

export type CustomFieldEntityType = 'Printer' | 'User';
export type CustomFieldType = 'Text' | 'Number' | 'Boolean' | 'Date' | 'Select';

export interface CustomFieldDefinition {
  id: string;
  entityType: CustomFieldEntityType;
  fieldName: string;
  fieldKey: string;
  fieldType: CustomFieldType;
  options?: string;
  isRequired: boolean;
  sortOrder: number;
  description?: string;
  defaultValue?: string;
  createdDate: string;
  updatedDate: string;
}

export interface CreateCustomFieldDefinitionRequest {
  entityType: CustomFieldEntityType;
  fieldName: string;
  fieldKey: string;
  fieldType: CustomFieldType;
  options?: string;
  isRequired: boolean;
  sortOrder: number;
  description?: string;
  defaultValue?: string;
}

export interface UpdateCustomFieldDefinitionRequest {
  fieldName: string;
  fieldKey: string;
  fieldType: CustomFieldType;
  options?: string;
  isRequired: boolean;
  sortOrder: number;
  description?: string;
  defaultValue?: string;
}

export interface CustomFieldValue {
  definitionId: string;
  fieldName: string;
  fieldKey: string;
  fieldType: CustomFieldType;
  value?: string;
  options?: string;
  isRequired: boolean;
}
export interface FarmIdentitySettings {
  farmName: string;
  timeZone: string;
}

// ── Prusa Connect Local servers (issue #4242, #4266) ─────────────────────

export type PrusaConnectLocalDeviceState =
  | 'Discovered'
  | 'Enrolled'
  | 'MigrationCandidate'
  | 'AlreadyEnrolledElsewhere'
  | 'IdentityUnverified'
  | 'Removed'
  | 'EnrollmentFailed';

/** Outcome of a server's last sync. `Warning` means it succeeded but could not list every device. */
export type PrusaConnectLocalSyncStatus = 'Never' | 'Succeeded' | 'Warning' | 'Failed';

export interface PrusaConnectLocalServer {
  id: string;
  name: string;
  baseUrl: string;
  hasApiKey: boolean;
  isEnabled: boolean;
  autoEnrollEnabled: boolean;
  createdAtUtc: string;
  updatedAtUtc: string;
  lastSyncAttemptAtUtc: string | null;
  lastSyncSucceededAtUtc: string | null;
  /** A warning when `lastSyncStatus` is `Warning`, otherwise the failure. */
  lastSyncError: string | null;
  lastSyncStatus: PrusaConnectLocalSyncStatus;
  deviceCount: number;
  enrolledCount: number;
  attentionCount: number;
  missingCount: number;
}

export interface PrusaConnectLocalDevice {
  id: string;
  deviceId: string;
  name: string | null;
  model: string | null;
  serial: string | null;
  firmware: string | null;
  connected: boolean;
  presentOnServer: boolean;
  firstSeenAtUtc: string;
  lastSeenAtUtc: string;
  state: PrusaConnectLocalDeviceState;
  stateDetail: string | null;
  printerId: string | null;
  conflictPrinterId: string | null;
  /** False when the last sync did not list this device, so `connected` is not current. */
  listedByLastSync: boolean;
  printerName: string | null;
  conflictPrinterName: string | null;
  conflictServerName: string | null;
  /** True when an administrator switched the linked printer to this device and can switch it back. */
  canUndoResolution: boolean;
}

/** A printer a device may be. `unavailableReason` explains why it cannot be picked now. */
export interface PrusaConnectLocalResolutionCandidate {
  printerId: string;
  name: string;
  backend: 'PrusaLink' | 'PrusaConnectLocal';
  modelName: string | null;
  modelKnown: boolean;
  isEnabled: boolean;
  host: string | null;
  unavailableReason: string | null;
}

/** Identify a device as an existing printer, or add it as a new one. */
export type ResolvePrusaConnectLocalDeviceRequest = { printerId: string; addAsNew?: false } | { addAsNew: true };

export interface CreatePrusaConnectLocalServerRequest {
  name: string;
  baseUrl: string;
  apiKey?: string;
  isEnabled: boolean;
  autoEnrollEnabled: boolean;
}

/**
 * Partial update; omitted properties are unchanged and an omitted key keeps the stored key.
 * Changing the URL of a server with a stored key requires a new key or `clearApiKey`.
 */
export interface UpdatePrusaConnectLocalServerRequest {
  name?: string;
  baseUrl?: string;
  apiKey?: string;
  clearApiKey?: boolean;
  isEnabled?: boolean;
  autoEnrollEnabled?: boolean;
}

export interface PrusaConnectLocalSyncResult {
  serverId: string;
  succeeded: boolean;
  error: string | null;
  devicesSeen: number;
  enrolled: number;
  adopted: number;
  conflicts: number;
}

export interface PrusaConnectLocalConnectionTestRequest {
  serverId?: string;
  baseUrl: string;
  apiKey?: string;
}

export interface PrusaConnectLocalConnectionTestResult {
  succeeded: boolean;
  error: string | null;
  devicesFound: number;
}
