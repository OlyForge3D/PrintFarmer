import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { SELECTABLE_THEMES } from '@/design-system/themes/registry';

// Contract for the shipped toast skin (#3944). Sonner's own palette fails
// WCAG AA (info/error ≈4.35:1), so every variant must map to PrintFarmer
// tokens whose pairs are verified per theme below.
const SOURCE_ROOT = resolve(__dirname, '../..');
const THEME_ROOT = resolve(SOURCE_ROOT, 'design-system/themes');
const SONNER_CSS = readFileSync(resolve(SOURCE_ROOT, 'styles/sonner.css'), 'utf8');
const TOAST_TEXT_MIN = 7;
const DESCRIPTION_MIN = 4.5;

const EXPECTED_VARIANT_TOKENS = {
  '--normal-bg': 'bg-1',
  '--normal-bg-hover': 'bg-2',
  '--normal-border': 'border',
  '--normal-border-hover': 'border',
  '--normal-text': 'text-primary',
  '--success-bg': 'success-bg',
  '--success-border': 'success-border',
  '--success-text': 'success-fg',
  '--info-bg': 'info-bg',
  '--info-border': 'info-border',
  '--info-text': 'info-fg',
  '--warning-bg': 'warning-bg',
  '--warning-border': 'warning-border',
  '--warning-text': 'warning-text',
  '--error-bg': 'error-bg',
  '--error-border': 'error-border',
  '--error-text': 'error-text',
} as const;

const VARIANTS = ['normal', 'success', 'info', 'warning', 'error'] as const;

const escapeRegExp = (value: string): string => value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

const ruleBody = (selector: string): string => {
  const pattern = escapeRegExp(selector).replace(/\s+/g, '\\s+');
  const match = new RegExp(`${pattern}\\s*\\{([^}]*)\\}`).exec(SONNER_CSS);
  if (!match) throw new Error(`sonner.css is missing rule: ${selector}`);
  return match[1];
};

const declarations = (body: string): ReadonlyMap<string, string> => new Map(
  [...body.matchAll(/([\w-]+)\s*:\s*([^;]+);/g)].map(([, property, value]) => [property, value.trim()] as const),
);

const THEMED_RULE = declarations(ruleBody(
  "html [data-sonner-toaster][data-sonner-theme='light'],\nhtml [data-sonner-toaster][data-sonner-theme='dark']",
));

const tokenFor = (variable: string): string => {
  const value = THEMED_RULE.get(variable);
  const match = value ? /^var\(--pf-([\w-]+)\)$/.exec(value) : null;
  if (!match) throw new Error(`${variable} is not mapped to a --pf-* token (got ${value ?? 'nothing'})`);
  return match[1];
};

const parseThemeTokens = (theme: string): ReadonlyMap<string, string> => {
  const source = readFileSync(resolve(THEME_ROOT, `${theme}.css`), 'utf8');
  return new Map(
    [...source.matchAll(/--pf-([\w-]+):\s*(#[0-9a-f]{3,8})\b/gi)].map(([, token, value]) => [token, value] as const),
  );
};

const relativeLuminance = (hex: string): number => {
  const value = hex.slice(1, 7);
  const expanded = value.length === 3
    ? value.split('').map((character) => `${character}${character}`).join('')
    : value;
  const linear = (offset: number): number => {
    const channel = Number.parseInt(expanded.slice(offset, offset + 2), 16) / 255;
    return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * linear(0) + 0.7152 * linear(2) + 0.0722 * linear(4);
};

const contrastRatio = (first: string, second: string): number => {
  const [lighter, darker] = [relativeLuminance(first), relativeLuminance(second)].sort((a, b) => b - a);
  return (lighter + 0.05) / (darker + 0.05);
};

const requireToken = (tokens: ReadonlyMap<string, string>, theme: string, token: string): string => {
  const value = tokens.get(token);
  if (!value) throw new Error(`${theme} is missing hex --pf-${token}`);
  return value;
};

describe('Sonner toast skin contract (#3944)', () => {
  it('maps every Sonner variant variable to the approved --pf-* token', () => {
    const mapped = Object.fromEntries(Object.keys(EXPECTED_VARIANT_TOKENS).map((variable) => [variable, tokenFor(variable)]));
    expect(mapped).toEqual(EXPECTED_VARIANT_TOKENS);
  });

  it.each(SELECTABLE_THEMES)('%s toast text, description, and hovered close glyph clear contrast minimums', (theme) => {
    const tokens = parseThemeTokens(theme);
    const hoverBg = requireToken(tokens, theme, tokenFor('--normal-bg-hover'));
    const failures = VARIANTS.flatMap((variant) => {
      const bg = requireToken(tokens, theme, tokenFor(`--${variant}-bg`));
      const text = requireToken(tokens, theme, tokenFor(`--${variant}-text`));
      const checks: Array<[string, number, number]> = [
        [`${variant} text/bg`, contrastRatio(text, bg), TOAST_TEXT_MIN],
        // The close glyph keeps the variant text colour over the hover surface.
        [`${variant} close glyph/hover bg`, contrastRatio(text, hoverBg), DESCRIPTION_MIN],
      ];
      return checks.filter(([, ratio, min]) => ratio < min).map(([label, ratio]) => `${label}: ${ratio.toFixed(2)}:1`);
    });

    const description = contrastRatio(
      requireToken(tokens, theme, 'text-secondary'),
      requireToken(tokens, theme, tokenFor('--normal-bg')),
    );
    if (description < DESCRIPTION_MIN) failures.push(`description/normal bg: ${description.toFixed(2)}:1`);

    expect(failures).toEqual([]);
  });

  it('places the close button on the top-right corner and mirrors it for RTL', () => {
    expect(THEMED_RULE.get('--toast-close-button-start')).toBe('unset');
    expect(THEMED_RULE.get('--toast-close-button-end')).toBe('0');
    expect(THEMED_RULE.get('--toast-close-button-transform')).toBe('translate(35%, -35%)');

    const rtl = declarations(ruleBody("html [data-sonner-toaster][data-sonner-theme][dir='rtl']"));
    expect(rtl.get('--toast-close-button-start')).toBe('0');
    expect(rtl.get('--toast-close-button-end')).toBe('unset');
    expect(rtl.get('--toast-close-button-transform')).toBe('translate(-35%, -35%)');
  });

  it('gives the close button a 24px minimum target and token hover surface', () => {
    const size = declarations(ruleBody(
      "html [data-sonner-toaster] [data-sonner-toast][data-styled='true'] [data-close-button]",
    ));
    expect(size.get('width')).toBe('24px');
    expect(size.get('height')).toBe('24px');

    const hover = declarations(ruleBody(
      "html [data-sonner-toaster] [data-sonner-toast][data-styled='true'] [data-close-button]:hover",
    ));
    expect(hover.get('background')).toBe('var(--pf-bg-2)');
    expect(hover.get('border-color')).toBe('var(--pf-border)');
  });

  it('draws focus rings in currentColor for toasts, close buttons, and action buttons', () => {
    const focus = declarations(ruleBody(
      "html [data-sonner-toaster] [data-sonner-toast][data-styled='true'] [data-button]:focus-visible",
    ));
    expect(focus.get('outline')).toBe('2px solid currentColor');
    expect(focus.get('outline-offset')).toBe('2px');
    expect(focus.get('box-shadow')).toBe('none');
    expect(SONNER_CSS).toContain("html [data-sonner-toaster] [data-sonner-toast]:focus-visible,");
    expect(SONNER_CSS).toContain(
      "html [data-sonner-toaster] [data-sonner-toast][data-styled='true'] [data-close-button]:focus-visible,",
    );
  });
});
