import { useCallback, useRef, useState, type DragEvent } from 'react';
import { resolveDroppedPreloadPaths } from '../lib/dropPaths';
import type { PreloadPathValidationItem } from '../lib/types';

export interface UseDropzoneOptions {
  onItems: (items: PreloadPathValidationItem[]) => void;
  onError: (message: string) => void;
  errorMessage?: string;
}

export function useDropzone<T extends HTMLElement = HTMLButtonElement>({
  onItems,
  onError,
  errorMessage = 'Failed to resolve dropped items.',
}: UseDropzoneOptions) {
  const [dragging, setDragging] = useState(false);
  const dragDepthRef = useRef(0);

  const onDragEnter = useCallback((event: DragEvent<T>) => {
    event.preventDefault();
    dragDepthRef.current += 1;
    setDragging(true);
  }, []);

  const onDragOver = useCallback((event: DragEvent<T>) => {
    event.preventDefault();
    if (event.dataTransfer) {
      event.dataTransfer.dropEffect = 'copy';
    }
    setDragging(true);
  }, []);

  const onDragLeave = useCallback(() => {
    dragDepthRef.current = Math.max(0, dragDepthRef.current - 1);
    if (dragDepthRef.current === 0) {
      setDragging(false);
    }
  }, []);

  const onDrop = useCallback(
    async (event: DragEvent<T>) => {
      event.preventDefault();
      event.stopPropagation();
      dragDepthRef.current = 0;
      setDragging(false);

      try {
        const items = await resolveDroppedPreloadPaths(event.dataTransfer);
        if (items.length > 0) {
          onItems(items);
        }
      } catch (err) {
        onError(err instanceof Error ? err.message : errorMessage);
      }
    },
    [errorMessage, onError, onItems]
  );

  return {
    dragging,
    dropzoneProps: {
      'data-dragging': dragging,
      onDragEnter,
      onDragOver,
      onDragLeave,
      onDrop,
    },
  };
}
