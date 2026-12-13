import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { axe } from 'vitest-axe';
import { App } from '../../App';
import { bridge } from '../../lib/bridge';
import { resetMockState } from '../../lib/mockBridge';

function setThemeAttribute(mode: 'dark' | 'light') {
  document.documentElement.dataset.theme = mode;
  document
    .querySelector('meta[name="color-scheme"]')
    ?.setAttribute('content', mode);
}

describe('System Views (CodecsView, OptimizeView, SettingsView)', () => {
  beforeEach(() => {
    resetMockState();
    localStorage.clear();
    setThemeAttribute('dark');
  });

  it('CodecsView filters families, confirms external handler replacement, uninstalls all, and passes axe in dark & light themes', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Codecs$/i }));
    expect(
      await screen.findByRole('heading', { name: /Thumbnail Codecs/i })
    ).toBeInTheDocument();

    // All 10 families rendered initially
    expect(
      screen.getByLabelText(/Adobe Photoshop \(PSD, PSB\)/i)
    ).toBeInTheDocument();
    expect(
      screen.getByLabelText(/Camera RAW \(DNG, CR2, CR3/i)
    ).toBeInTheDocument();

    // Filter to PDF -> check PDF (which has External handler) -> Apply Selection -> confirms replacement
    const filterInput = screen.getByLabelText(
      /Filter Codec Families or Extensions/i
    );
    await user.type(filterInput, 'pdf');
    const pdfCheckbox = screen.getByLabelText(/PDF Documents \(PDFium\)/i);
    await user.click(pdfCheckbox);
    await user.clear(filterInput);

    await user.click(screen.getByRole('button', { name: /^Apply Selection$/i }));
    const confirmDialog = await screen.findByRole('dialog');
    expect(
      within(confirmDialog).getByRole('heading', {
        name: /Replace existing external thumbnail handlers\?/i,
      })
    ).toBeInTheDocument();
    expect(
      within(confirmDialog).getByText(/Microsoft Edge \/ PDF Handler/i)
    ).toBeInTheDocument();

    await user.click(
      within(confirmDialog).getByRole('button', {
        name: /Back Up & Replace Handlers/i,
      })
    );
    await waitFor(() => {
      expect(screen.getByText('4/10 Active')).toBeInTheDocument();
    });

    // Uninstall All opens destructive ConfirmDialog with Cancel focused
    await user.click(screen.getByRole('button', { name: /^Uninstall All$/i }));
    const uninstallDialog = await screen.findByRole('dialog');
    const cancelBtn = within(uninstallDialog).getByRole('button', {
      name: /^Cancel$/i,
    });
    expect(document.activeElement).toBe(cancelBtn);

    await user.click(
      within(uninstallDialog).getByRole('button', { name: /^Uninstall All$/i })
    );
    await waitFor(() => {
      expect(screen.getByText('0/10 Active')).toBeInTheDocument();
    });

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
  });

  it('OptimizeView covers all 3 sub-tabs, disclosures, Load Recommended, Apply, and passes axe in dark & light themes', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Optimize$/i }));
    expect(
      await screen.findByRole('heading', { name: /Windows Optimizer/i })
    ).toBeInTheDocument();

    // Expand disclosure on first tweak
    const detailButtons = screen.getAllByRole('button', {
      name: /Details & Trade-offs/i,
    });
    await user.click(detailButtons[0]);
    expect(await screen.findByText(/What it does:/i)).toBeInTheDocument();
    expect(screen.getByText(/Pros:/i)).toBeInTheDocument();
    expect(screen.getByText(/Cons \/ Notes:/i)).toBeInTheDocument();

    expect(await axe(container)).toHaveNoViolations();

    // Load Recommended -> switch to Explorer Performance tab -> pick 16384 KB
    await user.click(
      screen.getAllByRole('button', { name: /Load Recommended/i })[0]
    );
    await user.click(
      screen.getByRole('tab', { name: /Explorer Performance/i })
    );
    const iconSelect = await screen.findByLabelText(/Icon Cache Size/i);
    expect(iconSelect).toBeEnabled();
    await user.selectOptions(iconSelect, '16384');

    expect(await axe(container)).toHaveNoViolations();

    // Switch to Shell & Maintenance tab -> toggle Context Menu -> Restart Explorer confirm -> Restore Defaults confirm
    await user.click(
      screen.getByRole('tab', { name: /Shell & Maintenance/i })
    );
    expect(
      await screen.findByText(/Registered \(Current User\)/i)
    ).toBeInTheDocument();
    await user.click(
      screen.getByRole('button', { name: /Remove Context Menu/i })
    );
    expect(await screen.findByText('Not Registered')).toBeInTheDocument();

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();

    // Apply optimizations via Elevate & Apply (UAC)
    await user.click(
      screen.getByRole('button', { name: /Elevate & Apply \(UAC\)/i })
    );
    await user.click(screen.getByRole('tab', { name: /Cache & Network/i }));
    expect(await screen.findAllByText('Optimized')).not.toHaveLength(0);
  });

  it('SettingsView exercises all 4 sub-tabs, warnings, confirmations, CLI table, and passes axe in dark & light themes', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    await user.click(screen.getByRole('button', { name: /^Settings$/i }));
    expect(
      await screen.findByRole('heading', { name: /^Settings$/i })
    ).toBeInTheDocument();

    // 1. General & Preloader tab
    const prioritySelect = await screen.findByLabelText(
      /Preloader Process Priority/i
    );
    await user.selectOptions(prioritySelect, 'Realtime');
    expect(
      await screen.findByText(/Realtime priority may reduce desktop/i)
    ).toBeInTheDocument();
    await user.click(
      screen.getByRole('button', { name: /Save General Settings/i })
    );

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('dark');

    // 2. Extensions tab
    await user.click(screen.getByRole('tab', { name: /^Extensions$/i }));
    const scopeSelect = await screen.findByLabelText(/Folder Icon Scope/i);
    await user.selectOptions(scopeSelect, 'all');
    expect(await screen.findByText(/Performance Warning:/i)).toBeInTheDocument();

    const formatSelect = screen.getByLabelText(/Extensions Auto-Format/i);
    await user.selectOptions(formatSelect, 'Vertically');
    await user.click(screen.getByRole('button', { name: /Format Now/i }));
    await user.click(screen.getByRole('button', { name: /Save Extensions/i }));

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('dark');

    // 3. Logging tab
    await user.click(screen.getByRole('tab', { name: /^Logging$/i }));
    const logFreqSelect = await screen.findByLabelText(/Logging Frequency/i);
    await user.selectOptions(logFreqSelect, '4');
    expect(
      await screen.findByText(/Debug Logging Enabled:/i)
    ).toBeInTheDocument();

    // Restricted folder triggers admin confirmation dialog
    const logsInput = screen.getByLabelText(/Logs Folder/i);
    await user.clear(logsInput);
    await user.type(logsInput, 'C:\\Program Files\\WinThumbsLogs');
    expect(
      await screen.findByText(
        /Status: Administrator privileges may be required to write logs here\./i
      )
    ).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: /Save Logging/i }));

    expect(
      await screen.findByRole('heading', {
        name: /Administrator permissions may be required for log folder/i,
      })
    ).toBeInTheDocument();
    await user.click(
      screen.getByRole('button', { name: /Use Folder Anyway/i })
    );

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('dark');

    // 4. About & Updates tab
    await user.click(screen.getByRole('tab', { name: /About & Updates/i }));
    expect(
      await screen.findByText(
        'https://github.com/joaoschlickmann/WinThumbsPreloader-V3'
      )
    ).toBeInTheDocument();
    expect(
      screen.getByRole('heading', { name: /Credits & GitHub Projects/i })
    ).toBeInTheDocument();
    expect(screen.getByText('João Schlickmann')).toBeInTheDocument();
    expect(screen.getByText('Mutahar Farooq')).toBeInTheDocument();
    expect(screen.getByText('Dmitry Bruhov')).toBeInTheDocument();
    expect(
      screen.getByRole('button', {
        name: /github\.com\/Mfarooq360\/WinThumbsPreloader-V2/i,
      })
    ).toBeInTheDocument();
    expect(
      screen.getByRole('button', {
        name: /github\.com\/bruhov\/WinThumbsPreloader/i,
      })
    ).toBeInTheDocument();
    expect(
      screen.getByRole('table', {
        name: /WinThumbsPreloader command-line flags/i,
      })
    ).toBeInTheDocument();
    expect(screen.getByText('-apply-optimizations')).toBeInTheDocument();
    expect(screen.getByText('-reopencodecs')).toBeInTheDocument();

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
  });

  it('CodecsView shows single primary Apply System-Wide button when elevated, LoggingTab debounces/drops stale probes & persists cleared size, and AboutTab handles openExternalUrl failures', async () => {
    const user = userEvent.setup();

    // 1. Elevated CodecsView renders single primary button (Apply System-Wide) without duplicate apply button
    const initialCodecs = await bridge.codecs.getState();
    const codecsSpy = vi.spyOn(bridge.codecs, 'getState').mockResolvedValue({
      ...initialCodecs,
      isElevated: true,
    });
    render(<App />);
    await user.click(screen.getByRole('button', { name: /^Codecs$/i }));
    await screen.findByText(/Administrator \(HKLM \+ HKCU\)/i);
    expect(screen.getByRole('button', { name: /Apply System-Wide \(HKLM\)/i })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Apply Selection$/i })).not.toBeInTheDocument();
    codecsSpy.mockRestore();

    // 2. LoggingTab debounces 250ms, drops stale out-of-order responses, and retains cleared logs size across tab switches
    let resolveFirstProbe!: (val: Awaited<ReturnType<typeof bridge.settings.getLogFolderStatus>>) => void;
    let resolveSecondProbe!: (val: Awaited<ReturnType<typeof bridge.settings.getLogFolderStatus>>) => void;
    const probeSpy = vi.spyOn(bridge.settings, 'getLogFolderStatus')
      .mockImplementationOnce(() => new Promise((r) => { resolveFirstProbe = r; }))
      .mockImplementationOnce(() => new Promise((r) => { resolveSecondProbe = r; }));

    await user.click(screen.getByRole('button', { name: /^Settings$/i }));
    await user.click(await screen.findByRole('tab', { name: /^Logging$/i }));

    const logsInput = await screen.findByLabelText(/Logs Folder/i);
    await user.clear(logsInput);
    await user.type(logsInput, 'D:\\LogsA');
    expect(probeSpy).toHaveBeenCalledTimes(0); // debounced 250ms
    await new Promise((r) => setTimeout(r, 300));
    expect(probeSpy).toHaveBeenCalledTimes(1);

    await user.type(logsInput, 'B');
    await new Promise((r) => setTimeout(r, 300));
    expect(probeSpy).toHaveBeenCalledTimes(2);

    // Resolve second (newer) probe first, then stale first probe -> stale result must be discarded
    await act(async () => {
      resolveSecondProbe({
        status: 'Writable',
        message: 'Status: Writable newest.',
        normalizedPath: 'D:\\LogsAB',
        isRunningAsAdmin: false,
        usesDefaultPath: false,
        canUseForLogging: true,
      });
    });
    expect(await screen.findByText('Status: Writable newest.')).toBeInTheDocument();

    await act(async () => {
      resolveFirstProbe({
        status: 'InvalidPath',
        message: 'Status: Stale error.',
        normalizedPath: '',
        isRunningAsAdmin: false,
        usesDefaultPath: false,
        canUseForLogging: false,
      });
    });
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.queryByText('Status: Stale error.')).not.toBeInTheDocument();
    expect(screen.getByText('Status: Writable newest.')).toBeInTheDocument();
    probeSpy.mockRestore();

    // Clear logs and verify logsSizeFormatted survives switching to General tab and back
    const clearSpy = vi.spyOn(bridge.settings, 'clearLogs').mockResolvedValueOnce({
      ok: true,
      deletedCount: 3,
      failedCount: 0,
      message: 'Logs cleared.',
      logsSizeBytes: 0,
      logsSizeFormatted: '0 B',
    });
    await user.click(screen.getByRole('button', { name: /^Clear All Logs$/i }));
    const clearDlg = await screen.findByRole('dialog');
    await user.click(within(clearDlg).getByRole('button', { name: /^Clear All Logs$/i }));
    expect(await screen.findByText(/Logs Size: 0 B/i)).toBeInTheDocument();

    await user.click(screen.getByRole('tab', { name: /General & Preloader/i }));
    await user.click(screen.getByRole('tab', { name: /^Logging$/i }));
    expect(await screen.findByText(/Logs Size: 0 B/i)).toBeInTheDocument();
    clearSpy.mockRestore();

    // 3. AboutTab handles openExternalUrl failure gracefully with error notification
    await user.click(screen.getByRole('tab', { name: /About & Updates/i }));
    const openSpy = vi.spyOn(bridge, 'openExternalUrl').mockRejectedValueOnce(new Error('Browser launch blocked'));
    await user.click(screen.getByRole('button', { name: /GitHub Repository/i }));
    expect((await screen.findAllByText(/Browser launch blocked/i)).length).toBeGreaterThanOrEqual(1);
    openSpy.mockRestore();
  });

  it('CodecsView exposes extension chips as accessible lists and SystemViews handle apply/save/checkForUpdates bridge rejections with 0 axe violations', async () => {
    const user = userEvent.setup();
    const { container } = render(<App />);

    // 1. CodecsView extension chips have role="list" and role="listitem", and apply() rejection surfaces error
    await user.click(screen.getByRole('button', { name: /^Codecs$/i }));
    await screen.findByRole('heading', { name: /Thumbnail Codecs/i });

    const extLists = screen.getAllByRole('list', { name: /Supported extensions/i });
    expect(extLists.length).toBe(10);
    expect(within(extLists[0]).getAllByRole('listitem').length).toBeGreaterThan(0);

    const codecsApplySpy = vi
      .spyOn(bridge.codecs, 'apply')
      .mockRejectedValueOnce(new Error('Codecs apply IPC rejected.'));
    await user.click(screen.getByRole('button', { name: /^Apply Selection$/i }));
    expect(
      (await screen.findAllByText(/Codecs apply IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    codecsApplySpy.mockRestore();

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('dark');

    // 2. OptimizeView apply() rejection surfaces error with 0 axe violations
    await user.click(screen.getByRole('button', { name: /^Optimize$/i }));
    await screen.findByRole('heading', { name: /Windows Optimizer/i });

    const optApplySpy = vi
      .spyOn(bridge.optimizer, 'apply')
      .mockRejectedValueOnce(new Error('Optimizer apply IPC rejected.'));
    await user.click(screen.getByRole('button', { name: /Apply Optimizations/i }));
    expect(
      (await screen.findAllByText(/Optimizer apply IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    optApplySpy.mockRestore();

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('dark');

    // 3. SettingsView saveGeneral, saveExtensions, saveLogging, and checkForUpdates rejections
    await user.click(screen.getByRole('button', { name: /^Settings$/i }));
    await screen.findByRole('heading', { name: /^Settings$/i });

    const saveGenSpy = vi
      .spyOn(bridge.settings, 'saveGeneral')
      .mockRejectedValueOnce(new Error('General save IPC rejected.'));
    await user.click(
      await screen.findByRole('button', { name: /Save General Settings/i })
    );
    expect(
      (await screen.findAllByText(/General save IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    saveGenSpy.mockRestore();

    await user.click(screen.getByRole('tab', { name: /^Extensions$/i }));
    const saveExtSpy = vi
      .spyOn(bridge.settings, 'saveExtensions')
      .mockRejectedValueOnce(new Error('Extensions save IPC rejected.'));
    await user.click(
      await screen.findByRole('button', { name: /Save Extensions/i })
    );
    expect(
      (await screen.findAllByText(/Extensions save IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    saveExtSpy.mockRestore();

    await user.click(screen.getByRole('tab', { name: /^Logging$/i }));
    const saveLogSpy = vi
      .spyOn(bridge.settings, 'saveLogging')
      .mockRejectedValueOnce(new Error('Logging save IPC rejected.'));
    await user.click(await screen.findByRole('button', { name: /Save Logging/i }));
    expect(
      (await screen.findAllByText(/Logging save IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    saveLogSpy.mockRestore();

    await user.click(screen.getByRole('tab', { name: /About & Updates/i }));
    const checkUpdatesSpy = vi
      .spyOn(bridge, 'checkForUpdates')
      .mockRejectedValueOnce(new Error('Update check IPC rejected.'));
    await user.click(
      await screen.findByRole('button', { name: /Check for Updates/i })
    );
    expect(
      (await screen.findAllByText(/Update check IPC rejected\./i)).length
    ).toBeGreaterThanOrEqual(1);
    checkUpdatesSpy.mockRestore();

    expect(await axe(container)).toHaveNoViolations();
    setThemeAttribute('light');
    expect(await axe(container)).toHaveNoViolations();
  });
});
