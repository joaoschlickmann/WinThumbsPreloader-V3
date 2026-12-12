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
});
