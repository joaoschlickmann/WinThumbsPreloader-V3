import type { StatusTone } from '../components/ui/StatusPill';

export type NotifyFn = (
  tone: 'info' | 'warning' | 'error',
  message: string
) => void;

const KB = 1024;
const MB = KB * 1024;
const GB = MB * 1024;

export function formatShortIso(
  iso: string | null | undefined,
  options?: {
    emptyLabel?: string;
    invalidFallback?: 'emptyLabel' | 'raw';
    format?: 'medium' | 'compact';
  }
): string {
  const emptyLabel = options?.emptyLabel ?? 'Never';
  if (!iso) return emptyLabel;
  try {
    const parsed = new Date(iso);
    if (Number.isNaN(parsed.getTime())) {
      return options?.invalidFallback === 'raw' ? iso : emptyLabel;
    }
    if (options?.format === 'compact') {
      return parsed.toLocaleString('en-US', {
        month: 'short',
        day: 'numeric',
        hour: 'numeric',
        minute: '2-digit',
      });
    }
    return parsed.toLocaleString('en-US', {
      dateStyle: 'medium',
      timeStyle: 'short',
    });
  } catch {
    return options?.invalidFallback === 'raw' ? iso : emptyLabel;
  }
}

export function getFolderStatusTone(
  status: string | undefined,
  writableTone: StatusTone = 'ok'
): StatusTone {
  switch (status) {
    case 'Writable':
    case 'WillBeCreated':
      return writableTone;
    case 'WritableAdmin':
    case 'WillBeCreatedAdmin':
      return 'warning';
    case 'NotWritable':
    case 'InvalidPath':
      return 'error';
    default:
      return 'neutral';
  }
}

export function formatBytes(
  bytes: number,
  format: 'Auto' | 'KB' | 'MB' | 'GB' | string = 'MB',
  options?: {
    zeroLabel?: string;
    fixedDecimals?: number;
  }
): string {
  if (!bytes || bytes <= 0) {
    return options?.zeroLabel ?? '0.00 MB';
  }
  const kb = bytes / KB;
  const mb = bytes / MB;
  const gb = bytes / GB;

  if (options?.fixedDecimals !== undefined) {
    if (format === 'KB') return `${kb.toFixed(options.fixedDecimals)} KB`;
    if (format === 'GB') return `${gb.toFixed(options.fixedDecimals)} GB`;
    return `${mb.toFixed(options.fixedDecimals)} MB`;
  }

  switch (format) {
    case 'KB':
      return `${Math.round(kb).toLocaleString('en-US')} KB`;
    case 'GB':
      return `${gb.toFixed(2)} GB`;
    case 'Auto':
      if (gb >= 1) return `${gb.toFixed(2)} GB`;
      if (mb >= 1) return `${mb.toFixed(mb < 10 ? 2 : 1)} MB`;
      return `${kb.toFixed(1)} KB`;
    case 'MB':
    default:
      return `${mb.toFixed(mb < 10 ? 2 : mb < 100 ? 1 : 0)} MB`;
  }
}

export function formatBucketSizeMb(bytes: number): string {
  if (bytes <= 0) return '0 MB';
  return formatBytes(bytes, bytes < MB ? 'KB' : 'MB', {
    zeroLabel: '0 MB',
    fixedDecimals: 0,
  });
}

export function formatInstallerSize(bytes: number): string {
  return formatBytes(bytes, 'MB', {
    zeroLabel: '',
    fixedDecimals: 1,
  });
}

export function formatDuration(seconds: number): string {
  const total = Math.max(0, Math.round(seconds));
  const hrs = Math.floor(total / 3600);
  const mins = Math.floor((total % 3600) / 60);
  const secs = total % 60;
  if (hrs > 0) {
    return `${hrs}h ${String(mins).padStart(2, '0')}m ${String(secs).padStart(2, '0')}s`;
  }
  if (mins > 0) {
    return `${mins}m ${String(secs).padStart(2, '0')}s`;
  }
  return `${secs}s`;
}

export async function copyWithToast(
  value: string,
  successMessage: string,
  onNotify: NotifyFn
): Promise<void> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(value);
      onNotify('info', successMessage);
    }
  } catch {
    onNotify('warning', 'Clipboard access is unavailable.');
  }
}
