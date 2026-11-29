import { useState } from 'react';
import { Download, Search } from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge } from '../components/StatusBadge';

export function ActivityPage() {
  const [keyword, setKeyword] = useState('');
  const [category, setCategory] = useState('all');
  const [severity, setSeverity] = useState('all');
  const [range, setRange] = useState('24h');

  const resetFilters = () => {
    setKeyword('');
    setCategory('all');
    setSeverity('all');
    setRange('24h');
  };

  return (
    <>
      <PageHeader
        title="Activity Log"
        subtitle="Centralized chronological history of monitoring events, diagnostics, maintenance, security actions, and updates"
        rightSlot={
          <button
            type="button"
            className="vergil-btn vergil-btn-secondary"
            disabled
            title="CSV, TXT, and HTML export are not implemented in this foundation release"
          >
            <Download size={14} />
            <span>Export log</span>
          </button>
        }
      />

      {/* Filter Bar */}
      <section
        className="vergil-panel"
        style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', justifyContent: 'space-between', gap: '10px', padding: '12px 14px' }}
      >
        <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: '8px', flex: 1 }}>
          <div style={{ position: 'relative', minWidth: '240px', flex: 1 }}>
            <Search
              size={14}
              color="#8B949E"
              style={{ position: 'absolute', left: '10px', top: '9px', pointerEvents: 'none' }}
              aria-hidden="true"
            />
            <input
              type="text"
              className="vergil-input"
              style={{ width: '100%', paddingLeft: '30px' }}
              placeholder="Filter events by keyword..."
              value={keyword}
              onChange={(e) => setKeyword(e.target.value)}
            />
          </div>

          <select
            className="vergil-select"
            aria-label="Filter by category"
            value={category}
            onChange={(e) => setCategory(e.target.value)}
          >
            <option value="all">Category: All</option>
            <option value="monitoring">Monitoring</option>
            <option value="diagnostics">Diagnostics</option>
            <option value="maintenance">Maintenance</option>
            <option value="security">Security &amp; Updates</option>
          </select>

          <select
            className="vergil-select"
            aria-label="Filter by severity"
            value={severity}
            onChange={(e) => setSeverity(e.target.value)}
          >
            <option value="all">Severity: All</option>
            <option value="info">Information</option>
            <option value="warning">Warning</option>
            <option value="critical">Critical</option>
          </select>

          <select
            className="vergil-select"
            aria-label="Filter by time range"
            value={range}
            onChange={(e) => setRange(e.target.value)}
          >
            <option value="24h">Last 24 hours</option>
            <option value="7d">Last 7 days</option>
            <option value="90d">Last 90 days</option>
          </select>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
          <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>0 events</span>
          <button type="button" className="vergil-btn vergil-btn-secondary" style={{ height: '28px', fontSize: '12px' }} onClick={resetFilters}>
            Reset filters
          </button>
        </div>
      </section>

      {/* Chronological Activity Table with separate Severity & Result columns */}
      <section className="vergil-table-wrap">
        <table className="vergil-table">
          <thead>
            <tr>
              <th>Timestamp</th>
              <th>Category</th>
              <th>Event</th>
              <th>Severity</th>
              <th>Result</th>
              <th>Action</th>
            </tr>
          </thead>
          <tbody>
            <tr>
              <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '32px 14px' }}>
                No activity events recorded. Local SQLite persistence and report exports (CSV, TXT, HTML) are not implemented yet.
              </td>
            </tr>
          </tbody>
        </table>

        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'space-between',
            padding: '10px 14px',
            borderTop: '1px solid var(--border-subtle)',
            fontSize: '12px',
            color: 'var(--text-secondary)'
          }}
        >
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <span>Local storage: Not initialized</span>
            <StatusBadge label="Empty" tone="neutral" />
          </div>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <button type="button" className="vergil-btn vergil-btn-secondary" style={{ height: '26px', fontSize: '11.5px' }} disabled>
              Previous
            </button>
            <button type="button" className="vergil-btn vergil-btn-secondary" style={{ height: '26px', fontSize: '11.5px' }} disabled>
              Next
            </button>
          </div>
        </div>
      </section>
    </>
  );
}
