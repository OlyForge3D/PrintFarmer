import { useState, type ReactNode } from 'react';
import { Button, InfoTooltip } from '@/common/components/ui';
import { SnowflakeIcon } from '@/common/components/icons/MdiIcons';
import { apiClient } from '@/services/api';
import { PrinterValueControl } from '@/features/printers/components/PrinterValueControl';
import { PrinterSensorGlyph, PrinterThermalRow, PrinterThermalTable } from '@/features/printers/components/PrinterSensorsPanel';
import { TemperaturePresetMenu } from '@/features/printers/components/TemperaturePresetMenu';
import { HEATER_LABELS } from '@/features/printers/constants/temperaturePresets';
import { primaryHeater, primaryHeaterLimits, primaryHeaterPower } from '@/features/printers/utils/additionalPrinterSensors';
import type { PrinterSensor, PrinterTemperatures } from '@/types/api';

const MAX_TEMP_UNKNOWN_TEXT = 'maximum temperature unknown. Integer commands rely on firmware limits; this endpoint does not enforce an upper bound.';

interface TemperatureControlSectionProps {
  printerId: string;
  activeExtruderId?: string | null;
  presetsDisabled?: boolean;
  hotendTarget?: number;
  bedTarget?: number;
  hotendCurrent?: number;
  bedCurrent?: number;
  reportedTemperatures?: PrinterTemperatures;
  maxHotendTemp?: number;
  maxBedTemp?: number;
  temperatureActionPending: boolean;
  canSetTemperatures: boolean;
  supportsHotendTemperature?: boolean;
  supportsBedTemperature?: boolean;
  canCooldown: boolean;
  isOnline?: boolean;
  onApplyPreset: (preset: string) => void;
  onApplySingleHeaterPreset: (heater: 'hotend' | 'bed', preset: string) => void;
  showHeading?: boolean;
  sensors?: PrinterSensor[];
  additionalRows?: ReactNode;
}

export function TemperatureControlSection({
  printerId, hotendTarget, bedTarget, hotendCurrent, bedCurrent, maxHotendTemp, maxBedTemp,
  temperatureActionPending, canSetTemperatures, canCooldown, onApplyPreset, onApplySingleHeaterPreset,
  supportsHotendTemperature = true, supportsBedTemperature = true,
  showHeading = true, sensors, additionalRows, isOnline = true, reportedTemperatures, activeExtruderId, presetsDisabled = false,
}: TemperatureControlSectionProps) {
  const [sending, setSending] = useState(false);
  const busy = temperatureActionPending || sending;
  const hasWritableHeater = supportsHotendTemperature || supportsBedTemperature;
  const disabled = busy || !canSetTemperatures || !hasWritableHeater;
  const rows = [
    { heater: 'hotend' as const, name: HEATER_LABELS.hotend, target: hotendTarget, current: hotendCurrent, max: maxHotendTemp, writable: supportsHotendTemperature },
    { heater: 'bed' as const, name: HEATER_LABELS.bed, target: bedTarget, current: bedCurrent, max: maxBedTemp, writable: supportsBedTemperature },
  ];
  return <div className="min-w-0">
    {showHeading && <h4 className="mb-1 text-xs font-medium text-pf-text-secondary">Temperatures</h4>}
    <div className="mb-1 flex items-center justify-end gap-1 max-md:mb-2 max-md:gap-2" data-temperature-toolbar>
      <Button type="button" variant="ghost" size="sm" aria-label="Cooldown" title="Cooldown"
        disabled={busy || !canCooldown || !hasWritableHeater} className="h-8! min-h-8! w-8 p-0! max-md:min-h-11! max-md:w-11"
        onClick={() => onApplyPreset('cooldown')} iconCenter={<SnowflakeIcon className="h-4 w-4" />} />
      <TemperaturePresetMenu disabled={disabled || presetsDisabled} onApplyPreset={onApplyPreset} onApplySingleHeaterPreset={onApplySingleHeaterPreset}
        supportsHotendTemperature={supportsHotendTemperature} supportsBedTemperature={supportsBedTemperature} />
    </div>
    <PrinterThermalTable>
      {rows.map(row => {
        const sensor = sensors?.find(item => primaryHeater(item, activeExtruderId) === row.heater);
        const { min, max, allowZero } = primaryHeaterLimits(sensors, row.heater, row.max, activeExtruderId);
        const power = primaryHeaterPower(sensors, row.heater, activeExtruderId);
        const unavailable = sensor?.available === false;
        const reportedCurrent = reportedTemperatures === undefined
          ? row.current
          : reportedTemperatures[row.heater === 'hotend' ? 'hotendTemp' : 'bedTemp'];
        const limitUnknown = max === undefined;
        return <PrinterThermalRow key={`${printerId}-${row.heater}-${row.heater === 'hotend' ? activeExtruderId : ''}`}
          warning={limitUnknown ? `${row.name} ${MAX_TEMP_UNKNOWN_TEXT}` : undefined}
          nameLabel={limitUnknown ? `${row.name}${unavailable ? ' Unavailable' : ''}` : undefined}
          name={<span className="flex min-w-0 items-center gap-1 @[441px]/sensors:gap-2" data-sensor-name>
            <PrinterSensorGlyph kind={row.heater === 'hotend' ? 'Nozzle' : 'Bed'}
              temperature={isOnline && !unavailable ? reportedCurrent : undefined} />
            <span>{row.name}{unavailable && <span className="block text-xs font-normal text-pf-text-secondary">Unavailable</span>}
              {limitUnknown && <span aria-hidden="true" data-max-unknown className="block text-xs font-normal text-pf-warning">Max unknown</span>}</span>
            {limitUnknown && <InfoTooltip label={`${row.name} temperature limit`} content={`${row.name} ${MAX_TEMP_UNKNOWN_TEXT}`} />}
          </span>}
          state={<span>{power}</span>}
          current={<span>{Number.isFinite(row.current) ? `${row.current!.toFixed(1)}°C` : ''}</span>}
          target={status => <PrinterValueControl label={`${row.name} target temperature`} current={Number.isFinite(row.target) ? row.target : undefined}
              min={Math.ceil(min)} max={max} step={1} allowZero={allowZero}
              unit="°C" disabled={!canSetTemperatures || !row.writable} pending={busy} status={status} touchTarget
              onSubmit={async value => {
                setSending(true);
                try {
                  return await apiClient.setTemperatures(printerId, { [row.heater]: value });
                } finally { setSending(false); }
              }} />} />;
      })}
      {additionalRows}
    </PrinterThermalTable>
  </div>;
}
