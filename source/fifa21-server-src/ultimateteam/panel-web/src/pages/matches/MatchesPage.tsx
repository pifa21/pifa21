import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { api } from '../../api/client';
import { href } from '../../app/router';
import { Badge } from '../../ui/Badge';
import { Button } from '../../ui/Button';
import { ConfirmDialog } from '../../ui/Dialog';
import { DataTable, type Column } from '../../ui/DataTable';
import { Field } from '../../ui/Field';
import { num } from '../../ui/format';
import { EmptyState, ErrorPanel, Loading, PageHeader, Section, Stat, Stats } from '../../ui/Layout';
import { useToast } from '../../ui/Toast';
import '../operations/operations-review.css';

// Match history (migration 189): every settled match of every club, recorded by the server at the match end.

interface Scorer { resourceId: number; name: string; goals: number; assists: number }
interface MatchRow {
  id: number; clubId: number; account: string; personaId?: number | null; playedAt: string; mode: string; endReason: string;
  goalsFor: number; goalsAgainst: number; outcome: 'win' | 'draw' | 'loss'; opponent?: string | null; scorers: Scorer[];
}
interface Totals { account: string; mode: string; played: number; won: number; drawn: number; lost: number; goalsFor: number; goalsAgainst: number }
interface MatchesReply { total: number; offset: number; limit: number; rows: MatchRow[]; totals: Totals[] }

const MODES: Record<string, string> = { rivals: 'Division Rivals', weekend_league: 'FUT Champions', squad_battles: 'Squad Battles', friendly: 'Friendly / other' };
const PAGE = 50;

export function MatchesPage() {
  const [account, setAccount] = useState('');
  const [mode, setMode] = useState('');
  const [outcome, setOutcome] = useState('');
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(0);
  const [remove, setRemove] = useState<MatchRow | null>(null);
  const toast = useToast();
  const params = new URLSearchParams({ offset: String(page * PAGE), limit: String(PAGE) });
  if (account) params.set('account', account);
  if (mode) params.set('mode', mode);
  if (outcome) params.set('outcome', outcome);
  if (search.trim()) params.set('q', search.trim());
  const query = useQuery({
    queryKey: ['matches', params.toString()],
    queryFn: ({ signal }) => api<MatchesReply>(`matches?${params}`, { signal }),
    refetchInterval: 30_000,
    retry: false,
  });
  const data = query.data;
  const accounts = [...new Set((data?.totals ?? []).map(row => row.account))].filter(Boolean).sort();
  const scoped = (data?.totals ?? []).filter(row => (!account || row.account.toLowerCase() === account.toLowerCase()) && (!mode || row.mode === mode));
  const sum = (key: keyof Totals) => scoped.reduce((total, row) => total + (row[key] as number), 0);
  const played = sum('played');
  const columns: Column<MatchRow>[] = [
    { key: 'when', header: 'Played', width: 150, cell: row => new Date(row.playedAt).toLocaleString([], { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit' }) },
    { key: 'account', header: 'Account', width: 140, cell: row => row.personaId ? <a href={href('players', row.personaId)}>{row.account}</a> : row.account },
    { key: 'mode', header: 'Competition', width: 150, cell: row => <Badge tone={row.mode === 'weekend_league' ? 'coin' : row.mode === 'rivals' ? 'pitch' : 'neutral'}>{MODES[row.mode] ?? row.mode}</Badge> },
    { key: 'opponent', header: 'Opponent', width: 140, cell: row => row.opponent ?? <span className="muted">CPU / unknown</span> },
    { key: 'score', header: 'Score', width: 80, align: 'center', cell: row => <span className="mono">{row.goalsFor} - {row.goalsAgainst}</span> },
    { key: 'result', header: 'Result', width: 80, cell: row => <Badge tone={row.outcome === 'win' ? 'pitch' : row.outcome === 'loss' ? 'red' : 'staged'}>{row.outcome.toUpperCase()}</Badge> },
    { key: 'scorers', header: 'Scorers', width: 220, cell: row => row.scorers.filter(s => s.goals > 0).map(s => s.goals > 1 ? `${s.name} ×${s.goals}` : s.name).join(', ') || '–' },
    { key: 'end', header: 'End', width: 90, cell: row => <span className="mono" title="How FIFA reported the end">{row.endReason}</span> },
    { key: 'remove', header: '', width: 90, cell: row => <Button size="sm" variant="ghost" onClick={() => setRemove(row)}>Remove</Button> },
  ];
  const pages = data ? Math.max(1, Math.ceil(data.total / PAGE)) : 1;
  return <div className="operations-review">
    <PageHeader title="Matches" description="Every finished match the server recorded (from Anti Revival 3.0.0 on), per account, with competition, score and scorers. Updates every 30 seconds."
      actions={<Button onClick={() => void query.refetch()} disabled={query.isFetching}>{query.isFetching ? 'Refreshing…' : 'Refresh'}</Button>} />
    {query.isError && <ErrorPanel what="Matches" error={query.error} onRetry={() => void query.refetch()} />}
    <Section title="Filter"><div className="logs-tools">
      <Field label="Account"><select value={account} onChange={event => { setAccount(event.target.value); setPage(0); }}>
        <option value="">All accounts</option>{accounts.map(name => <option key={name} value={name}>{name}</option>)}</select></Field>
      <Field label="Competition"><select value={mode} onChange={event => { setMode(event.target.value); setPage(0); }}>
        <option value="">All competitions</option>{Object.entries(MODES).map(([value, label]) => <option key={value} value={value}>{label}</option>)}</select></Field>
      <Field label="Result"><select value={outcome} onChange={event => { setOutcome(event.target.value); setPage(0); }}>
        <option value="">Any result</option><option value="win">Win</option><option value="draw">Draw</option><option value="loss">Loss</option></select></Field>
      <Field label="Search"><input type="search" placeholder="Account or opponent…" value={search} onChange={event => { setSearch(event.target.value); setPage(0); }} /></Field>
    </div></Section>
    {query.isPending ? <Loading /> : !data ? null : <>
      <Stats>
        <Stat label="Matches" value={num(played)} hint={account || mode ? 'for this filter' : 'all accounts'} />
        <Stat label="Won / drawn / lost" value={`${num(sum('won'))} / ${num(sum('drawn'))} / ${num(sum('lost'))}`} />
        <Stat label="Win rate" value={played ? `${Math.round(100 * sum('won') / played)}%` : '–'} />
        <Stat label="Goals for : against" value={`${num(sum('goalsFor'))} : ${num(sum('goalsAgainst'))}`} />
      </Stats>
      <Section title={`Match history (${num(data.total)})`} text="Removing a row only deletes that history record (for example a test match); it never changes coins, the club record or Rivals progress.">
        <DataTable rows={data.rows} fixedLayout rowKey={row => String(row.id)} columns={columns}
          empty={<EmptyState title="No recorded matches" text="Matches appear here after they are played on this server with Anti Revival 3.0.0 or newer. Older matches were never stored." />} />
        {pages > 1 && <div className="logs-tools">
          <Button size="sm" disabled={page === 0} onClick={() => setPage(page - 1)}>Previous</Button>
          <span>Page {page + 1} of {pages}</span>
          <Button size="sm" disabled={page + 1 >= pages} onClick={() => setPage(page + 1)}>Next</Button>
        </div>}
      </Section>
    </>}
    <ConfirmDialog open={remove !== null} onOpenChange={open => { if (!open) setRemove(null); }} variant="danger" confirmLabel="Remove record"
      title="Remove this match record?"
      text={remove ? `${remove.account} vs ${remove.opponent ?? 'CPU'}, ${remove.goalsFor}-${remove.goalsAgainst} (${MODES[remove.mode] ?? remove.mode}). Only the history row is deleted; coins, the club record and progress stay as they are.` : ''}
      onConfirm={async () => {
        if (!remove) return;
        await api(`matches/${remove.id}`, { method: 'DELETE' });
        toast('Match record removed.');
        setRemove(null);
        await query.refetch();
      }} />
  </div>;
}
