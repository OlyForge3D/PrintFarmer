import { render } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { withSoftBreaks } from '../softBreaks';

function renderBreaks(text: string) {
  const { container } = render(<p>{withSoftBreaks(text)}</p>);
  return container.querySelector('p')!;
}

describe('withSoftBreaks', () => {
  it('offers a break after each underscore and dot without changing the text', () => {
    const p = renderBreaks('Bracket_PLA_0.2mm.gcode');

    expect(p.textContent).toBe('Bracket_PLA_0.2mm.gcode');
    expect(p.innerHTML).toBe('Bracket_<wbr>PLA_<wbr>0.<wbr>2mm.<wbr>gcode');
  });

  it('adds no break to text without separators or after a trailing separator', () => {
    expect(renderBreaks('Benchy').innerHTML).toBe('Benchy');
    expect(renderBreaks('part_').innerHTML).toBe('part_');
  });

  it('handles consecutive and leading separators and empty text', () => {
    expect(renderBreaks('a__b').innerHTML).toBe('a_<wbr>_<wbr>b');
    expect(renderBreaks('.hidden').innerHTML).toBe('.<wbr>hidden');
    expect(renderBreaks('').innerHTML).toBe('');
  });
});
