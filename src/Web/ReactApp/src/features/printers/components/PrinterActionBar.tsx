import { ControlPadButton } from '@/common/components/ui';
import {
  PlayIcon,
  PauseIcon,
  XCircleIcon,
  EmergencyStopIcon,
  RefreshIcon,
} from '@/common/components/icons/MdiIcons';

interface PrinterActionBarProps {
  layout?: 'card' | 'sidebar';
  isPaused: boolean;
  isShutdown: boolean;
  controlActionPending: boolean;
  emergencyStopPending: boolean;
  canPauseOrResume: boolean;
  canCancel: boolean;
  canEmergencyStop: boolean;
  /** False only when the backend explicitly lacks a native emergency stop. */
  showEmergencyStop?: boolean;
  onControlAction: (action: 'pause' | 'resume' | 'cancel' | 'stop' | 'firmware-restart') => Promise<void>;
}

export function PrinterActionBar({
  layout = 'card',
  isPaused,
  isShutdown,
  controlActionPending,
  emergencyStopPending,
  canPauseOrResume,
  canCancel,
  canEmergencyStop,
  showEmergencyStop = true,
  onControlAction,
}: PrinterActionBarProps) {
  return (
    <div className={layout === 'sidebar' ? 'flex flex-col gap-1' : 'flex flex-col gap-2 items-start'}>
      <div className={layout === 'sidebar' ? 'text-[10px] uppercase text-pf-text-secondary font-bold tracking-wide' : 'text-xs uppercase text-pf-text-secondary font-bold tracking-wide -ml-1'}>
        Control
      </div>
      <div className="grid grid-cols-3 gap-1 w-fit max-sm:[&>button]:min-h-11 max-sm:[&>button]:min-w-11">
        <ControlPadButton
          disabled={controlActionPending || !canPauseOrResume}
          onClick={() => onControlAction(isPaused ? 'resume' : 'pause')}
          title={isPaused ? 'Resume print' : 'Pause print'}
          aria-label={layout === 'sidebar' ? (isPaused ? 'Resume print' : 'Pause print') : (isPaused ? 'Resume' : 'Pause')}
          padSize="small"
        >
          {isPaused ? <PlayIcon className="h-4 w-4" /> : <PauseIcon className="h-4 w-4" />}
        </ControlPadButton>
        <ControlPadButton
          disabled={!canCancel}
          onClick={() => onControlAction('cancel')}
          title="Cancel print"
          aria-label={layout === 'sidebar' ? 'Cancel print' : 'Cancel'}
          padSize="small"
        >
          <XCircleIcon className="h-4 w-4" ariaLabel="Cancel" />
        </ControlPadButton>
        {/* In shutdown this pad is Firmware Restart, which is unrelated to emergency-stop support. */}
        {(isShutdown || showEmergencyStop) && <ControlPadButton
          variant={isShutdown ? 'secondary' : 'danger'}
          disabled={!canEmergencyStop || (isShutdown ? controlActionPending : emergencyStopPending)}
          onClick={() => onControlAction(isShutdown ? 'firmware-restart' : 'stop')}
          title={isShutdown ? 'Firmware Restart' : 'Emergency Stop'}
          aria-label={isShutdown ? 'Firmware Restart' : 'Emergency Stop'}
          padSize="small"
        >
          {isShutdown ? <RefreshIcon className="h-4 w-4" /> : <EmergencyStopIcon className="h-4 w-4" />}
        </ControlPadButton>}
      </div>
      {!isShutdown && !showEmergencyStop && (
        <p className={layout === 'sidebar' ? 'text-[10px] text-pf-text-secondary' : 'text-xs text-pf-text-secondary'}>
          No emergency stop on this printer
        </p>
      )}
    </div>
  );
}
