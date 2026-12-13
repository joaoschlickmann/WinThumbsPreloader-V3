import type { CodecFamilyDto } from '../../lib/types';
import { StatusPill, type StatusTone } from '../ui/StatusPill';

function getStatusTone(family: CodecFamilyDto): StatusTone {
  if (family.isEnabled) return 'ok';
  if (family.isPartiallyEnabled || family.hasExternalHandler) return 'warning';
  return 'neutral';
}

export interface CodecFamilyCardProps {
  family: CodecFamilyDto;
  checked: boolean;
  onToggle: (bitIndex: number) => void;
}

export function CodecFamilyCard({
  family,
  checked,
  onToggle,
}: CodecFamilyCardProps) {
  const checkId = `codec-family-${family.id}`;

  return (
    <article className="ds-codec-card" data-selected={checked}>
      <div className="ds-row-between">
        <label htmlFor={checkId} className="ds-checkbox-label">
          <input
            id={checkId}
            type="checkbox"
            className="ds-checkbox"
            checked={checked}
            onChange={() => onToggle(family.bitIndex)}
          />
          <span>{family.displayName}</span>
        </label>
        <div className="ds-row" style={{ gap: 6 }}>
          {family.recommended && (
            <StatusPill tone="neutral" showDefaultIcon={false}>
              Recommended
            </StatusPill>
          )}
          <StatusPill tone={getStatusTone(family)}>
            {family.statusText}
          </StatusPill>
        </div>
      </div>

      <p className="ds-hint">{family.description}</p>

      <div
        className="ds-ext-chips"
        role="list"
        aria-label="Supported extensions"
      >
        {family.extensions.slice(0, 8).map((ext) => (
          <span key={ext} role="listitem" className="ds-ext-chip">
            {ext}
          </span>
        ))}
        {family.extensions.length > 8 && (
          <span role="listitem" className="ds-ext-chip">
            +{family.extensions.length - 8} more
          </span>
        )}
      </div>

      <div className="ds-row-between">
        <span className="ds-label">Current Handler</span>
        <span className="ds-hint ds-ellipsis">{family.currentHandlerName}</span>
      </div>
    </article>
  );
}
