import { Fragment, type ReactNode } from 'react';

const SEPARATORS = new Set(['_', '.']);

/**
 * Adds a line-break opportunity (`<wbr>`) after each `_` and `.` so long
 * file-like names wrap at separators instead of mid-word.
 */
export function withSoftBreaks(text: string): ReactNode[] {
  const parts: string[] = [];
  let current = '';
  for (const char of text) {
    current += char;
    if (SEPARATORS.has(char)) {
      parts.push(current);
      current = '';
    }
  }
  if (current) parts.push(current);

  return parts.map((part, index) => (
    <Fragment key={index}>
      {part}
      {index < parts.length - 1 && <wbr />}
    </Fragment>
  ));
}
