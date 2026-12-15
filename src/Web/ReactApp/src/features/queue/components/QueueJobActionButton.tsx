import { CalendarIcon, PauseIcon, PlayIcon, StopIcon, XCircleIcon } from "@/common/components/icons/MdiIcons";
import { Button, Spinner, Tooltip } from "@/common/components/ui";

// `hidden` tooltips only repeat the accessible name, so they are not announced twice.
const actions = {
  "Start print": { Icon: PlayIcon, variant: "primary", tooltip: "Start print", ariaMode: "hidden", text: "Start Print" },
  Schedule: { Icon: CalendarIcon, variant: "secondary", tooltip: "Schedule this job for a specific time", ariaMode: "describe", text: "Schedule" },
  Pause: { Icon: PauseIcon, variant: "subtle", tooltip: "Pause print", ariaMode: "hidden", text: "Pause" },
  Resume: { Icon: PlayIcon, variant: "subtle", tooltip: "Resume print", ariaMode: "hidden", text: "Resume" },
  Abort: { Icon: StopIcon, variant: "subtle", tooltip: "Abort current print attempt, keep job in queue", ariaMode: "describe", text: "Abort" },
  Cancel: { Icon: XCircleIcon, variant: "danger", tooltip: "Cancel job and remove from queue", ariaMode: "describe", text: "Cancel" },
} as const;

export type QueueJobControl = "pause" | "resume" | "abort" | "cancel";
export type IsJobControlPending = (jobId: string, action: QueueJobControl) => boolean;

interface QueueJobActionButtonProps {
  action: keyof typeof actions;
  /** Table and card glyphs need context; the list keeps its text controls. */
  jobContext?: string;
  onActivate: () => void;
  busy?: boolean;
  progressText?: string;
}

export function QueueJobActionButton({ action, jobContext, onActivate, busy, progressText }: QueueJobActionButtonProps) {
  const { Icon, variant, tooltip, ariaMode, text } = actions[action];
  const pending = busy || Boolean(progressText);
  const button = (
    <Button
      variant={!jobContext && action === "Schedule" ? "subtle" : variant}
      size="sm"
      className={jobContext ? "size-9 pointer-coarse:size-11" : undefined}
      iconCenter={jobContext ? (
        pending ? <Spinner size="sm" className="text-current!" /> : <Icon className="size-5 shrink-0" />
      ) : undefined}
      aria-label={jobContext ? `${action} ${jobContext}${progressText ? `: ${progressText}` : ""}` : undefined}
      aria-busy={busy || undefined}
      disabled={pending}
      onClick={(event) => {
        event.stopPropagation();
        onActivate();
      }}
    >
      {busy ? (
        <span className="relative block">
          <span className="opacity-0">{text}</span>
          <Spinner size="sm" className="absolute inset-0 m-auto text-current!" />
        </span>
      ) : progressText ? (
        <span className="flex items-center gap-1">
          <Spinner size="sm" />
          {progressText}
        </span>
      ) : text}
    </Button>
  );
  return jobContext ? <Tooltip content={tooltip} ariaMode={ariaMode}>{button}</Tooltip> : button;
}
