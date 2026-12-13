import { useCallback, useEffect, useState } from 'react';
import { bridge } from '../lib/bridge';
import type { ThemeMode } from '../lib/types';

export const THEME_STORAGE_KEY = 'wtp-theme';

function readStoredTheme(): ThemeMode | null {
  try {
    const val = localStorage.getItem(THEME_STORAGE_KEY);
    return val === 'dark' || val === 'light' ? val : null;
  } catch {
    return null;
  }
}

function persistThemePreference(mode: ThemeMode): void {
  try {
    if (mode === 'system') {
      localStorage.removeItem(THEME_STORAGE_KEY);
    } else {
      localStorage.setItem(THEME_STORAGE_KEY, mode);
    }
  } catch {
    // Ignore storage write restriction
  }
}

function getSystemPrefersDark(): boolean {
  try {
    return (
      typeof window !== 'undefined' &&
      typeof window.matchMedia === 'function' &&
      window.matchMedia('(prefers-color-scheme: dark)').matches
    );
  } catch {
    return true;
  }
}

export function resolveEffectiveTheme(mode: ThemeMode): 'dark' | 'light' {
  if (mode === 'dark' || mode === 'light') {
    return mode;
  }
  return getSystemPrefersDark() ? 'dark' : 'light';
}

function applyThemeToDom(mode: ThemeMode): 'dark' | 'light' {
  const effective = resolveEffectiveTheme(mode);
  if (typeof document !== 'undefined') {
    document
      .querySelector('meta[name="color-scheme"]')
      ?.setAttribute('content', mode === 'system' ? 'light dark' : mode);
    document.documentElement.dataset.theme = effective;
  }
  return effective;
}

export function useTheme(initialTheme?: ThemeMode) {
  const [themeMode, setThemeMode] = useState<ThemeMode>(
    () => readStoredTheme() ?? initialTheme ?? 'system'
  );
  const [systemDark, setSystemDark] = useState<boolean>(getSystemPrefersDark);

  const systemTheme: 'dark' | 'light' = systemDark ? 'dark' : 'light';
  const effectiveTheme: 'dark' | 'light' =
    themeMode === 'system' ? systemTheme : themeMode;

  useEffect(() => {
    applyThemeToDom(themeMode);
  }, [themeMode, systemDark]);

  // Listen to OS color-scheme changes without ever wiping an explicit user override
  useEffect(() => {
    if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') {
      return;
    }
    const mq = window.matchMedia('(prefers-color-scheme: dark)');
    const onChange = (event: MediaQueryListEvent) => setSystemDark(event.matches);
    mq.addEventListener('change', onChange);
    return () => mq.removeEventListener('change', onChange);
  }, []);

  // Stay in sync across windows/tabs via storage event
  useEffect(() => {
    if (typeof window === 'undefined') return;
    const onStorage = (event: StorageEvent) => {
      if (event.key !== THEME_STORAGE_KEY) return;
      const val = event.newValue;
      setThemeMode(val === 'light' || val === 'dark' ? val : 'system');
    };
    window.addEventListener('storage', onStorage);
    return () => window.removeEventListener('storage', onStorage);
  }, []);

  const syncBootstrapTheme = useCallback((serverTheme: ThemeMode) => {
    const stored = readStoredTheme();
    if (stored) {
      applyThemeToDom(stored);
      return;
    }
    setThemeMode(serverTheme);
    persistThemePreference(serverTheme);
    applyThemeToDom(serverTheme);
  }, []);

  const setTheme = useCallback(async (nextMode: ThemeMode) => {
    setThemeMode(nextMode);
    persistThemePreference(nextMode);
    applyThemeToDom(nextMode);
    try {
      await bridge.setTheme(nextMode);
    } catch {
      // Keep UI responsive even if host sync fails in standalone browser
    }
  }, []);

  return {
    themeMode,
    effectiveTheme,
    systemTheme,
    setTheme,
    syncBootstrapTheme,
  };
}
