import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

type MessageListener = (event: MessageEvent) => void;

describe('bridge WebView2 transport & production fail-closed guard', () => {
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

  const dispatchHostMessage = (event: MessageEvent) => {
    for (const listener of [...listeners]) {
      listener(event);
    }
  };

  it('correlates string JSON and object replies and ignores unknown IDs or malformed JSON', async () => {
    const { invoke, TRUSTED_ORIGIN } = await import('../bridge');

    const p1 = invoke<{ count: number }>('cache.getState', { ping: true });
    const p2 = invoke<string>('app.getBootstrap');

    expect(postMessageSpy).toHaveBeenCalledTimes(2);
    const req1 = postMessageSpy.mock.calls[0][0] as { id: string; cmd: string; payload: unknown };
    const req2 = postMessageSpy.mock.calls[1][0] as { id: string; cmd: string; payload: unknown };
    expect(req1.cmd).toBe('cache.getState');
    expect(req1.payload).toEqual({ ping: true });

    // Malformed JSON and unknown correlation IDs must be silently ignored
    dispatchHostMessage(new MessageEvent('message', { origin: TRUSTED_ORIGIN, data: '{not-valid-json' }));
    dispatchHostMessage(new MessageEvent('message', { origin: TRUSTED_ORIGIN, data: { id: 'unknown-id', ok: true, data: {} } }));

    // Stringified JSON reply for p1
    dispatchHostMessage(
      new MessageEvent('message', {
        origin: TRUSTED_ORIGIN,
        data: JSON.stringify({ id: req1.id, ok: true, data: { count: 42 } }),
      })
    );
    await expect(p1).resolves.toEqual({ count: 42 });

    // Failed host command rejects p2 with host error message (empty origin from native host allowed)
    dispatchHostMessage(
      new MessageEvent('message', {
        origin: '',
        data: { id: req2.id, ok: false, error: { code: 'invalid_payload', message: 'Bad args' } },
      })
    );
    await expect(p2).rejects.toThrow('Bad args');
  });

  it('ignores replies from untrusted or opaque null origins', async () => {
    const { invoke, TRUSTED_ORIGIN } = await import('../bridge');

    const pendingPromise = invoke<{ ok: boolean }>('app.quit', null, { timeoutMs: 1000 });
    const req = postMessageSpy.mock.calls[0][0] as { id: string };

    dispatchHostMessage(
      new MessageEvent('message', {
        origin: 'https://evil.example',
        data: { id: req.id, ok: true, data: { ok: false } },
      })
    );
    dispatchHostMessage(
      new MessageEvent('message', {
        origin: 'null',
        data: { id: req.id, ok: true, data: { ok: false } },
      })
    );

    // Neither spoofed reply settled the promise; trusted reply resolves it
    dispatchHostMessage(
      new MessageEvent('message', {
        origin: TRUSTED_ORIGIN,
        data: { id: req.id, ok: true, data: { ok: true } },
      })
    );
    await expect(pendingPromise).resolves.toEqual({ ok: true });
  });

  it('enforces configurable timeouts and cleans up when postMessage throws synchronously', async () => {
    const { invoke } = await import('../bridge');

    const fastTimeout = invoke('settings.getState', null, { timeoutMs: 150 });
    const timeoutExpectation = expect(fastTimeout).rejects.toThrow(/IPC timeout after 150ms for 'settings\.getState'/);
    await vi.advanceTimersByTimeAsync(150);
    await timeoutExpectation;

    postMessageSpy.mockImplementationOnce(() => {
      throw new Error('WebView2 detached');
    });
    await expect(invoke('app.getBootstrap')).rejects.toThrow('WebView2 detached');
  });

  it('fans out subscribed events, honors unsubscribe, and isolates throwing subscribers', async () => {
    const { subscribe, TRUSTED_ORIGIN } = await import('../bridge');

    const receivedA: number[] = [];
    const receivedB: number[] = [];
    const unsubThrowing = subscribe('cache:progress', () => {
      throw new Error('subscriber bug');
    });
    const unsubA = subscribe('cache:progress', (p) => receivedA.push(p.percent));
    const unsubB = subscribe('cache:progress', (p) => receivedB.push(p.percent));

    dispatchHostMessage(
      new MessageEvent('message', {
        origin: TRUSTED_ORIGIN,
        data: { event: 'cache:progress', payload: { operation: 'backup', percent: 10 } },
      })
    );
    expect(receivedA).toEqual([10]);
    expect(receivedB).toEqual([10]);

    unsubA();
    unsubThrowing();
    dispatchHostMessage(
      new MessageEvent('message', {
        origin: TRUSTED_ORIGIN,
        data: { event: 'cache:progress', payload: { operation: 'backup', percent: 20 } },
      })
    );
    expect(receivedA).toEqual([10]);
    expect(receivedB).toEqual([10, 20]);
    unsubB();
  });

  it('uses postMessageWithAdditionalObjects in invokeWithFiles and falls back to invoke when missing', async () => {
    const { invokeWithFiles, TRUSTED_ORIGIN } = await import('../bridge');

    const file = new File(['png'], 'sample.png', { type: 'image/png' });
    const pFiles = invokeWithFiles<{ count: number }>('dragDrop.resolve', { paths: [] }, [file]);
    expect(postFilesSpy).toHaveBeenCalledTimes(1);
    const req1 = postFilesSpy.mock.calls[0][0] as { id: string; cmd: string };
    expect(postFilesSpy.mock.calls[0][1]).toEqual([file]);
    dispatchHostMessage(
      new MessageEvent('message', {
        origin: TRUSTED_ORIGIN,
        data: { id: req1.id, ok: true, data: { count: 1 } },
      })
    );
    await expect(pFiles).resolves.toEqual({ count: 1 });

    // Remove postMessageWithAdditionalObjects -> falls back to postMessage
    delete window.chrome!.webview!.postMessageWithAdditionalObjects;
    const pFallback = invokeWithFiles<{ count: number }>('dragDrop.resolve', { paths: ['D:\\'] }, [file]);
    expect(postMessageSpy).toHaveBeenCalledTimes(1);
    const req2 = postMessageSpy.mock.calls[0][0] as { id: string; cmd: string };
    dispatchHostMessage(
      new MessageEvent('message', {
        origin: TRUSTED_ORIGIN,
        data: { id: req2.id, ok: true, data: { count: 2 } },
      })
    );
    await expect(pFallback).resolves.toEqual({ count: 2 });
  });

  it('fails closed in production when window.chrome.webview is unavailable', async () => {
    delete window.chrome;
    const origDev = import.meta.env.DEV;
    const origMode = import.meta.env.MODE;
    const envRecord = import.meta.env as Record<string, unknown>;
    envRecord.DEV = false;
    envRecord.MODE = 'production';

    try {
      const mod = await import('../bridge');
      expect(mod.HostBridgeUnavailableError).toBeDefined();

      await expect(mod.invoke('app.getBootstrap')).rejects.toBeInstanceOf(
        mod.HostBridgeUnavailableError
      );

      const file = new File(['x'], 'a.txt', { type: 'text/plain' });
      await expect(mod.invokeWithFiles('dragDrop.resolve', { paths: [] }, [file])).rejects.toBeInstanceOf(
        mod.HostBridgeUnavailableError
      );
    } finally {
      envRecord.DEV = origDev;
      envRecord.MODE = origMode;
    }
  });
});
