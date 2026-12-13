import type { ReactNode } from 'react';
import { FolderCog, RefreshCw, Wrench } from 'lucide-react';
import { bridge } from '../../lib/bridge';
import type {
  OptimizerActionResult,
  OptimizerShellToolHelpDto,
  OptimizerStateDto,
} from '../../lib/types';
import { Button } from '../ui/Button';
import { GlassPanel } from '../ui/GlassPanel';
import { StatusPill } from '../ui/StatusPill';

export interface OptimizeShellPanelProps {
  state: OptimizerStateDto | null;
  busyAction: string | null;
  shellToolMap: Record<string, OptimizerShellToolHelpDto>;
  onRunShellTool: (
    actionKey: string,
    fn: () => Promise<OptimizerActionResult>
  ) => void;
  onConfirmRestartExplorer: () => void;
  renderDisclosure: (
    id: string,
    whatItDoes: string,
    pros: string,
    cons: string
  ) => ReactNode;
}

export function OptimizeShellPanel({
  state,
  busyAction,
  shellToolMap,
  onRunShellTool,
  onConfirmRestartExplorer,
  renderDisclosure,
}: OptimizeShellPanelProps) {
  return (
    <GlassPanel title="Shell Integration &amp; Maintenance Tools">
      <div className="ds-stack-md">
        <article className="ds-card ds-stack-sm">
          <div className="ds-row-between">
            <div className="ds-row">
              <FolderCog size={18} strokeWidth={2} aria-hidden="true" />
              <span className="ds-resource-name">Explorer Context Menu</span>
            </div>
            <StatusPill tone={state?.contextMenuRegistered ? 'active' : 'neutral'}>
              {state?.contextMenuRegistered
                ? state.contextMenuSystemWide
                  ? 'Registered (System-Wide)'
                  : 'Registered (Current User)'
                : 'Not Registered'}
            </StatusPill>
          </div>
          <div className="ds-row">
            <Button
              variant="secondary"
              size="sm"
              loading={busyAction === 'registerMenu'}
              disabled={busyAction !== null}
              onClick={() =>
                onRunShellTool('registerMenu', () =>
                  bridge.optimizer.registerContextMenu()
                )
              }
            >
              Register Context Menu
            </Button>
            <Button
              variant="ghost"
              size="sm"
              loading={busyAction === 'unregisterMenu'}
              disabled={busyAction !== null || !state?.contextMenuRegistered}
              onClick={() =>
                onRunShellTool('unregisterMenu', () =>
                  bridge.optimizer.unregisterContextMenu()
                )
              }
            >
              Remove Context Menu
            </Button>
          </div>
          {shellToolMap.contextMenu &&
            renderDisclosure(
              'tool-contextMenu',
              shellToolMap.contextMenu.whatItDoes,
              shellToolMap.contextMenu.pros,
              shellToolMap.contextMenu.cons
            )}
        </article>

        <article className="ds-card ds-stack-sm">
          <div className="ds-row-between">
            <div className="ds-row">
              <Wrench size={18} strokeWidth={2} aria-hidden="true" />
              <span className="ds-resource-name">
                Icon Cache &amp; Explorer Shell
              </span>
            </div>
          </div>
          <div className="ds-row">
            <Button
              variant="secondary"
              size="sm"
              loading={busyAction === 'rebuildIconCache'}
              disabled={busyAction !== null}
              onClick={() =>
                onRunShellTool('rebuildIconCache', () =>
                  bridge.optimizer.rebuildIconCache()
                )
              }
            >
              <RefreshCw size={14} strokeWidth={2} aria-hidden="true" />
              <span>Rebuild Icon Cache Only</span>
            </Button>
            <Button
              variant="secondary"
              size="sm"
              loading={busyAction === 'restartExplorer'}
              disabled={busyAction !== null}
              onClick={onConfirmRestartExplorer}
            >
              Restart Windows Explorer
            </Button>
          </div>
          {shellToolMap.rebuildIconCache &&
            renderDisclosure(
              'tool-rebuildIconCache',
              shellToolMap.rebuildIconCache.whatItDoes,
              shellToolMap.rebuildIconCache.pros,
              shellToolMap.rebuildIconCache.cons
            )}
          {shellToolMap.restartExplorer &&
            renderDisclosure(
              'tool-restartExplorer',
              shellToolMap.restartExplorer.whatItDoes,
              shellToolMap.restartExplorer.pros,
              shellToolMap.restartExplorer.cons
            )}
        </article>
      </div>
    </GlassPanel>
  );
}
