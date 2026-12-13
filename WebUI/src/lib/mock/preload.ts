import type {
  BulkPreset,
  PreloadInitialState,
  PreloadPathValidationItem,
  PreloadRunRequest,
} from '../types';
import { getMockState, type MockCommandHandler } from './state';

function validatePathItem(raw: string): PreloadPathValidationItem {
  const cleaned = raw.trim().replace(/^"+|"+$/g, '');
  const isUnc = cleaned.startsWith('\\\\');
  const isDrive = /^[a-zA-Z]:\\/.test(cleaned) || /^[a-zA-Z]:$/.test(cleaned);
  const looksInvalid =
    !cleaned ||
    cleaned.toLowerCase().includes('invalid') ||
    cleaned.toLowerCase().includes('missing') ||
    (!isUnc && !isDrive && !cleaned.startsWith('/'));

  const normalized = looksInvalid
    ? null
    : /^[a-zA-Z]:$/.test(cleaned)
      ? `${cleaned.toUpperCase()}\\`
      : cleaned;

  return {
    input: cleaned,
    normalizedPath: normalized,
    valid: !looksInvalid,
    isNetwork: isUnc || cleaned.toUpperCase().startsWith('Z:'),
  };
}

export const preloadHandlers: Record<string, MockCommandHandler> = {
  'dragDrop.resolve': (p) => {
    const rawPaths = Array.isArray(p.paths) ? (p.paths as string[]) : [];
    const items = rawPaths.map(validatePathItem);
    return {
      items,
      paths: items
        .filter((i) => i.valid && i.normalizedPath)
        .map((i) => i.normalizedPath as string),
    };
  },

  'preload.getState': () => {
    const state = getMockState();
    return {
      defaultMultithreaded: state.settings.general.multithreaded,
      defaultThreadCount: state.settings.general.threadCount,
      savedPresets: [...state.presets],
      invalidLaunchPathWarning: null,
    } satisfies PreloadInitialState;
  },

  'preload.pickFolder': () => ({
    cancelled: false,
    path: 'D:\\Photos\\2026',
    paths: ['D:\\Photos\\2026'],
  }),

  'preload.validatePaths': (p) => {
    const rawPaths = Array.isArray(p.paths) ? (p.paths as string[]) : [];
    return { items: rawPaths.map(validatePathItem) };
  },

  'preload.start': (p) => {
    const req = p as unknown as PreloadRunRequest;
    const items = (req.paths ?? []).map(validatePathItem);
    const validPaths = items
      .filter((i) => i.valid && i.normalizedPath)
      .map((i) => i.normalizedPath as string);
    const invalidPaths = items.filter((i) => !i.valid).map((i) => i.input);

    if (items.length === 0) {
      return {
        ok: false,
        requiresConfirmation: false,
        message: 'Please add at least one folder or file path to preload.',
        launchedPaths: [],
        invalidPaths: [],
      };
    }
    if (invalidPaths.length > 0 && validPaths.length === 0) {
      return {
        ok: false,
        requiresConfirmation: false,
        message: 'None of the provided paths exist or could be accessed.',
        launchedPaths: [],
        invalidPaths,
      };
    }
    if (invalidPaths.length > 0 && !req.skipInvalid) {
      return {
        ok: false,
        requiresConfirmation: true,
        message: `Some paths could not be found or accessed. Continue with the remaining ${validPaths.length} valid path(s)?`,
        launchedPaths: validPaths,
        invalidPaths,
      };
    }
    return {
      ok: true,
      requiresConfirmation: false,
      message: `Preloader started for ${validPaths.length} path(s).`,
      launchedPaths: validPaths,
      invalidPaths,
    };
  },

  'preload.savePreset': (p) => {
    const state = getMockState();
    const incoming = p as unknown as BulkPreset;
    const name = (incoming.name ?? '').trim();
    if (!name) {
      return {
        ok: false,
        message: 'Please enter a name for the preset.',
        savedPresets: [...state.presets],
      };
    }
    if (!incoming.paths || incoming.paths.length === 0) {
      return {
        ok: false,
        message: 'Please add at least one path before saving a preset.',
        savedPresets: [...state.presets],
      };
    }
    const normalized: BulkPreset = {
      name,
      paths: [...incoming.paths],
      recursive: Boolean(incoming.recursive),
      multiThreaded: Boolean(incoming.multiThreaded),
      threads: Number(incoming.threads ?? 0),
      maximumInstances: Number(incoming.maximumInstances ?? 0),
      method:
        incoming.method === 'Simultaneously' ? 'Simultaneously' : 'Sequentially',
    };
    const idx = state.presets.findIndex(
      (item) => item.name.toLowerCase() === name.toLowerCase()
    );
    if (idx >= 0) {
      state.presets[idx] = normalized;
    } else {
      state.presets.push(normalized);
    }
    state.presets.sort((a, b) => a.name.localeCompare(b.name));
    return {
      ok: true,
      message: `Preset '${name}' saved.`,
      savedPresets: [...state.presets],
    };
  },

  'preload.deletePreset': (p) => {
    const state = getMockState();
    const target = String(p.name ?? '').trim();
    const before = state.presets.length;
    state.presets = state.presets.filter(
      (item) => item.name.toLowerCase() !== target.toLowerCase()
    );
    const ok = state.presets.length < before;
    return {
      ok,
      message: ok ? `Preset '${target}' deleted.` : `Preset '${target}' not found.`,
      savedPresets: [...state.presets],
    };
  },

  'preload.exportPaths': () => ({
    ok: true,
    cancelled: false,
    path: 'C:\\Users\\Demo\\Documents\\BulkPreloaderPaths.txt',
    message: 'Paths exported.',
  }),

  'preload.exportPresets': () => ({
    ok: true,
    cancelled: false,
    path: 'C:\\Users\\Demo\\Documents\\BulkPreloaderPresets.json',
    message: 'Presets exported.',
  }),
};
