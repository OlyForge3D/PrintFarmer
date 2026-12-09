import { CalendarIcon, PlayIcon, XCircleIcon } from "@/common/components/icons/MdiIcons";
import { Button, Spinner, Tooltip } from "@/common/components/ui";

const actions = {
  "Start print": { Icon: PlayIcon, variant: "primary", tooltip: "Start print", text: "Start Print" },
  Schedule: { Icon: CalendarIcon, variant: "secondary", tooltip: "Schedule this job for a specific time", text: "Schedule" },
  Cancel: { Icon: XCircleIcon, variant: "danger", tooltip: "Cancel job and remove from queue", text: "Cancel" },
} as const;

interface QueueJobActionButtonProps {
  action: keyof typeof actions;
  /** Table and card glyphs need context; the list keeps its text controls. */
  jobContext?: string;
  onActivate: () => void;
  disabled?: boolean;
  progressText?: string;
}

export function QueueJobActionButton({ action, jobContext, onActivate, disabled, progressText }: QueueJobActionButtonProps) {
  const { Icon, variant, tooltip, text } = actions[action];
  const button = (
    <Button
      variant={!jobContext && action === "Schedule" ? "subtle" : variant}
      size="sm"
      className={jobContext ? "size-9 pointer-coarse:size-11" : undefined}
      iconCenter={jobContext ? (
        progressText ? <Spinner size="sm" className="text-current!" /> : <Icon className="size-5 shrink-0" />
      ) : undefined}
      aria-label={jobContext ? `${action} ${jobContext}${progressText ? `: ${progressText}` : ""}` : undefined}
      disabled={disabled || Boolean(progressText)}
      onClick={(event) => {
        event.stopPropagation();
        onActivate();
      }}
    >
      {progressText ? <span className="flex items-center gap-1"><Spinner size="sm" />{progressText}</span> : text}
    </Button>
  );
  return jobContext ? <Tooltip content={tooltip} ariaMode={action === "Start print" ? "hidden" : "describe"}>{button}</Tooltip> : button;
}
