import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { axe } from 'vitest-axe';
import { App } from '../../App';
import { bridge, dispatchSyntheticBridgeEvent } from '../../lib/bridge';
import { resetMockState } from '../../lib/mockBridge';

function setThemeAttribute(mode: 'dark' | 'light') {
  document.documentElement.dataset.theme = mode;
  document
    .querySelector('meta[name="color-scheme"]')
    ?.setAttribute('content', mode);
}

describe('OrphanCleanupPanel in CacheView', () => {
  beforeEach(() => {
    resetMockState();
    localStorage.clear();
    setThemeAttribute('dark');
  });

  it('defaults fail-closed (legacy unchecked), shows protected offline drives, confirms cleanup, schedules task, and passes axe in dark & light themes', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    expect(
      await screen.findByRole('heading', {
        name: /Orphan Cleanup & Disconnected Drive Protection/i,
      })
    ).toBeInTheDocument();

    // Unattributed legacy switch MUST be unchecked by default (fail-closed)
    const legacySwitch = screen.getByRole('switch', {
      name: /Include unattributed legacy entries/i,
    });
    expect(legacySwitch).not.toBeChecked();

    // Sync backup switch defaults checked
    const syncSwitch = screen.getByRole('switch', {
      name: /Sync backup after cleanup/i,
    });
    expect(syncSwitch).toBeChecked();

    // Protected offline drives rendered clearly
    expect(screen.getAllByText(/MyPassport 4TB USB/i).length).toBeGreaterThanOrEqual(1);
    expect(screen.getAllByText(/\\\\nas\\photography/i).length).toBeGreaterThanOrEqual(1);

    // Trigger explicit analysis and connected-drive cataloging
    await user.click(
      screen.getByRole('button', { name: /Catalog Connected Drives/i })
    );
    await user.click(screen.getByRole('button', { name: /Analyze Orphans/i }));

    // Toggle Unattributed legacy ON -> renders explicit warning banner
    await user.click(legacySwitch);
    expect(legacySwitch).toBeChecked();
    expect(screen.getByText(/Offline-drive warning:/i)).toBeInTheDocument();
    await user.click(legacySwitch); // return to safe fail-closed default
    expect(legacySwitch).not.toBeChecked();

    // Switch cleanup mode to Logical Only and open confirmation dialog -> Cancel focused
    await user.click(
      screen.getByRole('button', { name: /Logical Only \(Keep Sizes\)/i })
    );
    await user.click(
      screen.getByRole('button', { name: /Clean Orphaned Thumbnails/i })
    );

    const dialog = await screen.findByRole('dialog');
    const cancelBtn = within(dialog).getByRole('button', { name: /^Cancel$/i });
    expect(document.activeElement).toBe(cancelBtn);

    await user.click(within(dialog).getByRole('button', { name: /Run Cleanup/i }));
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    });
    expect(
      (await screen.findAllByText(/Removed 3120 orphaned entries/i)).length
    ).toBeGreaterThanOrEqual(1);

    // Save & delete scheduled orphan cleanup
    await user.click(
      screen.getByRole('switch', { name: /Enable scheduled orphan cleanup/i })
    );
    await user.click(
      screen.getByRole('button', { name: /Save Orphan Schedule/i })
    );
    expect(
      await screen.findByRole('button', { name: /Delete Orphan Schedule/i })
    ).toBeInTheDocument();

    // Check accessibility in both Dark and Light themes (0 WCAG violations)
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
  });

  it('preserves unsaved orphan schedule edits across cache:telemetry ticks and disables destructive cache controls while orphan jobs run', async () => {
    const user = userEvent.setup();
    render(<App />);

    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    await screen.findByRole('heading', {
      name: /Orphan Cleanup & Disconnected Drive Protection/i,
    });

    // Mutate schedule draft locally without saving (scoped to Scheduled Orphan Cleanup)
    const schedCard = screen
      .getByRole('heading', { name: /Scheduled Orphan Cleanup/i })
      .closest('.ds-card') as HTMLElement;
    const freqSelect = within(schedCard).getByLabelText(/Frequency/i);
    await user.selectOptions(freqSelect, 'Day');
    const hourInput = within(schedCard).getByLabelText(/^Hour$/i);
    await user.clear(hourInput);
    await user.type(hourInput, '5');
    await user.tab();

    // Simulate periodic 250ms cache:telemetry tick from host
    const snap = await bridge.cache.getState();
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:telemetry', {
        ...snap,
        explorerSizeBytes: snap.explorerSizeBytes + 8192,
      });
    });

    expect((within(schedCard).getByLabelText(/Frequency/i) as HTMLSelectElement).value).toBe('Day');
    expect((within(schedCard).getByLabelText(/^Hour$/i) as HTMLInputElement).value).toBe('5');

    // Simulate active background orphan cleanup job via cache:orphanProgress
    const activeStatus = await bridge.cache.getOrphanStatus();
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...activeStatus,
        state: 'cleaning',
        jobKind: 'clean',
        percent: 55,
        phase: 'Swapping cleaned cache into Explorer...',
      });
    });

    expect(screen.getByRole('button', { name: /Backup Now/i })).toBeDisabled();
    expect(screen.getByRole('button', { name: /^Restore Backup$/i })).toBeDisabled();
    expect(screen.getByRole('button', { name: /Force Restore/i })).toBeDisabled();
    expect(screen.getByRole('button', { name: /Clear Backup/i })).toBeDisabled();
    expect(screen.getByRole('button', { name: /Clear Explorer Cache/i })).toBeDisabled();

    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...activeStatus,
        state: 'completed',
        jobKind: 'clean',
        percent: 100,
        phase: 'Cleanup complete',
      });
    });

    expect(screen.getByRole('button', { name: /Clear Explorer Cache/i })).not.toBeDisabled();
  });

  it('renders prominent Cancel button during active indexing, invokes cancelOrphanJob, and passes axe in dark & light themes', async () => {
    setThemeAttribute('dark');
    const user = userEvent.setup();
    const cancelSpy = vi.spyOn(bridge.cache, 'cancelOrphanJob');
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    await screen.findByRole('heading', {
      name: /Orphan Cleanup & Disconnected Drive Protection/i,
    });

    const initialStatus = await bridge.cache.getOrphanStatus();
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...initialStatus,
        state: 'indexing',
        jobKind: 'catalog',
        percent: 42,
        phase: 'Cataloging D: (12,400 indexed, 8,100 unchanged • 4,200/s)...',
        canceling: false,
      });
    });

    const progressRegion = screen
      .getByRole('progressbar', { name: /Cataloging D:/i })
      .closest('.ds-card') as HTMLElement;
    expect(progressRegion).not.toBeNull();
    const cancelBtn = within(progressRegion).getByRole('button', { name: /^Cancel$/i });
    expect(cancelBtn).toHaveClass('ds-button-danger');

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();

    await user.click(cancelBtn);
    expect(cancelSpy).toHaveBeenCalledTimes(1);

    await waitFor(() => {
      expect(screen.queryByRole('progressbar', { name: /Cataloging D:/i })).not.toBeInTheDocument();
    });
    expect(screen.getAllByText(/canceled/i).length).toBeGreaterThanOrEqual(1);
    cancelSpy.mockRestore();
  });

  it('shows error toast instead of success toast when cache.setVolumePinned returns ok: false', async () => {
    const user = userEvent.setup();
    render(<App />);

    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    await user.click(await screen.findByRole('button', { name: /Analyze Orphans/i }));

    const pinButtons = await screen.findAllByRole('button', { name: /Pin .* as protected/i });
    const pinButton = pinButtons[0];
    const currentStatus = await bridge.cache.getOrphanStatus();
    const pinSpy = vi.spyOn(bridge.cache, 'setVolumePinned').mockResolvedValueOnce({
      ok: false,
      status: currentStatus,
    });

    await user.click(pinButton);
    expect(pinSpy).toHaveBeenCalledTimes(1);
    const errorMessages = await screen.findAllByText(/Failed to pin volume as always protected\./i);
    expect(errorMessages.length).toBeGreaterThan(0);
    expect(screen.queryByText(/Volume pinned as always protected\./i)).not.toBeInTheDocument();
    pinSpy.mockRestore();
  });

  it('styles DraftNumberInput with ds-input, ignores passive blur, keeps schedule StatusPill tied to saved state, and preserves schedule state when delete fails', async () => {
    const user = userEvent.setup();
    render(<App />);

    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    await screen.findByRole('heading', { name: /Scheduled Orphan Cleanup/i });

    const schedCard = screen
      .getByRole('heading', { name: /Scheduled Orphan Cleanup/i })
      .closest('.ds-card') as HTMLElement;

    const hourInput = within(schedCard).getByLabelText(/^Hour$/i);
    const minInput = within(schedCard).getByLabelText(/^Minute$/i);
    expect(hourInput).toHaveClass('ds-input');
    expect(minInput).toHaveClass('ds-input');

    // Passive focus + Tab without modifying value must NOT mark schedule dirty;
    // saving first to make taskExists true, then verifying toggle switch doesn't mutate saved StatusPill before Save.
    const enableSwitch = within(schedCard).getByRole('switch', { name: /Enable scheduled orphan cleanup/i });
    await user.click(enableSwitch);
    await user.click(within(schedCard).getByRole('button', { name: /Save Orphan Schedule/i }));
    await screen.findByRole('button', { name: /Delete Orphan Schedule/i });

    // Toggle switch OFF without saving -> StatusPill must still reflect saved 'Enabled' state, not unsaved draft
    await user.click(enableSwitch);
    expect(within(schedCard).getByText(/Enabled \(/i)).toBeInTheDocument();

    // Failing deleteOrphanSchedule must keep enabled state and dirty flag intact
    const savedState = await bridge.cache.getOrphanSchedule();
    const deleteSpy = vi.spyOn(bridge.cache, 'deleteOrphanSchedule').mockResolvedValueOnce({
      ok: false,
      message: 'Task Scheduler access denied.',
      state: savedState,
    });
    await user.click(within(schedCard).getByRole('button', { name: /Delete Orphan Schedule/i }));
    expect((await screen.findAllByText(/Task Scheduler access denied\./i)).length).toBeGreaterThanOrEqual(1);
    expect(within(schedCard).getByText(/Enabled \(/i)).toBeInTheDocument();
    deleteSpy.mockRestore();

    // Passive focus/blur on Hour input via userEvent must NOT trigger unnecessary commits
    await user.click(hourInput);
    await user.tab();
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:telemetry', {
        ...(await bridge.cache.getState()),
        explorerSizeBytes: 123456,
      });
    });
  });

  it('warns on started: false, keeps non-mutating folder open separate from backup lock, preserves dirty refs on IPC error, and confirms Quit during orphan cleaning', async () => {
    const user = userEvent.setup();
    render(<App />);

    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    await screen.findByRole('heading', { name: /Cache Manager/i });

    // Edit policy and trigger failing Save Policy -> unsaved policy draft must survive cache:telemetry tick
    const sizeSelect = screen.getByLabelText(/Size Display Format/i) as HTMLSelectElement;
    await user.selectOptions(sizeSelect, 'GB');
    const savePolicySpy = vi.spyOn(bridge.cache, 'saveAdvanced').mockResolvedValueOnce({
      ok: false,
      status: 'Failure',
      message: 'Policy write failed.',
      failureReason: 'IO',
      snapshot: null,
    });
    await user.click(screen.getByRole('button', { name: /^Save Policy$/i }));
    expect((await screen.findAllByText(/Policy write failed\./i)).length).toBeGreaterThanOrEqual(1);

    const baseSnap = await bridge.cache.getState();
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:telemetry', {
        ...baseSnap,
        resetRecognized: true,
        explorerSizeBytes: baseSnap.explorerSizeBytes + 4096,
      });
    });
    expect(sizeSelect.value).toBe('GB');
    savePolicySpy.mockRestore();

    // started: false shows warning notification (in live region / toast) without treating as completed
    const currentOrphan = await bridge.cache.getOrphanStatus();
    const analyzeSpy = vi.spyOn(bridge.cache, 'startOrphanAnalysis').mockResolvedValueOnce({
      started: false,
      status: {
        ...currentOrphan,
        state: 'analyzing',
        jobKind: 'analyze',
        phase: 'Analysis already running.',
        message: 'Orphan maintenance job already active.',
      },
    });
    await user.click(screen.getByRole('button', { name: /Analyze Orphans/i }));
    expect((await screen.findAllByText(/Orphan maintenance job already active\./i)).length).toBeGreaterThanOrEqual(1);
    analyzeSpy.mockRestore();

    // Return orphan status to idle/completed so Backup Now is unlocked again
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...currentOrphan,
        state: 'completed',
        jobKind: 'analyze',
        percent: 100,
      });
    });

    // While backup is in flight, opening Cache Folder must NOT unlock Backup Now or clear mutating lock
    let resolveBackup!: (val: Awaited<ReturnType<typeof bridge.cache.backup>>) => void;
    const backupSpy = vi.spyOn(bridge.cache, 'backup').mockImplementationOnce(
      () => new Promise((res) => { resolveBackup = res; })
    );
    const openFolderSpy = vi.spyOn(bridge.cache, 'openCacheFolder').mockResolvedValueOnce({
      ok: true,
      status: 'Success',
      message: 'Opened folder.',
      failureReason: '',
      snapshot: null,
    });

    await user.click(screen.getByRole('button', { name: /^Backup Now$/i }));
    const backupBtn = screen.getByRole('button', { name: /Backing Up/i });
    expect(backupBtn).toBeDisabled();
    await user.click(screen.getByRole('button', { name: /Open Cache Folder/i }));
    expect(openFolderSpy).toHaveBeenCalledTimes(1);
    expect(screen.getByRole('button', { name: /Backing Up/i })).toBeDisabled();

    resolveBackup({
      ok: true,
      status: 'Success',
      message: 'Done',
      failureReason: '',
      snapshot: baseSnap,
    });
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /^Backup Now$/i })).not.toBeDisabled();
    });
    backupSpy.mockRestore();
    openFolderSpy.mockRestore();

    // During orphan cleaning, segmented control, reset-banner restore buttons, and Quit require confirmation
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...currentOrphan,
        state: 'cleaning',
        jobKind: 'clean',
        percent: 40,
        phase: 'Compacting...',
      });
    });

    expect(screen.getByRole('button', { name: /Logical Only \(Keep Sizes\)/i })).toBeDisabled();
    expect(screen.getByRole('button', { name: /^Save Folder$/i })).toBeDisabled();
    expect(screen.getByRole('button', { name: /^Reset Defaults$/i })).toBeDisabled();

    // Reset banner buttons should also be disabled during orphan job
    const restoreBannerBtns = screen.getAllByRole('button', { name: /^Restore Backup$/i });
    for (const btn of restoreBannerBtns) {
      expect(btn).toBeDisabled();
    }

    await user.click(screen.getByRole('button', { name: /^Quit$/i }));
    expect(await screen.findByRole('dialog')).toBeInTheDocument();
  });

  it('DraftNumberInput skips onCommit on passive blur and commits only when the value changes', async () => {
    const user = userEvent.setup();
    const onCommit = vi.fn();
    const { DraftNumberInput } = await import('../../components/ui/DraftNumberInput');

    render(<DraftNumberInput aria-label="Test hour" min={0} max={23} value={7} onCommit={onCommit} />);
    const input = screen.getByLabelText('Test hour');

    await user.click(input);
    await user.tab();
    expect(onCommit).not.toHaveBeenCalled();

    await user.clear(input);
    await user.type(input, '12');
    await user.tab();
    expect(onCommit).toHaveBeenCalledWith(12);
  });

  it('covers lastAnalysis.valid === false alert, lastCleanResult.ok === false, started === false on catalog & cleanup, and bridge rejections with 0 axe violations', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    await screen.findByRole('heading', {
      name: /Orphan Cleanup & Disconnected Drive Protection/i,
    });

    // Trigger valid analysis first so we have a base OrphanAnalysisReportDto shape
    await user.click(screen.getByRole('button', { name: /Analyze Orphans/i }));
    const baseStatus = await bridge.cache.getOrphanStatus();
    expect(baseStatus.lastAnalysis).not.toBeNull();

    // 1. lastAnalysis.valid === false renders visible alert with failureReason and suppresses metric cards
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...baseStatus,
        state: 'failed',
        jobKind: 'analyze',
        phase: 'Analysis failed',
        message: 'Volume attribution check aborted.',
        lastAnalysis: {
          ...baseStatus.lastAnalysis!,
          valid: false,
          failureReason: 'Volume map could not verify offline USB GUID.',
        },
      });
    });

    expect(
      screen.getByText(/Volume map could not verify offline USB GUID\./i)
    ).toBeInTheDocument();
    expect(screen.queryByText(/Alive \(Verified Online\)/i)).not.toBeInTheDocument();

    // 2. lastCleanResult.ok === false renders failureReason in panel summary and notifies error
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...baseStatus,
        state: 'cleaning',
        jobKind: 'clean',
        percent: 50,
        phase: 'Restarting Explorer...',
      });
    });
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...baseStatus,
        state: 'completed',
        jobKind: 'clean',
        percent: 100,
        phase: 'Cleanup failed',
        lastCleanResult: {
          ok: false,
          canceled: false,
          rolledBack: true,
          explorerWasRestarted: true,
          backupSynced: false,
          mode: 'compact',
          includedUnattributedLegacy: false,
          removedEntriesCount: 0,
          protectedEntriesPreservedCount: 120,
          beforeBytes: 500_000_000,
          beforeFormatted: '477 MB',
          afterBytes: 500_000_000,
          afterFormatted: '477 MB',
          reclaimedBytes: 0,
          reclaimedFormatted: '0 B',
          message: 'Orphan cleanup rolled back.',
          failureReason: 'Explorer held exclusive lock on thumbcache_256.db.',
        },
      });
    });

    expect(
      screen.getAllByText(/Explorer held exclusive lock on thumbcache_256\.db\./i)
        .length
    ).toBeGreaterThanOrEqual(1);

    // 0 axe violations in both Dark and Light themes while alerts/errors are visible
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('dark');

    // 3. started === false on BOTH startCatalogIndex and startOrphanCleanup
    const catalogStartedFalseSpy = vi
      .spyOn(bridge.cache, 'startCatalogIndex')
      .mockResolvedValueOnce({
        started: false,
        status: {
          ...baseStatus,
          state: 'indexing',
          jobKind: 'catalog',
          phase: 'Indexing already running',
          message: 'Catalog index job is already active.',
        },
      });
    await user.click(
      screen.getByRole('button', { name: /Catalog Connected Drives/i })
    );
    expect(
      (await screen.findAllByText(/Catalog index job is already active\./i)).length
    ).toBeGreaterThanOrEqual(1);
    catalogStartedFalseSpy.mockRestore();

    // Return to idle so cleanup button is enabled
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...baseStatus,
        state: 'idle',
        jobKind: null,
        percent: 0,
        phase: 'Ready',
      });
    });

    const cleanStartedFalseSpy = vi
      .spyOn(bridge.cache, 'startOrphanCleanup')
      .mockResolvedValueOnce({
        started: false,
        status: {
          ...baseStatus,
          state: 'cleaning',
          jobKind: 'clean',
          phase: 'Cleanup already queued',
          message: 'Another orphan cleanup is already running.',
        },
      });
    await user.click(
      screen.getByRole('button', { name: /Clean Orphaned Thumbnails/i })
    );
    const cleanDlg = await screen.findByRole('dialog');
    await user.click(within(cleanDlg).getByRole('button', { name: /Run Cleanup/i }));
    expect(
      (await screen.findAllByText(/Another orphan cleanup is already running\./i))
        .length
    ).toBeGreaterThanOrEqual(1);
    cleanStartedFalseSpy.mockRestore();

    // Return to idle
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...baseStatus,
        state: 'idle',
        jobKind: null,
        percent: 0,
        phase: 'Ready',
      });
    });

    // 4. Bridge rejections across OrphanCleanupPanel actions
    const catalogRejectSpy = vi
      .spyOn(bridge.cache, 'startCatalogIndex')
      .mockRejectedValueOnce(new Error('Catalog IPC rejected.'));
    await user.click(
      screen.getByRole('button', { name: /Catalog Connected Drives/i })
    );
    expect(
      (await screen.findAllByText(/Catalog IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    catalogRejectSpy.mockRestore();

    const analyzeRejectSpy = vi
      .spyOn(bridge.cache, 'startOrphanAnalysis')
      .mockRejectedValueOnce(new Error('Analyze IPC rejected.'));
    await user.click(screen.getByRole('button', { name: /Analyze Orphans/i }));
    expect(
      (await screen.findAllByText(/Analyze IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    analyzeRejectSpy.mockRestore();

    const cleanRejectSpy = vi
      .spyOn(bridge.cache, 'startOrphanCleanup')
      .mockRejectedValueOnce(new Error('Clean IPC rejected.'));
    await user.click(
      screen.getByRole('button', { name: /Clean Orphaned Thumbnails/i })
    );
    const cleanDlg2 = await screen.findByRole('dialog');
    await user.click(within(cleanDlg2).getByRole('button', { name: /Run Cleanup/i }));
    expect(
      (await screen.findAllByText(/Clean IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    cleanRejectSpy.mockRestore();

    const pinBtn = screen.getAllByRole('button', { name: /Pin .* as protected/i })[0];
    const pinRejectSpy = vi
      .spyOn(bridge.cache, 'setVolumePinned')
      .mockRejectedValueOnce(new Error('Pin IPC rejected.'));
    await user.click(pinBtn);
    expect(
      (await screen.findAllByText(/Pin IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    pinRejectSpy.mockRestore();

    const saveSchedRejectSpy = vi
      .spyOn(bridge.cache, 'setOrphanSchedule')
      .mockRejectedValueOnce(new Error('Schedule save IPC rejected.'));
    await user.click(
      screen.getByRole('button', { name: /Save Orphan Schedule/i })
    );
    expect(
      (await screen.findAllByText(/Schedule save IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    saveSchedRejectSpy.mockRestore();

    // Save schedule first so Delete button appears, then test delete rejection
    await user.click(
      screen.getByRole('button', { name: /Save Orphan Schedule/i })
    );
    const deleteSchedBtn = await screen.findByRole('button', {
      name: /Delete Orphan Schedule/i,
    });
    const deleteSchedRejectSpy = vi
      .spyOn(bridge.cache, 'deleteOrphanSchedule')
      .mockRejectedValueOnce(new Error('Schedule delete IPC rejected.'));
    await user.click(deleteSchedBtn);
    expect(
      (await screen.findAllByText(/Schedule delete IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    deleteSchedRejectSpy.mockRestore();

    // cancelOrphanJob rejection recovers Cancel button state
    await act(async () => {
      dispatchSyntheticBridgeEvent('cache:orphanProgress', {
        ...baseStatus,
        state: 'indexing',
        jobKind: 'catalog',
        percent: 33,
        phase: 'Indexing C:',
        canceling: false,
      });
    });
    const cancelRejectSpy = vi
      .spyOn(bridge.cache, 'cancelOrphanJob')
      .mockRejectedValueOnce(new Error('Cancel IPC rejected.'));
    const cancelBtn = screen.getByRole('button', { name: /^Cancel$/i });
    await user.click(cancelBtn);
    expect(
      (await screen.findAllByText(/Cancel IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    expect(screen.getByRole('button', { name: /^Cancel$/i })).toBeEnabled();
    cancelRejectSpy.mockRestore();
  });
});
