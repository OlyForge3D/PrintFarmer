import type { PrinterSensor } from '@/types/api';

type NozzleIdentity = Pick<PrinterSensor, 'id' | 'displayName'>;

const TOOL_ID = /^(?:extruder|tool|t)[\s:_-]?(\d*)$/i;

/**
 * Names a printer's nozzles for display: a lone nozzle is "Hotend"; several are T0, T1, … by the tool number
 * in their ids (Klipper `extruder`, `extruder1`; `T0`; `tool-2`). Ids that carry no tool number keep the
 * reported name, falling back to the id when names collide.
 */
export function getNozzleNames(nozzles: readonly NozzleIdentity[]): Map<string, string> {
  const names = new Map<string, string>();
  if (nozzles.length === 1) {
    names.set(nozzles[0].id, 'Hotend');
    return names;
  }
  const indexes = nozzles.map(nozzle => TOOL_ID.exec(nozzle.id.trim())?.[1]);
  const numbered = indexes.every(index => index !== undefined) &&
    new Set(indexes.map(index => Number(index || 0))).size === nozzles.length;
  nozzles.forEach((nozzle, position) => {
    if (numbered) {
      names.set(nozzle.id, `T${Number(indexes[position] || 0)}`);
      return;
    }
    const clash = nozzles.some(other => other.id !== nozzle.id && other.displayName === nozzle.displayName);
    names.set(nozzle.id, nozzle.displayName && !clash ? nozzle.displayName : nozzle.id);
  });
  return names;
}
