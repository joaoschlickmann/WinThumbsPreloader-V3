import { useId } from 'react';
import { RotateCcw, Trash2 } from 'lucide-react';
import { Button } from '../ui/Button';

export type CacheResetScope = 'all' | 'general' | 'cache' | 'backup';

export interface CacheDangerZoneProps {
  resetScope: CacheResetScope;
  onResetScopeChange: (scope: CacheResetScope) => void;
  controlsLocked: boolean;
  hasBackupPath: boolean;
  mutatingAction: string | null;
  onConfirmAction: (action: 'resetDefaults' | 'clearBackup' | 'clearCache') => void;
}

export function CacheDangerZone({
  resetScope,
  onResetScopeChange,
  controlsLocked,
  hasBackupPath,
  mutatingAction,
  onConfirmAction,
}: CacheDangerZoneProps) {
  const resetScopeId = useId();

  return (
    <section className="ds-danger-zone" aria-label="Maintenance and danger zone">
      <div className="ds-danger-zone-meta">
        <h2 className="ds-danger-zone-title">Maintenance &amp; Danger Zone</h2>
        <p className="ds-hint">
          Destructive operations permanently delete local thumbnail cache
          databases, backup snapshots, or custom cache policies.
        </p>
      </div>

      <div className="ds-row">
        <select
          id={resetScopeId}
          aria-label="Reset scope"
          className="ds-select"
          disabled={controlsLocked}
          style={{ width: 'auto', minBlockSize: 34, padding: '6px 12px' }}
          value={resetScope}
          onChange={(e) => onResetScopeChange(e.target.value as CacheResetScope)}
        >
          <option value="all">All Policy Settings</option>
          <option value="general">Intervals &amp; Format</option>
          <option value="cache">Cache Behavior</option>
          <option value="backup">Backup Location</option>
        </select>
        <Button
          variant="secondary"
          size="sm"
          disabled={controlsLocked}
          onClick={() => onConfirmAction('resetDefaults')}
        >
          <RotateCcw size={14} strokeWidth={2} aria-hidden="true" />
          <span>Reset Defaults</span>
        </Button>
        <Button
          variant="danger"
          size="sm"
          disabled={controlsLocked || !hasBackupPath}
          loading={mutatingAction === 'clearBackup'}
          onClick={() => onConfirmAction('clearBackup')}
        >
          <Trash2 size={14} strokeWidth={2} aria-hidden="true" />
          <span>Clear Backup</span>
        </Button>
        <Button
          variant="danger"
          size="sm"
          disabled={controlsLocked}
          loading={mutatingAction === 'clearCache'}
          onClick={() => onConfirmAction('clearCache')}
        >
          <Trash2 size={14} strokeWidth={2} aria-hidden="true" />
          <span>Clear Explorer Cache</span>
        </Button>
      </div>
    </section>
  );
}
