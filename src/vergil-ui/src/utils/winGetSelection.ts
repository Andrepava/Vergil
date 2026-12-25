import type { WinGetAvailableUpdate } from '../types/telemetry';

export function candidateKey(update: WinGetAvailableUpdate): string {
  return JSON.stringify([update.packageId.toLowerCase(), update.source.toLowerCase(), update.installedVersion,
    update.availableVersion, update.retryOperationId]);
}

export function actionable(update: WinGetAvailableUpdate): boolean {
  return !update.isAmbiguous && update.selectable !== false && !update.retryOperationId &&
    (!update.selectionReason || update.selectionReason === 'InUse');
}

export function selectionCounts(updates: WinGetAvailableUpdate[]) {
  const selectable = updates.filter(actionable);
  const excluded = updates.filter(u => u.isAmbiguous || u.selectionReason === 'Pinned').length;
  return {
    offered: updates.length, actionable: selectable.length, excluded,
    blocked: updates.length - selectable.length - excluded,
    retryable: selectable.filter(u => u.selectionReason === 'InUse').length
  };
}

export function selectedUpdates(updates: WinGetAvailableUpdate[], keys: string[]): WinGetAvailableUpdate[] {
  return updates.filter(update => actionable(update) && keys.includes(candidateKey(update)));
}
