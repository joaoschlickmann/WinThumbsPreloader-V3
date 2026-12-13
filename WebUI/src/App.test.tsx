import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { axe } from 'vitest-axe';
import { App } from './App';
import { ModalDialog } from './components/ui/ModalDialog';
import { ToastRegion } from './components/ui/ToastRegion';
import baseCssRaw from './styles/base.css?raw';
import layoutCssRaw from './styles/layout.css?raw';
import primitivesCssRaw from './styles/primitives.css?raw';
import viewsCssRaw from './styles/views.css?raw';
import tokensCssRaw from './styles/tokens.css?raw';
import {
  bridge,
  dispatchSyntheticBridgeEvent,
  isTrustedMessageOrigin,
  TRUSTED_ORIGIN,
} from './lib/bridge';
import { resetMockState } from './lib/mockBridge';

function setThemeAttribute(mode: 'dark' | 'light') {
  document.documentElement.dataset.theme = mode;
  document
    .querySelector('meta[name="color-scheme"]')
    ?.setAttribute('content', mode);
}

describe('IPC Origin Validation', () => {
  it('accepts trusted origin and rejects opaque null or spoofed origins', () => {
    expect(isTrustedMessageOrigin(TRUSTED_ORIGIN)).toBe(true);
    expect(
      isTrustedMessageOrigin('https://app.winthumbspreloader.local/index.html')
    ).toBe(true);
    expect(isTrustedMessageOrigin('null')).toBe(false);
    expect(isTrustedMessageOrigin('http://app.winthumbspreloader.local')).toBe(
      false
    );
    expect(
      isTrustedMessageOrigin(
        'https://app.winthumbspreloader.local.attacker.example'
      )
    ).toBe(false);
    expect(
      isTrustedMessageOrigin('data:text/html,<script>alert(1)</script>')
    ).toBe(false);

    const badEvent = new MessageEvent('message', {
      origin: 'https://evil.example',
    });
    expect(isTrustedMessageOrigin(badEvent)).toBe(false);

    const goodEvent = new MessageEvent('message', { origin: TRUSTED_ORIGIN });
    expect(isTrustedMessageOrigin(goodEvent)).toBe(true);
  });
});

describe('Shell, Core Views & Theme Accessibility', () => {
  beforeEach(() => {
    resetMockState();
    localStorage.clear();
    setThemeAttribute('dark');
  });

  it('launches on Option A Overview cockpit, toggles sidebar theme, navigates to Preload, and passes axe in dark & light themes', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    expect(
      await screen.findByRole('heading', { name: /System Overview/i })
    ).toBeInTheDocument();
    expect(
      screen.getByRole('heading', { name: /Explorer Thumbnail Cache/i })
    ).toBeInTheDocument();
    expect(
      screen.getByRole('heading', { name: /Backup Mirror Snapshot/i })
    ).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Open Cache Manager/i })).toBeInTheDocument();

    expect(await axe(container)).toHaveNoViolations();

    // Quick theme toggle inside sidebar footer switches dark -> light -> dark
    const toggleToLight = screen.getByRole('button', {
      name: /Switch to Light Theme/i,
    });
    await user.click(toggleToLight);
    expect(document.documentElement.dataset.theme).toBe('light');
    expect(await axe(container)).toHaveNoViolations();

    await user.click(
      screen.getByRole('button', { name: /Switch to Dark Theme/i })
    );
    expect(document.documentElement.dataset.theme).toBe('dark');

    await user.click(screen.getByRole('button', { name: /Quick Preload/i }));
    expect(
      await screen.findByRole('heading', { name: /Preload & Batch Queue/i })
    ).toBeInTheDocument();
  });

  it('exercises PreloadView dropzone, manual paths, invalid confirmation, and presets with 0 axe violations', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Preload$/i }));
    expect(
      await screen.findByRole('heading', { name: /Preload & Batch Queue/i })
    ).toBeInTheDocument();
    expect(
      screen.getByRole('link', { name: /Skip to main content/i })
    ).toBeInTheDocument();

    // Load an existing preset
    await user.click(screen.getAllByRole('button', { name: /^Load$/i })[0]);
    expect(await screen.findByText('D:\\Photos\\2025')).toBeInTheDocument();

    // Add an invalid path alongside valid paths -> opens partial confirmation dialog
    const pathInput = screen.getByLabelText(/Add Path Manually/i);
    await user.type(pathInput, 'Z:\\Invalid\\MissingFolder');
    await user.click(screen.getByRole('button', { name: 'Add Path' }));

    expect(await screen.findByText('Invalid')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: /Start Preloading/i }));

    expect(
      await screen.findByRole('heading', {
        name: /Some paths could not be accessed/i,
      })
    ).toBeInTheDocument();
    await user.click(
      screen.getByRole('button', { name: /Continue with valid paths/i })
    );

    // Save a new preset and verify destructive delete dialog focuses Cancel
    const presetInput = screen.getByLabelText(/Save Current As/i);
    await user.clear(presetInput);
    await user.type(presetInput, 'Weekend Shoot');
    await user.click(screen.getByRole('button', { name: /^Save$/i }));
    expect(await screen.findByText('Weekend Shoot')).toBeInTheDocument();

    await user.click(
      screen.getByRole('button', { name: /Delete preset Weekend Shoot/i })
    );
    const cancelBtn = await screen.findByRole('button', { name: /^Cancel$/i });
    expect(document.activeElement).toBe(cancelBtn);
    await user.click(cancelBtn);

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
  });

  it('exercises CacheView telemetry, reset alert banner, force-restore modal, and clear path with 0 axe violations', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    expect(
      await screen.findByRole('heading', { name: /Cache Manager/i })
    ).toBeInTheDocument();

    // Open Force Restore destructive modal -> Cancel receives initial focus
    await user.click(
      screen.getByRole('button', { name: /Force Restore \(Restart Explorer\)/i })
    );
    const cancelBtn = await screen.findByRole('button', { name: /^Cancel$/i });
    expect(document.activeElement).toBe(cancelBtn);
    await user.click(cancelBtn);

    // Clear backup folder -> Auto Backup & Auto Restore become disabled
    const autoBackupSwitch = screen.getByRole('switch', {
      name: /Auto Backup$/i,
    });
    expect(autoBackupSwitch).toBeEnabled();
    await user.click(screen.getByRole('button', { name: /Clear Path/i }));
    await waitFor(() => {
      expect(
        screen.getByRole('switch', { name: /Auto Backup$/i })
      ).toBeDisabled();
      expect(
        screen.getByRole('switch', { name: /Auto Restore$/i })
      ).toBeDisabled();
    });

    // Save Policy
    await user.click(screen.getByRole('button', { name: /Save Policy/i }));

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
  });

  it('exercises ScheduleView triggers, time modes, drive selection transfer, and 0 axe violations', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Schedule$/i }));
    expect(
      await screen.findByRole('heading', { name: /Scheduled Preloading/i })
    ).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /^Week$/i }));
    await user.click(screen.getByRole('switch', { name: /24-Hour Time/i }));
    expect(screen.getByLabelText(/Hour \(24-hour\)/i)).toBeInTheDocument();

    await user.click(
      screen.getByRole('switch', { name: /Detailed Time \(Minutes\)/i })
    );
    expect(screen.getByLabelText(/^Minute$/i)).toBeInTheDocument();

    // Toggling Enable Drive Selection off transfers checked D:\ into Custom Paths
    await user.click(
      screen.getByRole('switch', { name: /Enable Drive Selection/i })
    );
    const customPaths = screen.getByLabelText(
      /Custom Paths/i
    ) as HTMLTextAreaElement;
    expect(customPaths.value).toContain('D:\\');

    await user.click(
      screen.getByRole('button', { name: /Save Scheduled Task/i })
    );

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
  });

  it('shows live preloading progress in ScheduleView, Sidebar, and OverviewView, preserves drafts, and supports Run Now / Stop Preloading with 0 axe violations', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Schedule$/i }));
    expect(
      await screen.findByRole('heading', { name: /Scheduled Preloading/i })
    ).toBeInTheDocument();

    const customPaths = screen.getByLabelText(
      /Custom Paths/i
    ) as HTMLTextAreaElement;
    await waitFor(() => {
      expect(customPaths.value).toContain('D:\\Media\\Incoming');
    });
    await user.type(customPaths, '\nD:\\UnsavedDraft');
    expect(customPaths.value).toContain('D:\\UnsavedDraft');

    const primaryNav = screen.getByRole('navigation', { name: /Primary/i });

    // Run Now starts live preloading feedback
    await user.click(screen.getByRole('button', { name: /Run Now/i }));
    const liveRegion = await screen.findByRole('region', {
      name: /Live Preloading Feedback/i,
    });
    expect(
      within(liveRegion).getByLabelText(/Preloading progress \(42%\)/i)
    ).toBeInTheDocument();
    expect(within(liveRegion).getByText('420 / 1,000')).toBeInTheDocument();
    expect(
      within(liveRegion).getByText(/300 new · 120 cached/i)
    ).toBeInTheDocument();
    expect(
      within(liveRegion).getByText(/studio_shoot_0412\.jpg/i)
    ).toBeInTheDocument();
    expect(within(liveRegion).getByText('42%')).toBeInTheDocument();
    expect(within(primaryNav).getByText('42%')).toBeInTheDocument();
    expect(customPaths.value).toContain('D:\\UnsavedDraft');

    // Push live schedule:progress event -> UI updates without resetting unsaved draft
    act(() => {
      dispatchSyntheticBridgeEvent('schedule:progress', {
        isTaskRunningInScheduler: true,
        isPreloadingActive: true,
        taskStateText: 'Running',
        activeRuns: [
          {
            processId: 4242,
            processStartTimeUtcTicks: 0,
            runId: 'mock-run-1',
            isSilent: true,
            isScheduled: true,
            state: 'Processing',
            paths: ['D:\\', 'D:\\Media\\Incoming'],
            activePath: 'D:\\Media\\Incoming',
            activePathIndex: 2,
            totalPaths: 2,
            currentFile: 'raw_frame_0680.cr3',
            discoveredItems: 1000,
            processedItems: 680,
            scanCompleted: true,
            percent: 68,
            cachedHits: 180,
            extractedCount: 500,
            itemsPerSecond: 44.2,
            elapsedSeconds: 15.4,
            estimatedRemainingSeconds: 7.2,
            startedAtUtc: new Date().toISOString(),
            updatedAtUtc: new Date().toISOString(),
            finishedAtUtc: null,
            errorMessage: null,
          },
        ],
        lastCompletedRun: null,
      });
    });

    expect(
      await within(liveRegion).findByLabelText(/Preloading progress \(68%\)/i)
    ).toBeInTheDocument();
    expect(within(liveRegion).getByText('680 / 1,000')).toBeInTheDocument();
    expect(
      within(liveRegion).getByText(/raw_frame_0680\.cr3/i)
    ).toBeInTheDocument();
    expect(within(liveRegion).getByText('68%')).toBeInTheDocument();
    expect(within(primaryNav).getByText('68%')).toBeInTheDocument();
    expect(customPaths.value).toContain('D:\\UnsavedDraft');

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('dark');

    // Overview card reflects running state
    await user.click(within(primaryNav).getByRole('button', { name: /^Overview$/i }));
    expect(
      await screen.findByText(/Running · 68%/i)
    ).toBeInTheDocument();
    expect(
      screen.getByText(/680 \/ 1,000 items · 500 extracted/i)
    ).toBeInTheDocument();

    // Return to ScheduleView and stop running preload (destructive dialog focuses Cancel)
    await user.click(within(primaryNav).getByRole('button', { name: /^Schedule\b/i }));
    await user.click(screen.getByRole('button', { name: /Stop Preloading/i }));
    const stopDialog = await screen.findByRole('dialog');
    const cancelBtn = within(stopDialog).getByRole('button', { name: /^Cancel$/i });
    expect(document.activeElement).toBe(cancelBtn);
    await user.click(
      within(stopDialog).getByRole('button', { name: /^Stop Preloading$/i })
    );

    await waitFor(() => {
      expect(
        screen.queryByRole('region', { name: /Live Preloading Feedback/i })
      ).not.toBeInTheDocument();
    });
    expect(
      await screen.findByText(/Last run summary: 420 items/i)
    ).toBeInTheDocument();

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
  });

  it('shows Update Available pill on update:available event, opens UpdateModal, and never wipes pinned theme on OS change', async () => {
    const listeners: Array<(e: MediaQueryListEvent) => void> = [];
    const originalMatchMedia = window.matchMedia;
    Object.defineProperty(window, 'matchMedia', {
      writable: true,
      value: (query: string) => ({
        matches: true,
        media: query,
        onchange: null,
        addListener: vi.fn(),
        removeListener: vi.fn(),
        addEventListener: (_: string, cb: (e: MediaQueryListEvent) => void) => {
          listeners.push(cb);
        },
        removeEventListener: vi.fn(),
        dispatchEvent: vi.fn(),
      }),
    });

    try {
      const user = userEvent.setup();
      const { container } = render(<App />);

      await user.click(screen.getByRole('button', { name: /^Settings$/i }));
      expect(
        await screen.findByRole('heading', { name: /^Settings$/i })
      ).toBeInTheDocument();

      await user.click(screen.getByRole('button', { name: /^Light$/i }));
      expect(localStorage.getItem('wtp-theme')).toBe('light');
      expect(document.documentElement.dataset.theme).toBe('light');

      // OS changes to light and then back to dark -> pinned 'light' override MUST remain intact
      act(() => {
        for (const cb of listeners) {
          cb({ matches: false } as MediaQueryListEvent);
        }
      });
      expect(localStorage.getItem('wtp-theme')).toBe('light');
      expect(document.documentElement.dataset.theme).toBe('light');

      // Push update:available event and open UpdateModal
      act(() => {
        dispatchSyntheticBridgeEvent('update:available', {
          state: 'UpdateAvailable',
          currentVersion: '3.7.0',
          latestVersion: '3.8.0',
          releaseTag: 'v3.8.0',
          releasePageUrl:
            'https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/tag/v3.8.0',
          hasInstallerAsset: true,
          installerFileName: 'WinThumbsPreloader-Setup-3.8.0.exe',
          installerSize: 15_728_640,
          isUpdateAvailable: true,
        });
      });

      const updatePill = await screen.findByRole('button', {
        name: /Update Available/i,
      });
      await user.click(updatePill);

      expect(
        await screen.findByRole('heading', { name: /Application Update/i })
      ).toBeInTheDocument();
      expect(screen.getByText('v3.8.0')).toBeInTheDocument();
      expect(await axe(container)).toHaveNoViolations();

      await user.click(screen.getByRole('button', { name: /^Dismiss$/i }));
    } finally {
      Object.defineProperty(window, 'matchMedia', {
        writable: true,
        value: originalMatchMedia,
      });
    }
  });

  it('preserves CacheView unsaved drafts during telemetry ticks and keeps PreloadView queue across tab switches', async () => {
    const user = userEvent.setup();
    render(<App />);

    // Stage a path in PreloadView, switch to Settings, and return -> queue must stay intact
    await user.click(screen.getByRole('button', { name: /^Preload$/i }));
    expect(
      await screen.findByRole('heading', { name: /Preload & Batch Queue/i })
    ).toBeInTheDocument();
    const pathInput = screen.getByLabelText(/Add Path Manually/i);
    await user.type(pathInput, 'E:\\\\MediaLibrary');
    await user.click(screen.getByRole('button', { name: 'Add Path' }));
    expect(await screen.findByText('E:\\\\MediaLibrary')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /^Settings$/i }));
    expect(
      await screen.findByRole('heading', { name: /^Settings$/i })
    ).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /^Preload$/i }));
    expect(await screen.findByText('E:\\\\MediaLibrary')).toBeInTheDocument();

    // Navigate to CacheView, edit Backup Folder Path, push live cache:telemetry event -> draft must not reset
    await user.click(screen.getByRole('button', { name: /^Cache$/i }));
    expect(
      await screen.findByRole('heading', { name: /Cache Manager/i })
    ).toBeInTheDocument();

    const folderInput = screen.getByLabelText(
      /Backup Folder Path/i
    ) as HTMLInputElement;
    await user.clear(folderInput);
    await user.type(folderInput, 'D:\\\\CustomBackupDraft');
    expect(folderInput.value).toBe('D:\\\\CustomBackupDraft');

    const snapshot = await waitFor(() => {
      expect(screen.getAllByText('936 MB').length).toBeGreaterThanOrEqual(1);
      return true;
    });
    expect(snapshot).toBe(true);

    act(() => {
      dispatchSyntheticBridgeEvent('cache:telemetry', {
        explorerSizeBytes: 1_000_000_000,
        explorerSizeFormatted: '954 MB',
        backupSizeBytesNullable: 800_000_000,
        backupSizeFormatted: '763 MB',
        backupFolderPath: 'C:\\\\OriginalServerPath',
        backupFolderStatus: {
          status: 'Writable',
          message: 'Status: Writable.',
          normalizedPath: 'C:\\\\OriginalServerPath',
          isRunningAsAdmin: false,
          canUseForBackup: true,
        },
        recommendedDefaultBackupPath: 'C:\\\\Recommended',
        lastBackupDateTimeIso: null,
        resetRecognized: false,
        backupLargerThanExplorer: false,
        lockHeld: false,
        startWithWindows: true,
        autoBackup: true,
        autoRestore: false,
        alertOnReset: true,
        autoBackupAfterPreload: true,
        backupRestoreClearSafety: 'Allow Partial Copy',
        explorerCacheDeletionMethod: 'Manual Deletion',
        explorerCloseFrequency: 'On Every File',
        cacheSizeFormat: 'MB',
        cacheUpdateIntervalMs: 250,
        autoBackupIntervalMs: 5000,
        autoRestoreIntervalMs: 5000,
        buckets: [],
      });
    });

    const updatedSizes = await screen.findAllByText('954 MB');
    expect(updatedSizes.length).toBeGreaterThanOrEqual(1);
    expect(folderInput.value).toBe('D:\\\\CustomBackupDraft');
  });

  it('deduplicates identical cache:telemetry ticks and isolates non-telemetry views from re-rendering', async () => {
    const user = userEvent.setup();
    const onRenderSpy = vi.fn();
    const React = await import('react');
    const { Profiler } = React;
    const { bridge } = await import('./lib/bridge');
    const { CacheTelemetryProvider, useCacheTelemetry } = await import('./contexts/CacheTelemetryContext');

    render(
      <Profiler id="AppRoot" onRender={(id, phase) => onRenderSpy(id, phase)}>
        <App />
      </Profiler>
    );

    await user.click(screen.getByRole('button', { name: /^Preload$/i }));
    await screen.findByRole('heading', { name: /Preload & Batch Queue/i });

    const snap = await bridge.cache.getState();
    // Wait for all initial App + CacheTelemetryProvider async mount updates to settle
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /Open Cache Manager/i })).toHaveTextContent(snap.explorerSizeFormatted);
      expect(screen.getByText('ON')).toBeInTheDocument();
      expect(screen.getByText(/\d+\/10/)).toBeInTheDocument();
    });
    await act(async () => {
      await Promise.resolve();
    });

    const rendersBeforeTelemetry = onRenderSpy.mock.calls.length;

    // 1. Emit 10 identical cache:telemetry ticks -> 0 re-renders across the entire App tree
    act(() => {
      for (let i = 0; i < 10; i++) {
        dispatchSyntheticBridgeEvent('cache:telemetry', JSON.parse(JSON.stringify(snap)));
      }
    });
    expect(onRenderSpy.mock.calls.length).toBe(rendersBeforeTelemetry);

    // 2. Verify CacheTelemetryProvider isolates non-telemetry views even when cache:telemetry changes
    let consumerRenders = 0;
    let siblingRenders = 0;
    function TelemetryConsumer() {
      const { cacheSnapshot } = useCacheTelemetry();
      consumerRenders += 1;
      return <span data-testid="telemetry-consumer">{cacheSnapshot?.explorerSizeFormatted ?? 'none'}</span>;
    }
    function NonTelemetrySibling() {
      siblingRenders += 1;
      return <span data-testid="non-telemetry-sibling">static</span>;
    }
    function IsolatedHost() {
      return (
        <CacheTelemetryProvider>
          <TelemetryConsumer />
          <NonTelemetrySibling />
        </CacheTelemetryProvider>
      );
    }

    render(<IsolatedHost />);
    await waitFor(() => {
      expect(screen.getByTestId('telemetry-consumer')).toHaveTextContent(snap.explorerSizeFormatted);
    });
    const baseConsumerRenders = consumerRenders;
    const baseSiblingRenders = siblingRenders;

    act(() => {
      for (let i = 0; i < 10; i++) {
        dispatchSyntheticBridgeEvent('cache:telemetry', JSON.parse(JSON.stringify(snap)));
      }
    });
    expect(consumerRenders).toBe(baseConsumerRenders);
    expect(siblingRenders).toBe(baseSiblingRenders);

    act(() => {
      dispatchSyntheticBridgeEvent('cache:telemetry', {
        ...snap,
        explorerSizeBytes: snap.explorerSizeBytes + 10_485_760,
        explorerSizeFormatted: '946 MB',
      });
    });
    await waitFor(() => {
      expect(screen.getByTestId('telemetry-consumer')).toHaveTextContent('946 MB');
    });
    expect(consumerRenders).toBeGreaterThan(baseConsumerRenders);
    expect(siblingRenders).toBe(baseSiblingRenders);
  });

  it('ScheduleView loads with 1 getState call, preserves drafts & rolls back failed setEnabled, migrates drives on resetPreferences, and swaps drive grid CSS correctly', async () => {
    const user = userEvent.setup();
    const { bridge } = await import('./lib/bridge');
    const getStateSpy = vi.spyOn(bridge.schedule, 'getState');
    const getProgressSpy = vi.spyOn(bridge.schedule, 'getProgress');

    render(<App />);
    await waitFor(() => {
      expect(screen.getByText('ON')).toBeInTheDocument();
    });
    getStateSpy.mockClear();
    getProgressSpy.mockClear();

    await user.click(screen.getByRole('button', { name: /^Schedule$/i }));
    await screen.findByRole('heading', { name: /Scheduled Preloading/i });

    expect(getProgressSpy).toHaveBeenCalledTimes(0);
    expect(getStateSpy).toHaveBeenCalledTimes(1);
    getStateSpy.mockRestore();
    getProgressSpy.mockRestore();

    // Edit unsaved custom paths draft, then toggle Task Enabled when setEnabled fails -> draft intact & switch rolls back
    const customPaths = screen.getByLabelText(/Custom Paths/i) as HTMLTextAreaElement;
    await user.type(customPaths, '\nE:\\UnsavedScheduleDraft');
    const enableSwitch = screen.getByRole('switch', { name: /Task Enabled/i });
    expect(enableSwitch).toBeChecked();

    const currentSched = await bridge.schedule.getState();
    const setEnabledSpy = vi.spyOn(bridge.schedule, 'setEnabled').mockResolvedValueOnce({
      ok: false,
      message: 'Task toggle denied.',
      state: currentSched,
    });
    await user.click(enableSwitch);
    expect((await screen.findAllByText(/Task toggle denied\./i)).length).toBeGreaterThanOrEqual(1);
    expect(enableSwitch).toBeChecked();
    expect(customPaths.value).toContain('E:\\UnsavedScheduleDraft');
    setEnabledSpy.mockRestore();

    // Toggle Drive Selection OFF -> transfers D:\ into Custom Paths, then Reset Display Defaults restores D:\ back into grid
    await user.click(screen.getByRole('switch', { name: /Enable Drive Selection/i }));
    expect(customPaths.value).toContain('D:\\');
    await user.click(screen.getByRole('button', { name: /Reset Display Defaults/i }));
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /D:\\/i })).toHaveAttribute('aria-pressed', 'true');
    });

    // Check views.css has vertical column-flow and horizontal row-flow fixed
    expect(viewsCssRaw).toMatch(/\.ds-drive-grid-vertical\s*\{[^}]*grid-auto-flow:\s*column/s);
    expect(viewsCssRaw).toMatch(/\.ds-drive-grid-horizontal\s*\{[^}]*grid-auto-flow:\s*row/s);
  });

  it('UpdateModal clears stale progress on close/fail and PreloadView rapid preset clicks discard stale validations', async () => {
    const user = userEvent.setup();
    const { bridge } = await import('./lib/bridge');
    const { PreloadView } = await import('./views/PreloadView');

    render(<App />);
    // Wait for initial checkForUpdates() mount check to settle before dispatching synthetic update:available
    await waitFor(() => {
      expect(screen.getByText('ON')).toBeInTheDocument();
    });
    await act(async () => {
      await Promise.resolve();
    });

    // 1. Trigger update:available + update:progress, open UpdateModal, close -> re-open must NOT show stale progress
    act(() => {
      dispatchSyntheticBridgeEvent('update:available', {
        state: 'UpdateAvailable',
        currentVersion: '3.7.0',
        latestVersion: '3.8.0',
        releaseTag: 'v3.8.0',
        releasePageUrl: 'https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/tag/v3.8.0',
        hasInstallerAsset: true,
        installerFileName: 'WinThumbsPreloader-Setup-3.8.0.exe',
        installerSize: 15_728_640,
        isUpdateAvailable: true,
      });
      dispatchSyntheticBridgeEvent('update:progress', { percent: 55, status: 'Downloading 55%...' });
    });

    await user.click(await screen.findByRole('button', { name: /Update Available/i }));
    await screen.findByRole('heading', { name: /Application Update/i });
    expect(screen.getByText('Downloading 55%...')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: /^Dismiss$/i }));
    await user.click(await screen.findByRole('button', { name: /Update Available/i }));
    await screen.findByRole('heading', { name: /Application Update/i });
    expect(screen.queryByText('Downloading 55%...')).not.toBeInTheDocument();

    // 2. PreloadView rapid preset switching: slow preset A followed immediately by fast preset B keeps only B's queue
    let resolveSlowA!: (val: Awaited<ReturnType<typeof bridge.preload.validatePaths>>) => void;
    let resolveFastB!: (val: Awaited<ReturnType<typeof bridge.preload.validatePaths>>) => void;
    const validateSpy = vi.spyOn(bridge.preload, 'validatePaths')
      .mockImplementationOnce(() => new Promise((r) => { resolveSlowA = r; }))
      .mockImplementationOnce(() => new Promise((r) => { resolveFastB = r; }));

    const getStateSpy = vi.spyOn(bridge.preload, 'getState').mockResolvedValueOnce({
      defaultMultithreaded: true,
      defaultThreadCount: 0,
      invalidLaunchPathWarning: null,
      savedPresets: [
        { name: 'SlowA', paths: ['C:\\SlowA'], recursive: true, multiThreaded: true, threads: 0, maximumInstances: 0, method: 'Sequentially' },
        { name: 'FastB', paths: ['D:\\FastB'], recursive: false, multiThreaded: true, threads: 4, maximumInstances: 0, method: 'Sequentially' },
      ],
    });

    render(<PreloadView initialLaunchWarning={null} onNotify={vi.fn()} />);
    const loadButtons = await screen.findAllByRole('button', { name: /^Load$/i });
    await user.click(loadButtons[0]);
    await user.click(loadButtons[1]);

    resolveFastB({ items: [{ input: 'D:\\FastB', normalizedPath: 'D:\\FastB', valid: true, isNetwork: false }] });
    expect(await screen.findByText('D:\\FastB')).toBeInTheDocument();

    resolveSlowA({ items: [{ input: 'C:\\SlowA', normalizedPath: 'C:\\SlowA', valid: true, isNetwork: false }] });
    await new Promise((r) => setTimeout(r, 30));
    expect(screen.queryByText('C:\\SlowA')).not.toBeInTheDocument();
    expect(screen.getByText('D:\\FastB')).toBeInTheDocument();

    validateSpy.mockRestore();
    getStateSpy.mockRestore();
  });

  it('ModalDialog with allowClose={false} sets closedby="none", prevents Escape cancel, and ignores backdrop pointer clicks even when lightDismiss={true}', () => {
    const onClose = vi.fn();
    const { container } = render(
      <ModalDialog
        open={true}
        title="Locked Update Dialog"
        onClose={onClose}
        allowClose={false}
        lightDismiss={true}
      >
        <p>Installing update...</p>
      </ModalDialog>
    );

    const dialog = container.querySelector('dialog') as HTMLDialogElement;
    expect(dialog).not.toBeNull();
    expect(dialog).toHaveAttribute('closedby', 'none');
    expect(
      within(dialog).getByRole('button', { name: /Close dialog/i })
    ).toBeDisabled();

    // Escape / cancel event must be prevented
    const cancelEvent = new Event('cancel', { cancelable: true });
    dialog.dispatchEvent(cancelEvent);
    expect(cancelEvent.defaultPrevented).toBe(true);
    expect(onClose).not.toHaveBeenCalled();

    // Backdrop pointer click outside dialog rect must be ignored even if lightDismiss={true}
    vi.spyOn(dialog, 'getBoundingClientRect').mockReturnValue({
      left: 100,
      right: 400,
      top: 100,
      bottom: 300,
      width: 300,
      height: 200,
      x: 100,
      y: 100,
      toJSON: () => ({}),
    });
    dialog.dispatchEvent(
      new MouseEvent('pointerdown', { bubbles: true, clientX: 10, clientY: 10 })
    );
    dialog.dispatchEvent(
      new MouseEvent('pointerup', { bubbles: true, clientX: 10, clientY: 10 })
    );
    expect(dialog).toHaveAttribute('open');
    expect(onClose).not.toHaveBeenCalled();
  });

  it('Shell sidebar cache health button keeps Open Cache Manager prefix with live status, size, and bucket count in aria-label', async () => {
    render(<App />);
    await waitFor(() => {
      expect(screen.getByText('ON')).toBeInTheDocument();
    });
    await act(async () => {
      await Promise.resolve();
    });
    const snap = await bridge.cache.getState();
    const expectedBuckets = snap.buckets.filter((b) => b.sizeBytes > 0).length;

    const healthBtn = await waitFor(() => {
      const btn = document.querySelector('.ds-sidebar-health') as HTMLButtonElement | null;
      expect(btn).not.toBeNull();
      expect(btn?.getAttribute('aria-label')).toContain(snap.explorerSizeFormatted);
      return btn!;
    });

    expect(healthBtn.getAttribute('aria-label')).toMatch(/^Open Cache Manager\b/i);
    expect(healthBtn.getAttribute('aria-label')).toContain('Synced');
    expect(healthBtn.getAttribute('aria-label')).toContain(`${expectedBuckets} Bucket`);

    // Push resetRecognized: true -> Reset Alert reflected in aria-label
    act(() => {
      dispatchSyntheticBridgeEvent('cache:telemetry', {
        ...snap,
        resetRecognized: true,
        explorerSizeFormatted: '120 MB',
      });
    });
    expect(healthBtn.getAttribute('aria-label')).toMatch(/^Open Cache Manager\b/i);
    expect(healthBtn.getAttribute('aria-label')).toContain('Reset Alert');
    expect(healthBtn.getAttribute('aria-label')).toContain('120 MB');

    // Push cache:progress -> live percentage reflected in aria-label
    act(() => {
      dispatchSyntheticBridgeEvent('cache:progress', {
        operation: 'backup',
        percent: 64,
      });
    });
    expect(healthBtn.getAttribute('aria-label')).toMatch(/^Open Cache Manager\b/i);
    expect(healthBtn.getAttribute('aria-label')).toContain('64%');
  });

  it('LiveAnnouncer mounts fresh keyed <span> nodes on duplicate identical polite & assertive notify(...) calls and ToastRegion has role="region"', async () => {
    const user = userEvent.setup();
    render(<App />);

    await user.click(screen.getByRole('button', { name: /^Settings$/i }));
    await user.click(await screen.findByRole('tab', { name: /^Extensions$/i }));

    const formatBtn = await screen.findByRole('button', { name: /Format Now/i });
    await user.click(formatBtn);

    const politeRegion = document.querySelector(
      '[role="status"][aria-live="polite"].visually-hidden'
    ) as HTMLElement | null;
    expect(politeRegion).not.toBeNull();
    const firstPoliteSpan = await waitFor(() => {
      const span = politeRegion!.querySelector('span');
      expect(span).not.toBeNull();
      expect(span).toHaveTextContent('Extensions formatted.');
      return span!;
    });

    // ToastRegion uses role="region" with accessible label Notifications
    expect(
      screen.getByRole('region', { name: /Notifications/i })
    ).toBeInTheDocument();

    // Duplicate identical polite notification -> fresh <span> node mounted
    await user.click(formatBtn);
    await waitFor(() => {
      const secondPoliteSpan = politeRegion!.querySelector('span');
      expect(secondPoliteSpan).not.toBeNull();
      expect(secondPoliteSpan).toHaveTextContent('Extensions formatted.');
      expect(secondPoliteSpan).not.toBe(firstPoliteSpan);
    });

    // Duplicate identical assertive (error) notification -> fresh <span> node in alert live region
    const saveSpy = vi
      .spyOn(bridge.settings, 'saveExtensions')
      .mockRejectedValue(new Error('Disk write protected.'));
    const saveBtn = screen.getByRole('button', { name: /Save Extensions/i });
    await user.click(saveBtn);

    const assertiveRegion = document.querySelector(
      '[role="alert"][aria-live="assertive"].visually-hidden'
    ) as HTMLElement | null;
    expect(assertiveRegion).not.toBeNull();
    const firstAssertiveSpan = await waitFor(() => {
      const span = assertiveRegion!.querySelector('span');
      expect(span).not.toBeNull();
      expect(span).toHaveTextContent('Disk write protected.');
      return span!;
    });

    await user.click(saveBtn);
    await waitFor(() => {
      const secondAssertiveSpan = assertiveRegion!.querySelector('span');
      expect(secondAssertiveSpan).not.toBeNull();
      expect(secondAssertiveSpan).toHaveTextContent('Disk write protected.');
      expect(secondAssertiveSpan).not.toBe(firstAssertiveSpan);
    });
    saveSpy.mockRestore();

    // Direct ToastRegion check
    const { unmount } = render(
      <ToastRegion
        toasts={[{ id: 't-1', tone: 'info', message: 'Direct toast' }]}
        onDismiss={vi.fn()}
      />
    );
    expect(screen.getAllByRole('region', { name: /Notifications/i }).length).toBeGreaterThanOrEqual(1);
    unmount();
  });

  it('defines WCAG 2.2 AA --ds-control-border contrast tokens, applies them to inputs/switches, and restores .ds-title:focus-visible ring', () => {
    expect(tokensCssRaw).toMatch(/--ds-control-border:\s*#767676\s*;/i);
    expect(tokensCssRaw).toMatch(/--ds-control-border:\s*#64748b\s*;/i);

    expect(primitivesCssRaw).toMatch(
      /\.ds-input,\s*\.ds-select,\s*\.ds-textarea\s*\{[^}]*border:\s*1px solid var\(--ds-control-border\)/s
    );
    expect(primitivesCssRaw).toMatch(
      /\.ds-switch-input\s*\{[^}]*border:\s*1px solid var\(--ds-control-border\)/s
    );

    const allStylesCssRaw = [baseCssRaw, layoutCssRaw, primitivesCssRaw, viewsCssRaw].join('\n');
    expect(allStylesCssRaw).not.toMatch(/\.ds-title:focus\s*\{[^}]*outline:\s*none/s);
    expect(baseCssRaw).toMatch(
      /\.ds-title:focus:not\(:focus-visible\)\s*\{[^}]*outline:\s*none/s
    );
    expect(baseCssRaw).toMatch(
      /\.ds-title:focus-visible\s*\{[^}]*outline:/s
    );
  });

  it('preserves host/user navigation to cache when slow bootstrap/schedule state settles later with initialView overview', async () => {
    const initialBootstrap = await bridge.getBootstrap();
    const initialSchedule = await bridge.schedule.getState();

    let resolveBootstrap!: (val: Awaited<ReturnType<typeof bridge.getBootstrap>>) => void;
    let resolveSchedule!: (val: Awaited<ReturnType<typeof bridge.schedule.getState>>) => void;

    const bootSpy = vi
      .spyOn(bridge, 'getBootstrap')
      .mockImplementationOnce(() => new Promise((r) => { resolveBootstrap = r; }));
    const schedSpy = vi
      .spyOn(bridge.schedule, 'getState')
      .mockImplementationOnce(() => new Promise((r) => { resolveSchedule = r; }));

    try {
      render(<App />);

      // Host dispatches shell:navigate to 'cache' before bootstrap & schedule settle
      act(() => {
        dispatchSyntheticBridgeEvent('shell:navigate', { view: 'cache' });
      });

      expect(
        await screen.findByRole('heading', { name: /Cache Manager/i })
      ).toBeInTheDocument();

      // Now slow getBootstrap and schedule.getState resolve with initialView='overview'
      await act(async () => {
        resolveBootstrap({ ...initialBootstrap, initialView: 'overview' });
        resolveSchedule(initialSchedule);
        await Promise.resolve();
        await Promise.resolve();
      });

      expect(
        screen.getByRole('heading', { name: /Cache Manager/i })
      ).toBeInTheDocument();
      expect(
        screen.queryByRole('heading', { name: /System Overview/i })
      ).not.toBeInTheDocument();
    } finally {
      bootSpy.mockRestore();
      schedSpy.mockRestore();
    }
  });

  it('applies fast getBootstrap initialView without waiting for slow schedule.getState', async () => {
    const initialBootstrap = await bridge.getBootstrap();
    const initialSchedule = await bridge.schedule.getState();

    let resolveSchedule!: (val: Awaited<ReturnType<typeof bridge.schedule.getState>>) => void;

    const bootSpy = vi
      .spyOn(bridge, 'getBootstrap')
      .mockResolvedValueOnce({ ...initialBootstrap, initialView: 'codecs' });
    const schedSpy = vi
      .spyOn(bridge.schedule, 'getState')
      .mockImplementationOnce(() => new Promise((r) => { resolveSchedule = r; }));

    try {
      render(<App />);

      expect(
        await screen.findByRole('heading', { name: /Thumbnail Codecs/i })
      ).toBeInTheDocument();

      await act(async () => {
        resolveSchedule(initialSchedule);
        await Promise.resolve();
      });
    } finally {
      bootSpy.mockRestore();
      schedSpy.mockRestore();
    }
  });
});
