/* eslint-disable local/pf-no-raw-html-controls */
import React from 'react';
import clsx from 'clsx';

export interface ToggleProps extends Omit<React.InputHTMLAttributes<HTMLInputElement>, 'type' | 'size'> {
  /** Label text to display next to the toggle */
  label?: string;
  /** Size of the toggle */
  size?: 'sm' | 'md';
  /** Whether the toggle is in an invalid state */
  invalid?: boolean;
  /** Keep the track compact but give touch users a full-size native checkbox target. */
  touchTarget?: boolean;
}

export const Toggle: React.FC<ToggleProps> = ({
  label,
  size = 'md',
  invalid,
  touchTarget,
  className,
  id,
  checked,
  disabled,
  ...rest
}) => {
  const inputId = id || (label ? `toggle-${label.replace(/\s+/g, '-').toLowerCase()}` : undefined);
  
  const sizeClasses = {
    sm: {
      track: 'w-8 h-4',
      thumb: 'w-3 h-3',
      translate: 'translate-x-4',
    },
    md: {
      track: 'w-11 h-6',
      thumb: 'w-5 h-5',
      translate: 'translate-x-5',
    },
  };

  const toggle = (
    <label className={clsx(
      'relative inline-flex items-center cursor-pointer',
      touchTarget && 'justify-center any-pointer-coarse:min-h-11 any-pointer-coarse:min-w-11',
      disabled && 'cursor-not-allowed opacity-50'
    )}>
      <input
        type="checkbox"
        id={inputId}
        checked={checked}
        disabled={disabled}
        className={touchTarget ? 'peer absolute inset-0 m-0 h-full w-full cursor-pointer opacity-0' : 'sr-only peer'}
        {...rest}
      />
      <div
        // A switch track is a pill by definition — the thumb travels the length
        // of it and has to sit flush at both ends.
        data-pf-radius="full"
        className={clsx(
          'rounded-full transition-colors',
          touchTarget && 'pointer-events-none relative',
          sizeClasses[size].track,
          'bg-pf-bg-2 peer-checked:bg-pf-accent',
          'peer-focus:outline-hidden peer-focus:ring-2 peer-focus:ring-pf-accent peer-focus:ring-offset-1 peer-focus:ring-offset-pf-bg-0',
          invalid && 'ring-1 ring-pf-error',
          className
        )}
      >
        <div
          className={clsx(
            // The thumb's w/h pair comes from the lookup below, which the
            // radius lint cannot read; it is square at every size.
            'absolute top-0.5 left-0.5 aspect-square rounded-full bg-pf-bg-0 shadow-sm transition-transform',
            sizeClasses[size].thumb,
            checked && sizeClasses[size].translate
          )}
        />
      </div>
    </label>
  );

  if (label) {
    return (
      <div className="inline-flex items-center gap-2">
        {toggle}
        <label
          htmlFor={inputId}
          className={clsx(
            'text-sm text-pf-text-primary select-none cursor-pointer',
            disabled && 'opacity-50 cursor-not-allowed'
          )}
        >
          {label}
        </label>
      </div>
    );
  }

  return toggle;
};

export default Toggle;
