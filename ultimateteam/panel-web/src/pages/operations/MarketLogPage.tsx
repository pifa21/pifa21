import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { api } from '../../api/client';
import { href } from '../../app/router';
import { Badge } from '../../ui/Badge';
import { Button } from '../../ui/Button';
import { DataTable, type Column } from '../../ui/DataTable';
import { ConfirmDialog } from '../../ui/Dialog';
import { Field } from '../../ui/Field';
import { ago, num } from '../../ui/format';
import { EmptyState, ErrorPanel, Loading, PageHeader, Section, Stat, Stats } from '../../ui/Layout';
import { searchText } from '../../ui/search';
import { useToast } from '../../ui/Toast';
import './operations-review.css';

interface MarketLogReply { hours?: number; totals?: { trades?: number; flagged?: number; coins?: number }; trades?: Trade[] }
interface Party { id: number; discordId?: string | null; personaId?: number | null; name?: string }
interface Trade {
  tradeId: number; soldAt?: string; sale?: string; listedForSeconds?: number; seller: Party; buyer: Party;
  card: { resourceId: number; name?: string; rating?: number; rareflag?: number };
  price?: number; sellerProceeds?: number; startingBid?: number; buyNow?: number; medianPrice?: number | null; referenceSales?: number; pairTrades?: number; flags?: string[];
}

/** GET/POST market-log/ai (OperatorPanel.Market.cs): the AI seller's switch, listings and the coins the market moved. */
interface AiSellerReply {
  hours?: number;
  switch?: { target?: number; maxTarget?: number; environmentTarget?: number | null; effectiveTarget?: number };
  listings?: { active?: number; withBids?: number; bidders?: number; coinsInBids?: number; playerActive?: number; aiLed?: number };
  coins?: { aiSales?: number; aiSaleCoins?: number; playerSales?: number; taxCoins?: number; destroyed?: number; aiBuys?: number; created?: number };
  buyers?: { dailyCoinCap?: number; clubDailyCoinCap?: number };
}

const flagText: Record<string, { label: string; title: string }> = {
  overpriced: { label: 'Overpriced', title: 'At least 5x the card’s median sale price over the surrounding week' },
  underpriced: { label: 'Underpriced', title: 'At most a fifth of the card’s median sale price' },
  instantBuy: { label: 'Instant buy', title: 'Bought with Buy Now within 15 seconds of listing' },
  repeatPair: { label: 'Repeat pair', title: 'Three or more sales from this seller to this buyer in the period' },
  sameIp: { label: 'Same IP', title: 'Seller and buyer connected from the same address in the last 30 days' },
};
const periods = [{ hours: 24, label: 'Last 24 hours' }, { hours: 72, label: 'Last 3 days' }, { hours: 168, label: 'Last 7 days' }, { hours: 720, label: 'Last 30 days' }];
const seconds = (value?: number) => value == null ? '–' : value < 120 ? `${value}s` : value < 7200 ? `${Math.round(value / 60)}m` : `${Math.round(value / 3600)}h`;

/**
 * The AI seller (market.json aiListings): how many listings it keeps, the bids on them, and the coins the market took out of
 * clubs. Switching it saves aiListings.target live, like any rules save; switching off can also end its unbid listings.
 */
function AiSeller({ hours }: { hours: number }) {
  const client = useQueryClient();
  const toast = useToast();
  const query = useQuery({ queryKey: ['market-log', 'ai', hours], queryFn: ({ signal }) => api<AiSellerReply>(`market-log/ai?hours=${hours}`, { signal }), retry: false });
  const [draft, setDraft] = useState<string | null>(null);
  const [confirm, setConfirm] = useState<'on' | 'off' | null>(null);
  const [endUnbid, setEndUnbid] = useState(true);
  const save = useMutation({
    mutationFn: (body: { target: number; endUnbid?: boolean }) => api<{ ended?: number; state?: AiSellerReply }>('market-log/ai', { method: 'POST', body }),
    onSuccess: (reply, body) => {
      setDraft(null);
      toast(body.target === 0 ? `AI seller switched off${reply.ended ? `; ${num(reply.ended)} unbid listings ended` : ''}.` : `AI seller keeps ${num(body.target)} listings.`);
      void client.invalidateQueries({ queryKey: ['market-log'] });
    },
  });
  if (query.isError) return <ErrorPanel what="The AI seller" error={query.error} onRetry={() => void query.refetch()} />;
  if (query.isPending) return <Loading lines={2} />;
  const state = query.data;
  const target = state.switch?.target ?? 0;
  const maxTarget = state.switch?.maxTarget ?? 0;
  const locked = state.switch?.environmentTarget != null;
  const effective = state.switch?.effectiveTarget ?? 0;
  const text = draft ?? String(target > 0 ? target : maxTarget);
  const wanted = /^\d+$/.test(text.trim()) ? Number(text.trim()) : NaN;
  const invalid = !Number.isInteger(wanted) || wanted < 1 || wanted > maxTarget;
  const unbid = (state.listings?.active ?? 0) - (state.listings?.withBids ?? 0);
  const coins = state.coins ?? {};
  return <Section title="AI seller" text={locked
    ? `The server's ULTIMATETEAM21_MARKET_TARGET setting (${num(state.switch?.environmentTarget)}) decides how many listings it keeps, so it cannot be switched here.`
    : effective > 0 ? `On: it keeps ${num(effective)} listings, topping up a few hundred at a time.` : 'Off: it lists nothing new. Listings it already made run until they end.'}>
    <Stats>
      <Stat label="AI listings" value={num(state.listings?.active)} hint={`${num(state.listings?.playerActive)} by players`} />
      <Stat label="Player bids" value={num(state.listings?.withBids)} hint={`${num(state.listings?.bidders)} bidding clubs, ${num(state.listings?.coinsInBids)} coins held`} />
      <Stat label="AI bidders lead" value={num(state.listings?.aiLed)} hint="Rival AI bids near the end (aiBidders); they hold no coins." />
      <Stat label="Coins removed" value={num(coins.destroyed)} hint={`${num(coins.aiSaleCoins)} paid to AI sellers (${num(coins.aiSales)} sales), ${num(coins.taxCoins)} tax on ${num(coins.playerSales)} player sales`} />
      <Stat label="Coins created" value={num(coins.created)} hint={state.buyers?.dailyCoinCap
        ? `Paid by AI buyers for ${num(coins.aiBuys)} player listings; at most ${num(state.buyers.dailyCoinCap)} a day, ${num(state.buyers.clubDailyCoinCap)} to one club.`
        : 'AI buyers are off (aiBuyers.dailyCoinCap 0), so nothing on the market pays out new coins.'} />
    </Stats>
    {!locked && <div className="logs-tools">
      <Field label="Listings to keep" hint={`1 to ${num(maxTarget)}`} error={draft != null && invalid ? `A whole number from 1 to ${num(maxTarget)}.` : null}>
        <input inputMode="numeric" value={text} onChange={event => setDraft(event.target.value)} disabled={save.isPending} />
      </Field>
      <div className="logs-actions">
        <Button variant="primary" disabled={invalid || save.isPending || wanted === target} onClick={() => setConfirm('on')}>{target > 0 ? 'Save target' : 'Switch on'}</Button>
        {target > 0 && <Button variant="danger" disabled={save.isPending} onClick={() => { setEndUnbid(true); setConfirm('off'); }}>Switch off</Button>}
      </div>
    </div>}
    <ConfirmDialog open={confirm === 'on'} onOpenChange={open => setConfirm(open ? 'on' : null)} title={target > 0 ? 'Change the AI seller’s target?' : 'Switch the AI seller on?'}
      text={`It will keep ${Number.isNaN(wanted) ? '' : num(wanted)} listings for every player to buy, at prices around each card’s value. Every coin paid to it leaves the economy. Filling from empty takes a few hours.`}
      confirmLabel={target > 0 ? 'Save target' : 'Switch on'} onConfirm={() => save.mutateAsync({ target: wanted })} />
    <ConfirmDialog open={confirm === 'off'} onOpenChange={open => setConfirm(open ? 'off' : null)} title="Switch the AI seller off?" variant="danger"
      text="It stops listing cards. Listings with a player’s bid run on and settle as usual."
      confirmLabel="Switch off" onConfirm={() => save.mutateAsync({ target: 0, endUnbid })}>
      <label><input type="checkbox" checked={endUnbid} onChange={event => setEndUnbid(event.target.checked)} /> Also end its {num(unbid)} listings no player has bid on now, instead of letting them run out (up to 3 days)</label>
    </ConfirmDialog>
  </Section>;
}

function PartyLink({ party }: { party: Party }) {
  return party.personaId == null ? <span>{party.name}</span> : <a href={href('players', party.personaId)} title={party.discordId ?? ''}>{party.name}</a>;
}

export function MarketLogPage() {
  const [hours, setHours] = useState(24);
  const [flagged, setFlagged] = useState(true);
  const [search, setSearch] = useState('');
  const query = useQuery({
    queryKey: ['market-log', hours, flagged],
    queryFn: ({ signal }) => api<MarketLogReply>(`market-log?hours=${hours}&limit=2000${flagged ? '&flagged=1' : ''}`, { signal }), retry: false,
  });
  const trades = (query.data?.trades ?? []).filter(row => !search.trim()
    || searchText(`${row.seller.name} ${row.seller.discordId} ${row.buyer.name} ${row.buyer.discordId} ${row.card.name}`).includes(searchText(search.trim())));
  const columns: Column<Trade>[] = [
    { key: 'at', header: 'Sold', width: 95, sort: row => row.soldAt, cell: row => <span title={row.soldAt}>{ago(row.soldAt)}</span> },
    { key: 'card', header: 'Card', width: 170, sort: row => row.card.name, cell: row => <span title={`resource ${row.card.resourceId}`}>{row.card.name} <span className="dim">{row.card.rating}</span></span> },
    { key: 'seller', header: 'Seller', width: 150, sort: row => row.seller.name, cell: row => <PartyLink party={row.seller} /> },
    { key: 'buyer', header: 'Buyer', width: 150, sort: row => row.buyer.name, cell: row => <PartyLink party={row.buyer} /> },
    { key: 'price', header: 'Price', width: 100, sort: row => row.price, cell: row => <span className="mono">{num(row.price)}</span> },
    { key: 'median', header: 'Median', width: 100, sort: row => row.medianPrice, cell: row => <span className="mono" title={`${row.referenceSales ?? 0} other sales`}>{num(row.medianPrice)}</span> },
    { key: 'sale', header: 'How', width: 110, sort: row => row.sale, cell: row => <span title={`listed ${seconds(row.listedForSeconds)} before`}>{row.sale === 'buyNow' ? 'Buy Now' : row.sale === 'auction' ? 'Auction' : 'Before log'} <span className="dim">{seconds(row.listedForSeconds)}</span></span> },
    { key: 'flags', header: 'Flags', width: 230, sort: row => row.flags?.length, cell: row => <>{(row.flags ?? []).map(flag => <Badge key={flag} tone={flag === 'sameIp' ? 'red' : 'flare'} title={flagText[flag]?.title ?? flag}>{flagText[flag]?.label ?? flag}</Badge>)}</> },
  ];
  return <div className="operations-review">
    <PageHeader title="Market log" description="The AI seller, and every completed transfer market sale with signs of coins being passed between players flagged."
      actions={<Button onClick={() => void query.refetch()} disabled={query.isFetching}>{query.isFetching ? 'Refreshing…' : 'Refresh'}</Button>} />
    {query.isError && <ErrorPanel what="The market log" error={query.error} onRetry={() => void query.refetch()} />}
    {query.isPending ? <Loading /> : !query.data ? null : <>
      <Stats>
        <Stat label="Sales" value={num(query.data.totals?.trades)} />
        <Stat label="Flagged" value={num(query.data.totals?.flagged)} />
        <Stat label="Coins traded" value={num(query.data.totals?.coins)} />
      </Stats>
      <AiSeller hours={hours} />
      <Section title="Filter"><div className="logs-tools">
        <Field label="Period"><select value={hours} onChange={event => setHours(Number(event.target.value))}>{periods.map(period => <option key={period.hours} value={period.hours}>{period.label}</option>)}</select></Field>
        <Field label="Show"><select value={flagged ? 'flagged' : 'all'} onChange={event => setFlagged(event.target.value === 'flagged')}><option value="flagged">Flagged sales</option><option value="all">All sales</option></select></Field>
        <Field label="Find"><input type="search" placeholder="Player, Discord ID or card…" value={search} onChange={event => setSearch(event.target.value)} /></Field>
      </div></Section>
      <Section title={flagged ? 'Flagged sales' : 'Sales'}>
        <DataTable key={`${hours}:${flagged}:${search}`} rows={trades} pageSize={25} fixedLayout rowKey={row => row.tradeId} columns={columns} empty={<EmptyState title={search ? 'No matching sales' : flagged ? 'No flagged sales in this period' : 'No sales in this period'} />} />
      </Section>
    </>}
  </div>;
}
