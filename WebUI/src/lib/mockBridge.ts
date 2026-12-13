import { cacheHandlers } from './mock/cache';
import { orphanHandlers } from './mock/orphan';
import { preloadHandlers } from './mock/preload';
import { scheduleHandlers } from './mock/schedule';
import { settingsHandlers } from './mock/settings';
import type { MockCommandHandler, MockEmitEvent } from './mock/state';
import { systemHandlers } from './mock/system';

export { resetMockState } from './mock/state';

const MOCK_HANDLERS: Record<string, MockCommandHandler> = {
  ...systemHandlers,
  ...preloadHandlers,
  ...cacheHandlers,
  ...orphanHandlers,
  ...scheduleHandlers,
  ...settingsHandlers,
};

export async function handleMockCommand<T>(
  cmd: string,
  payload: unknown,
  emitEvent?: MockEmitEvent
): Promise<T> {
  const handler = MOCK_HANDLERS[cmd];
  if (!handler) {
    throw new Error(`Unsupported mock IPC command: ${cmd}`);
  }
  const normalizedPayload =
    payload && typeof payload === 'object'
      ? (payload as Record<string, unknown>)
      : {};
  return handler(normalizedPayload, emitEvent) as T;
}
