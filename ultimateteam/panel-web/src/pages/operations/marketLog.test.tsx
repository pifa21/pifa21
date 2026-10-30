import { afterEach, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ToastProvider } from '../../ui/Toast';
import { MarketLogPage } from './MarketLogPage';

const show = (page: React.ReactElement) => render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><ToastProvider>{page}</ToastProvider></QueryClientProvider>);
const reply = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
afterEach(() => vi.unstubAllGlobals());

const seller = (target: number, environmentTarget: number | null = null) => ({
  hours: 24, switch: { target, maxTarget: 200000, environmentTarget, effectiveTarget: environmentTarget ?? target },
  listings: { active: target ? 1200 : 0, withBids: 3, bidders: 2, coinsInBids: 4500, playerActive: 7, aiLed: 40 },
  coins: { aiSales: 4, aiSaleCoins: 20000, playerSales: 2, taxCoins: 150, destroyed: 20150, aiBuys: 0, created: 0 },
  buyers: { dailyCoinCap: 0, clubDailyCoinCap: 100000 },
});

function stub(state: { target: number; environmentTarget?: number | null }) {
  const posts: unknown[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url.includes('/market-log/ai') && init?.method === 'POST') {
      const body = JSON.parse(String(init.body)) as { target: number };
      posts.push(body);
      state.target = body.target;
      return reply({ ended: body.target === 0 ? 1197 : 0, state: seller(state.target) });
    }
    if (url.includes('/market-log/ai')) return reply(seller(state.target, state.environmentTarget ?? null));
    if (url.includes('/market-log')) return reply({ hours: 24, totals: { trades: 0, flagged: 0, coins: 0 }, trades: [] });
    return reply({ error: 'missing' }, 404);
  }));
  return posts;
}

it('switches the AI seller on at the target typed and shows the coins the market removed', async () => {
  const posts = stub({ target: 0 });
  show(<MarketLogPage />);
  const section = within((await screen.findByRole('heading', { name: 'AI seller' })).closest('section')!);
  expect(section.getByText(/^Off:/)).toBeTruthy();
  expect(section.getByText('20,150')).toBeTruthy();
  expect(section.getByText('40')).toBeTruthy();
  expect(section.getByText(/AI buyers are off/)).toBeTruthy();
  const input = section.getByLabelText('Listings to keep');
  expect((input as HTMLInputElement).value).toBe('200000');
  fireEvent.change(input, { target: { value: '250000' } });
  expect(section.getByRole('button', { name: 'Switch on' }).hasAttribute('disabled')).toBe(true);
  fireEvent.change(input, { target: { value: '50000' } });
  fireEvent.click(section.getByRole('button', { name: 'Switch on' }));
  const dialog = await screen.findByRole('dialog', { name: 'Switch the AI seller on?' });
  fireEvent.click(within(dialog).getByRole('button', { name: 'Switch on' }));
  await waitFor(() => expect(posts).toEqual([{ target: 50000 }]));
  await screen.findByText(/^On: it keeps 50,000 listings/);
});

it('switches the AI seller off and ends its unbid listings unless told not to', async () => {
  const posts = stub({ target: 200000 });
  show(<MarketLogPage />);
  fireEvent.click(await screen.findByRole('button', { name: 'Switch off' }));
  const dialog = await screen.findByRole('dialog', { name: 'Switch the AI seller off?' });
  const box = within(dialog).getByRole('checkbox');
  expect((box as HTMLInputElement).checked).toBe(true);
  expect(within(dialog).getByText(/1,197 listings no player has bid on/)).toBeTruthy();
  fireEvent.click(within(dialog).getByRole('button', { name: 'Switch off' }));
  await waitFor(() => expect(posts).toEqual([{ target: 0, endUnbid: true }]));
});

it('leaves the switch out while the server setting decides the target', async () => {
  stub({ target: 0, environmentTarget: 0 });
  show(<MarketLogPage />);
  expect(await screen.findByText(/ULTIMATETEAM21_MARKET_TARGET setting/)).toBeTruthy();
  expect(screen.queryByLabelText('Listings to keep')).toBeNull();
});
