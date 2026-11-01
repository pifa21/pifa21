import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { api } from '../../api/client';
import { Badge } from '../../ui/Badge';
import { Button } from '../../ui/Button';
import { DataTable, type Column } from '../../ui/DataTable';
import { Field } from '../../ui/Field';
import { num } from '../../ui/format';
import { EmptyState, ErrorPanel, Loading, PageHeader, Section } from '../../ui/Layout';
import './operations-review.css';

// The administrator activity log (logs/panel-audit.jsonl): every change, refusal, sign-in and sign-out.

interface AuditRow { at: string; admin?: string | null; role?: string | null; remote?: string | null; action: string; status: number; detail?: string | null; request?: unknown }
interface AuditReply { total: number; file: string; rows: AuditRow[] }

export function AuditPage() {
  const [search, setSearch] = useState('');
  const [limit, setLimit] = useState(200);
  const [open, setOpen] = useState<AuditRow | null>(null);
  const query = useQuery({
    queryKey: ['audit', search, limit],
    queryFn: ({ signal }) => api<AuditReply>(`audit?limit=${limit}${search.trim() ? `&q=${encodeURIComponent(search.trim())}` : ''}`, { signal }),
    refetchInterval: 15_000,
    retry: false,
  });
  const columns: Column<AuditRow>[] = [
    { key: 'at', header: 'When', width: 160, sort: row => row.at, cell: row => <span title={row.at}>{new Date(row.at).toLocaleString()}</span> },
    { key: 'admin', header: 'Administrator', width: 140, sort: row => row.admin, cell: row => <>{row.admin ?? '–'} {row.role === 'viewer' && <Badge>viewer</Badge>}</> },
    { key: 'action', header: 'Action', width: 320, sort: row => row.action, cell: row => <span className="mono">{row.action}</span> },
    { key: 'status', header: 'Result', width: 110, sort: row => row.status, cell: row => <Badge tone={row.status < 300 ? 'pitch' : row.status === 403 || row.status === 401 || row.status === 429 ? 'red' : 'flare'}>{row.status < 300 ? 'Done' : `Refused ${row.status}`}</Badge> },
    { key: 'detail', header: 'Detail', width: 260, cell: row => row.detail ?? '' },
    { key: 'more', header: '', width: 80, cell: row => row.request ? <Button size="sm" variant="ghost" onClick={() => setOpen(open === row ? null : row)}>{open === row ? 'Hide' : 'Request'}</Button> : null },
  ];
  return <div className="operations-review">
    <PageHeader title="Admin log" description="Every change made in this panel, by whom and when, including refused attempts, sign-ins and sign-outs. Passwords are never recorded."
      actions={<Button onClick={() => void query.refetch()} disabled={query.isFetching}>{query.isFetching ? 'Refreshing…' : 'Refresh'}</Button>} />
    {query.isError && <ErrorPanel what="The admin log" error={query.error} onRetry={() => void query.refetch()} />}
    <Section title="Filter"><div className="logs-tools">
      <Field label="Search"><input type="search" placeholder="Administrator, action, player id…" value={search} onChange={event => setSearch(event.target.value)} /></Field>
      <Field label="Show"><select value={limit} onChange={event => setLimit(Number(event.target.value))}>
        {[100, 200, 500, 2000].map(value => <option key={value} value={value}>Last {value}</option>)}</select></Field>
    </div></Section>
    {query.isPending ? <Loading /> : !query.data ? null : <Section title={`Activity (${num(query.data.rows.length)} of ${num(query.data.total)})`} text={`Stored in ${query.data.file}.`}>
      <DataTable rows={query.data.rows} pageSize={50} fixedLayout rowKey={row => `${row.at}:${row.action}:${row.status}`} columns={columns}
        empty={<EmptyState title="No activity recorded yet" text="Changes appear here as soon as an administrator makes one." />} />
      {open && <pre className="mono" style={{ whiteSpace: 'pre-wrap', fontSize: 12 }}>{JSON.stringify(open.request, null, 2)}</pre>}
    </Section>}
  </div>;
}
