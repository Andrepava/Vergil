import { useEffect, useState } from 'react';
import { Search, X } from 'lucide-react';
import type { NavigationSectionId } from '../types/vergil';
import { useI18n } from '../i18n/I18nContext';

export interface NavItemDefinition {
  id: NavigationSectionId;
  label: string;
  description: string;
}

interface QuickJumpModalProps {
  isOpen: boolean;
  items: NavItemDefinition[];
  onClose: () => void;
  onSelect: (id: NavigationSectionId) => void;
}

export function QuickJumpModal({ isOpen, items, onClose, onSelect }: QuickJumpModalProps) {
  const { t } = useI18n();
  const [query, setQuery] = useState('');

  useEffect(() => {
    if (!isOpen) {
      setQuery('');
    }
  }, [isOpen]);

  useEffect(() => {
    if (!isOpen) {
      return;
    }

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        onClose();
      }
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [isOpen, onClose]);

  if (!isOpen) {
    return null;
  }

  const normalized = query.trim().toLowerCase();
  const filtered = items.filter(
    (item) =>
      item.label.toLowerCase().includes(normalized) ||
      item.description.toLowerCase().includes(normalized)
  );

  return (
    <div
      className="vergil-modal-backdrop"
      role="dialog"
      aria-modal="true"
      aria-label={t('shell.quickJump')}
      onClick={onClose}
    >
      <div className="vergil-modal" onClick={(e) => e.stopPropagation()}>
        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            gap: '8px',
            padding: '10px 12px',
            borderBottom: '1px solid var(--border-subtle)'
          }}
        >
          <Search size={15} color="#8B949E" aria-hidden="true" />
          <input
            autoFocus
            type="text"
            className="vergil-input"
            style={{ border: 'none', flex: 1, background: 'transparent', padding: 0 }}
            placeholder={t('shell.quickJumpPlaceholder')}
            value={query}
            onChange={(e) => setQuery(e.target.value)}
          />
          <button
            type="button"
            className="vergil-icon-btn"
            aria-label={t('shell.close')}
            onClick={onClose}
          >
            <X size={14} />
          </button>
        </div>

        <div style={{ padding: '8px', maxHeight: '300px', overflowY: 'auto' }}>
          {filtered.length === 0 ? (
            <div style={{ padding: '16px', textAlign: 'center', color: 'var(--text-secondary)', fontSize: '12px' }}>
              {t('shell.quickJumpEmpty')}
            </div>
          ) : (
            filtered.map((item) => (
              <button
                key={item.id}
                type="button"
                className="vergil-nav-item"
                style={{ justifyContent: 'space-between' }}
                onClick={() => {
                  onSelect(item.id);
                  onClose();
                }}
              >
                <span style={{ fontWeight: 500, color: 'var(--text-primary)' }}>{item.label}</span>
                <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{item.description}</span>
              </button>
            ))
          )}
        </div>
      </div>
    </div>
  );
}
