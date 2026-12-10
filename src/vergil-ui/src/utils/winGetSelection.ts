import type { WinGetAvailableUpdate } from '../types/telemetry';

export function candidateKey(update: Pick<WinGetAvailableUpdate, 'packageId' | 'source' | 'availableVersion'>): string {
  return JSON.stringify([update.packageId.toLowerCase(), update.source.toLowerCase(), update.availableVersion]);
}

export function selectedUpdates(updates: WinGetAvailableUpdate[], keys: string[]): WinGetAvailableUpdate[] {
  return updates.filter(update => keys.includes(candidateKey(update)));
}
