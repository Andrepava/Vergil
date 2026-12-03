import { createContext, useContext, useEffect, useMemo, type ReactNode } from 'react';
import type { AppLanguage, AppNotification, UnitSystem } from '../types/telemetry';
import { translateMessage, type TranslationKey } from './translations';
import { localizeNotificationParams, localizeRuntimeText } from './domainLocalizer';
import { syncDocumentLanguage } from '../utils/modalAccessibility';
import {
  formatBytesCompact,
  formatBytesGiB,
  formatBytesMiB,
  formatMetricWithUnit,
  formatNetworkRate,
  formatNumberLocale,
  formatTimestampDateTime,
  formatTimestampTime,
  setDisplayFormattingPreferences
} from '../utils/formatters';

export interface I18nContextValue {
  language: AppLanguage;
  locale: 'en-US' | 'it-IT';
  unitSystem: UnitSystem;
  t: (key: TranslationKey, params?: Record<string, string | number>) => string;
  localizeNotification: (notification: AppNotification) => { title: string; message: string };
  formatNumber: (value: number | null | undefined, decimals?: number) => string;
  formatBytesGiB: (bytes: number | null | undefined, decimals?: number) => string;
  formatBytesMiB: (bytes: number | null | undefined) => string;
  formatBytesCompact: (bytes: number | null | undefined) => string;
  formatNetworkRate: (kibPerSec: number | null | undefined) => string;
  formatMetricWithUnit: typeof formatMetricWithUnit;
  formatTime: (iso: string | null | undefined) => string;
  formatDateTime: (iso: string | null | undefined) => string;
}

const I18nContext = createContext<I18nContextValue | null>(null);

interface I18nProviderProps {
  language: AppLanguage;
  unitSystem: UnitSystem;
  children: ReactNode;
}

export function I18nProvider({ language, unitSystem, children }: I18nProviderProps) {
  // Synchronously update global formatter preferences and document language before rendering children
  // so direct formatter calls and screen-reader/HTML language metadata match immediately.
  setDisplayFormattingPreferences(language, unitSystem);
  syncDocumentLanguage(language);

  useEffect(() => {
    syncDocumentLanguage(language);
  }, [language]);

  const value = useMemo<I18nContextValue>(() => {
    const locale: 'en-US' | 'it-IT' = language === 'it' ? 'it-IT' : 'en-US';
    return {
      language,
      locale,
      unitSystem,
      t: (key, params) => translateMessage(language, key, params),
      localizeNotification: (n) => {
        const localizedParams = localizeNotificationParams(language, n.parameters ?? {});
        return {
          title: translateMessage(language, n.titleKey, localizedParams, localizeRuntimeText(language, n.title)),
          message: translateMessage(language, n.messageKey, localizedParams, localizeRuntimeText(language, n.message))
        };
      },
      formatNumber: (v, decimals = 1) => formatNumberLocale(v, decimals, locale),
      formatBytesGiB: (b, decimals = 1) => formatBytesGiB(b, decimals, unitSystem, locale),
      formatBytesMiB: (b) => formatBytesMiB(b, unitSystem, locale),
      formatBytesCompact: (b) => formatBytesCompact(b, unitSystem, locale),
      formatNetworkRate: (kib) => formatNetworkRate(kib, unitSystem, locale),
      formatMetricWithUnit: (metric, decimals = 1) => formatMetricWithUnit(metric, decimals, unitSystem, locale),
      formatTime: (iso) => formatTimestampTime(iso, locale),
      formatDateTime: (iso) => formatTimestampDateTime(iso, locale)
    };
  }, [language, unitSystem]);

  return <I18nContext.Provider value={value}>{children}</I18nContext.Provider>;
}

export function useI18n(): I18nContextValue {
  const ctx = useContext(I18nContext);
  if (!ctx) {
    throw new Error('useI18n must be used within an I18nProvider');
  }
  return ctx;
}
