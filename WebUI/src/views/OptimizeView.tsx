import { useId } from 'react';
import {
  ChevronDown,
  ChevronRight,
  RotateCcw,
  Shield,
  Sparkles,
} from 'lucide-react';
import {
  OPTIMIZER_PROFILE_KEYS,
  useOptimizeState,
} from '../hooks/useOptimizeState';
import { bridge } from '../lib/bridge';
import type { NotifyFn } from '../lib/format';
import type { OptimizerStateDto, OptimizerTweakDto } from '../lib/types';
import { OptimizeShellPanel } from '../components/optimize/OptimizeShellPanel';
import { Button } from '../components/ui/Button';
import { GlassPanel } from '../components/ui/GlassPanel';
import { ConfirmDialog } from '../components/ui/ModalDialog';
import { SegmentedControl } from '../components/ui/SegmentedControl';
import { StatusPill, type StatusTone } from '../components/ui/StatusPill';
import { Switch } from '../components/ui/Switch';

export interface OptimizeViewProps {
  onOptimizerUpdated?: (next: OptimizerStateDto) => void;
  onNotify: NotifyFn;
}

function getTweakStatusTone(stateText: string): StatusTone {
  if (stateText === 'Optimized') return 'ok';
  if (stateText === 'PartiallyOptimized') return 'warning';
  return 'neutral';
}

function getTweakStatusLabel(stateText: string): string {
  if (stateText === 'PartiallyOptimized') return 'User Only (HKCU)';
  return stateText;
}

export function OptimizeView({
  onOptimizerUpdated,
  onNotify,
}: OptimizeViewProps) {
  const {
    state,
    draftProfile,
    activeTab,
    setActiveTab,
    expandedIds,
    busyAction,
    confirmAction,
    setConfirmAction,
    toggleDisclosure,
    setProfileField,
    handleLoadRecommended,
    handleApply,
    runShellTool,
    needsElevationForDraft,
    tabTweaks,
    startupTweak,
    shellToolMap,
  } = useOptimizeState({ onOptimizerUpdated, onNotify });

  const iconCacheSelectId = useId();

  const renderDisclosure = (
    id: string,
    whatItDoes: string,
    pros: string,
    cons: string
  ) => {
    const isExpanded = Boolean(expandedIds[id]);
    const panelId = `opt-disclosure-${id}`;
    return (
      <div>
        <Button
          variant="ghost"
          size="sm"
          aria-expanded={isExpanded}
          aria-controls={panelId}
          onClick={() => toggleDisclosure(id)}
        >
          {isExpanded ? (
            <ChevronDown size={14} strokeWidth={2} aria-hidden="true" />
          ) : (
            <ChevronRight size={14} strokeWidth={2} aria-hidden="true" />
          )}
          <span>Details &amp; Trade-offs</span>
        </Button>
        {isExpanded && (
          <div id={panelId} className="ds-disclosure-panel" style={{ marginTop: 8 }}>
            <div>
              <strong>What it does:</strong> {whatItDoes}
            </div>
            <div>
              <strong>Pros:</strong> {pros}
            </div>
            <div>
              <strong>Cons / Notes:</strong> {cons}
            </div>
          </div>
        )}
      </div>
    );
  };

  const renderTweakCard = (tweak: OptimizerTweakDto) => {
    const profileKey = OPTIMIZER_PROFILE_KEYS[tweak.id];
    const checked =
      draftProfile && profileKey ? Boolean(draftProfile[profileKey]) : tweak.enabled;

    return (
      <article key={tweak.id} className="ds-card ds-stack-sm">
        <div className="ds-row-between">
          <div className="ds-row">
            <StatusPill tone={getTweakStatusTone(tweak.state)}>
              {getTweakStatusLabel(tweak.state)}
            </StatusPill>
            {tweak.requiresAdmin && (
              <StatusPill
                tone="neutral"
                icon={<Shield size={12} strokeWidth={2} aria-hidden="true" />}
              >
                Requires Admin (HKLM)
              </StatusPill>
            )}
          </div>
        </div>

        <Switch
          label={tweak.title}
          checked={checked}
          disabled={!draftProfile}
          onChange={(nextVal) => {
            if (profileKey) {
              setProfileField(profileKey, nextVal);
            }
          }}
        />

        {renderDisclosure(tweak.id, tweak.whatItDoes, tweak.pros, tweak.cons)}
      </article>
    );
  };

  return (
    <div className="ds-stack-md">
      <div className="ds-page-header">
        <div>
          <h1 id="main-heading" tabIndex={-1} className="ds-title">
            Windows Optimizer
          </h1>
          <p className="ds-subtitle">
            Prevent Windows maintenance from resetting your thumbnail cache and
            tune File Explorer performance policies.
          </p>
          <div className="ds-row" style={{ marginTop: 10 }}>
            <StatusPill
              tone={state?.isElevated ? 'ok' : 'neutral'}
              icon={<Shield size={13} strokeWidth={2} aria-hidden="true" />}
            >
              {state?.isElevated ? 'Admin' : 'Standard User'}
            </StatusPill>
          </div>
        </div>
        <div className="ds-primary-actions">
          <Button
            variant="primary"
            loading={busyAction === 'apply'}
            loadingLabel="Applying..."
            disabled={!draftProfile || busyAction !== null}
            onClick={() => void handleApply(false)}
          >
            <span>Apply Optimizations</span>
          </Button>
          {!state?.isElevated && needsElevationForDraft && (
            <Button
              variant="secondary"
              loading={busyAction === 'elevateApply'}
              disabled={!draftProfile || busyAction !== null}
              onClick={() => void handleApply(true)}
            >
              <Shield size={14} strokeWidth={2} aria-hidden="true" />
              <span>Elevate &amp; Apply (UAC)</span>
            </Button>
          )}
          <Button
            variant="secondary"
            size="sm"
            loading={busyAction === 'recommended'}
            disabled={busyAction !== null}
            onClick={() => void handleLoadRecommended()}
          >
            <Sparkles size={14} strokeWidth={2} aria-hidden="true" />
            <span>Load Recommended</span>
          </Button>
        </div>
      </div>

      <GlassPanel>
        <Switch
          label="Re-apply on App Startup"
          hint={
            startupTweak?.whatItDoes ??
            'Automatically re-apply saved Windows optimizations whenever WinThumbsPreloader launches.'
          }
          checked={draftProfile?.enforceOnStartup ?? true}
          disabled={!draftProfile}
          onChange={(val) => setProfileField('enforceOnStartup', val)}
        />
      </GlassPanel>

      <div className="ds-row-between">
        <SegmentedControl
          mode="tablist"
          idPrefix="opt-tabs"
          ariaLabel="Optimizer categories"
          value={activeTab}
          onChange={setActiveTab}
          options={[
            { value: 'cacheNetwork', label: 'Cache & Network' },
            { value: 'explorer', label: 'Explorer Performance' },
            { value: 'shell', label: 'Shell & Maintenance' },
          ]}
        />
      </div>

      <div
        role="tabpanel"
        id={`opt-tabs-panel-${activeTab}`}
        aria-labelledby={`opt-tabs-tab-${activeTab}`}
      >
        {activeTab !== 'shell' ? (
        <GlassPanel
          title={
            activeTab === 'cacheNetwork'
              ? 'Cache Protection & Network Folders'
              : 'Explorer Performance & Icon Cache'
          }
        >
          <div className="ds-stack-md">
            {tabTweaks.map(renderTweakCard)}

            {activeTab === 'explorer' && (
              <div className="ds-card ds-row-between">
                <div className="ds-field" style={{ flex: '1 1 260px' }}>
                  <label htmlFor={iconCacheSelectId} className="ds-label">
                    Icon Cache Size (Current:{' '}
                    {state?.currentIconCacheSizeKb ?? 500} KB)
                  </label>
                  <select
                    id={iconCacheSelectId}
                    className="ds-select"
                    disabled={!draftProfile?.expandIconCache}
                    value={draftProfile?.iconCacheSizeKb ?? 8192}
                    onChange={(e) =>
                      setProfileField('iconCacheSizeKb', Number(e.target.value))
                    }
                  >
                    <option value={4096}>4096 KB (4 MB)</option>
                    <option value={8192}>8192 KB (8 MB)</option>
                    <option value={16384}>16384 KB (16 MB)</option>
                  </select>
                </div>
              </div>
            )}
          </div>
        </GlassPanel>
      ) : (
        <OptimizeShellPanel
          state={state}
          busyAction={busyAction}
          shellToolMap={shellToolMap}
          onRunShellTool={(key, fn) => void runShellTool(key, fn)}
          onConfirmRestartExplorer={() => setConfirmAction('restartExplorer')}
          renderDisclosure={renderDisclosure}
        />
      )}
      </div>

      <section className="ds-danger-zone" aria-label="Registry defaults">
        <div className="ds-danger-zone-meta">
          <h2 className="ds-danger-zone-title">Registry Defaults</h2>
          <p className="ds-hint">
            Revert modified thumbnail cache and Explorer policies back to stock Windows defaults.
          </p>
        </div>
        <Button
          variant="danger"
          size="sm"
          loading={busyAction === 'restoreDefaults'}
          disabled={busyAction !== null}
          onClick={() => setConfirmAction('restoreDefaults')}
        >
          <RotateCcw size={14} strokeWidth={2} aria-hidden="true" />
          <span>Restore Windows Defaults</span>
        </Button>
      </section>

      <ConfirmDialog
        open={confirmAction !== null}
        title={
          confirmAction === 'restartExplorer'
            ? 'Restart Windows Explorer?'
            : 'Restore Windows default settings?'
        }
        description={
          confirmAction === 'restartExplorer'
            ? 'Closes open File Explorer windows and relaunches explorer.exe so ShellBag, Folder Type Discovery, and Icon Cache updates take effect immediately.'
            : 'Removes all registry policies and restores stock Windows 10/11 defaults (including Automatic Maintenance thumbnail cache cleanup).'
        }
        confirmLabel={
          confirmAction === 'restartExplorer'
            ? 'Restart Explorer'
            : 'Restore Windows Defaults'
        }
        destructive
        onConfirm={() => {
          const action = confirmAction;
          setConfirmAction(null);
          if (action === 'restartExplorer') {
            void runShellTool('restartExplorer', () =>
              bridge.optimizer.restartExplorer()
            );
          } else if (action === 'restoreDefaults') {
            void runShellTool('restoreDefaults', () =>
              bridge.optimizer.restoreDefaults()
            );
          }
        }}
        onCancel={() => setConfirmAction(null)}
      />
    </div>
  );
}
