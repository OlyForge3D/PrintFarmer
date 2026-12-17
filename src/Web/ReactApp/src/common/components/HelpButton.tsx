import { Button } from '@/common/components/ui';
import { HelpCircleIcon } from '@/common/components/icons/MdiIcons';

interface HelpButtonProps {
  onClick: () => void;
}

export function HelpButton({ onClick }: HelpButtonProps) {
  return (
    <Button
      type="button"
      variant="ghost"
      size="sm"
      className="max-sm:min-h-11 max-sm:min-w-11 max-sm:gap-1 max-sm:px-0.5 any-pointer-coarse:min-h-11 any-pointer-coarse:min-w-11"
      iconLeft={<HelpCircleIcon className="w-5 h-5" />}
      onClick={onClick}
      aria-label="Take a tour of this page"
    >
      Take a tour
    </Button>
  );
}
