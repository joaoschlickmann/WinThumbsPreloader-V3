import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

type MessageListener = (event: MessageEvent) => void;

describe('bridge IPC timeout handling', () => {
  let listeners: MessageListener[] = [];
  let postMessageSpy: ReturnType<typeof vi.fn>;
  let postFilesSpy: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    vi.resetModules();
    vi.useFakeTimers();
    listeners = [];
    postMessageSpy = vi.fn();
    postFilesSpy = vi.fn();
    window.chrome = {
      webview: {
        postMessage: postMessageSpy as (message: unknown) => void,
        postMessageWithAdditionalObjects: postFilesSpy as (
          message: unknown,
          additionalObjects: unknown[]
        ) => void,
        addEventListener: (_type, listener) => {
          listeners.push(listener);
        },
        removeEventListener: (_type, listener) => {
          listeners = listeners.filter((l) => l !== listener);
        },
      },
    };
  });

  afterEach(() => {
    vi.useRealTimers();
    delete window.chrome;
    vi.resetModules();
  });

  it('rejects regular commands such as cache.getState after 30s without a reply', async () => {
    const { bridge } = await import('../bridge');

    const pendingPromise = bridge.cache.getState();
    const expectation = expect(pendingPromise).rejects.toThrow(/IPC timeout after 30000ms for 'cache\.getState'/i);
    await vi.advanceTimersByTimeAsync(30_000);
    await expectation;
  });

  it('never times out long-running commands like cache.backup and resolves on late host reply', async () => {
    const { bridge, TRUSTED_ORIGIN } = await import('../bridge');

    let settled = false;
    const backupPromise = bridge.cache.backup().then((res) => {
      settled = true;
      return res;
    });

    await vi.advanceTimersByTimeAsync(300_000);
    expect(settled).toBe(false);
    expect(postMessageSpy).toHaveBeenCalledTimes(1);

    const posted = postMessageSpy.mock.calls[0][0] as { id: string; cmd: string };
    expect(posted.cmd).toBe('cache.backup');

    const reply = new MessageEvent('message', {
      origin: TRUSTED_ORIGIN,
      data: {
        id: posted.id,
        ok: true,
        data: { ok: true, message: 'Backup complete', snapshot: null },
      },
    });
    for (const listener of listeners) {
      listener(reply);
    }

    await expect(backupPromise).resolves.toEqual({
      ok: true,
      message: 'Backup complete',
      snapshot: null,
    });
    expect(settled).toBe(true);
  });

  it('supports timeoutMs: null on invokeWithFiles even past 30s', async () => {
    const { invokeWithFiles, TRUSTED_ORIGIN } = await import('../bridge');

    let settled = false;
    const file = new File(['abc'], 'ext.txt', { type: 'text/plain' });
    const promise = invokeWithFiles<{ ok: boolean }>(
      'settings.importDroppedExtensions',
      null,
      [file],
      { timeoutMs: null }
    ).then((res) => {
      settled = true;
      return res;
    });

    await vi.advanceTimersByTimeAsync(120_000);
    expect(settled).toBe(false);
    expect(postFilesSpy).toHaveBeenCalledTimes(1);

    const posted = postFilesSpy.mock.calls[0][0] as { id: string };
    const reply = new MessageEvent('message', {
      origin: TRUSTED_ORIGIN,
      data: { id: posted.id, ok: true, data: { ok: true } },
    });
    for (const listener of listeners) {
      listener(reply);
    }

    await expect(promise).resolves.toEqual({ ok: true });
  });
});
