// The Remote servers widget (widgets/servers.js): one column per pushed server- key, four metric rows stacked in it
// (CPU, RAM, GPU, network), a named server with no value saying "No data yet", a metric a server cannot report
// keeping its row and saying "No data", and a server that stopped pushing dimmed with the age of its numbers.
// Against the web demo, with the push store filled by hand.
const { test, expect } = require('@playwright/test');

async function show(page, options = {}) {
  await page.goto('/panel/');
  await page.evaluate((options) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [],
      display: { language: 'en' },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 'rs', type: 'remote-servers', x: 0, y: 0, w: 12, h: 6, options }] }],
    }));
  }, options);
  await page.reload();
  await page.waitForFunction(() => window.__pbLocalesReady === true, null, { timeout: 20000 });
}

/** Fill the push store the way loadPush would, and let the widgets redraw. */
async function fill(page, items) {
  await page.evaluate(async (items) => {
    const { D, emit } = await import('/panel/main.js');
    D.push = items;
    emit('push');
  }, items);
}

const item = (data, ageMs = 0) => ({ data, at: Date.now() - ageMs });

const width = (page, locator) => locator.evaluate((el) => el.style.width);

test('one column per pushed server, with the four metrics stacked in it', async ({ page }) => {
  await show(page, {});
  await fill(page, {
    'server-ada': item({ name: 'ADA', cpu: 42, ramUsed: 8, ramTotal: 16, gpu: 78, netDownBps: 1500000, netUpBps: 34000 }),
    'server-yoda': item({ name: 'Yoda', cpu: 5, ramUsed: 1, ramTotal: 4 }),
    game: item({ value: 61 }), // not a server key: no column
  });
  await expect(page.locator('.srv-col')).toHaveCount(2);
  const ada = page.locator('.srv-col').first();
  await expect(ada.locator('.srv-name')).toHaveText('ADA');
  // CPU on top, then RAM, GPU, NETWORK — the metric axis is vertical, the server axis horizontal
  await expect(ada.locator('.srv-lbl')).toHaveText(['CPU', 'RAM', 'GPU', 'NETWORK']);
  await expect(ada.locator('.srv-row')).toHaveCount(4);
  // the bars stand at the pushed values: 42% CPU, 8/16 = 50% RAM, 78% GPU, and the network at its own rate
  await expect.poll(() => width(page, ada.locator('.srv-fill.cpu'))).toBe('42%');
  await expect.poll(() => width(page, ada.locator('.srv-fill.ram'))).toBe('50%');
  await expect.poll(() => width(page, ada.locator('.srv-fill.gpu'))).toBe('78%');
  await expect(ada.locator('.srv-val')).toHaveText(['42%', '50%', '78%', '1.5 MB/s']);
  // a metric the push left out keeps its row and says No data — never dropped, never a made-up number
  const yoda = page.locator('.srv-col').nth(1);
  await expect(yoda.locator('.srv-val')).toHaveText(['5%', '25%', 'No data', 'No data']);
  await expect(yoda.locator('.srv-row.gpu')).toHaveClass(/nodata/);
  await expect(yoda.locator('.srv-row.net')).toHaveClass(/nodata/);
  // the RAM and network rows say what they are made of
  await expect(ada.locator('.srv-row').nth(1)).toHaveAttribute('title', /8 \/ 16 GB/);
  await expect(ada.locator('.srv-row').nth(3)).toHaveAttribute('title', /↓ 1\.5 MB\/s · ↑ 34 KB\/s/);
});

test('a server that never pushed keeps its column and says No data yet', async ({ page }) => {
  await show(page, { servers: 'ADA, Ghost' });
  await fill(page, { 'server-ada': item({ name: 'ADA', cpu: 10 }) });
  await expect(page.locator('.srv-col')).toHaveCount(2);
  await expect(page.locator('.srv-col').first().locator('.srv-name')).toHaveText('ADA');
  const ghost = page.locator('.srv-col').nth(1);
  await expect(ghost.locator('.srv-name')).toHaveText('Ghost');
  await expect(ghost.locator('.srv-nodata')).toHaveText('No data yet');
  await expect(ghost.locator('.srv-row')).toHaveCount(0);
});

test('a server that stopped pushing is dimmed and says how old its numbers are', async ({ page }) => {
  await show(page, {});
  await fill(page, {
    'server-ada': item({ name: 'ADA', cpu: 42 }, 10 * 60 * 1000), // ten minutes old
    'server-yoda': item({ name: 'Yoda', cpu: 7 }),
  });
  const ada = page.locator('.srv-col').filter({ hasText: 'ADA' });
  const yoda = page.locator('.srv-col').filter({ hasText: 'Yoda' });
  await expect(ada).toHaveClass(/stale/);
  await expect(ada.locator('.srv-age')).toHaveText(/ago/);
  // the last numbers stay, dimmed — not a frozen "live" reading and not an empty bar either
  await expect.poll(() => width(page, ada.locator('.srv-fill.cpu'))).toBe('42%');
  await expect(yoda).not.toHaveClass(/stale/);
  await expect(yoda.locator('.srv-age')).toHaveText(/just now|ago/);
});

test('no server has pushed: the widget says so and shows the push address', async ({ page }) => {
  await show(page, {});
  await fill(page, {});
  await expect(page.locator('.srv-empty')).toBeVisible();
  await expect(page.locator('.srv-empty')).toContainText('No data yet');
  await expect(page.locator('.srv-empty code')).toHaveText('POST /api/push/server-<name>');
});

test('a hot server turns its row warn and crit, as the local gauge does; the network never does', async ({ page }) => {
  await show(page, {});
  await fill(page, { 'server-ada': item({ name: 'ADA', cpu: 88, gpu: 97, netDownBps: 500e6 }) });
  const ada = page.locator('.srv-col').first();
  await expect(ada.locator('.srv-row.cpu')).toHaveClass(/hi/);
  await expect(ada.locator('.srv-row.gpu')).toHaveClass(/crit/);
  await expect(ada.locator('.srv-row.net')).not.toHaveClass(/hi|crit/);
  await expect(ada.locator('.srv-row.net .srv-val')).toHaveText('500 MB/s');
});

test('the network bar scales to the busiest reading this server has shown', async ({ page }) => {
  await show(page, {});
  await fill(page, { 'server-ada': item({ name: 'ADA', netDownBps: 100e6 }) });
  const ada = page.locator('.srv-col').first();
  await expect(ada.locator('.srv-row.net .srv-val')).toHaveText('100 MB/s');
  // the first reading sits at its own scale (1/1.15 of full), never at some other server's scale
  await expect.poll(() => width(page, ada.locator('.srv-fill.net'))).toBe('87%');
  // and a later, quieter reading falls back below the bar's own peak
  await fill(page, { 'server-ada': item({ name: 'ADA', netDownBps: 25e6 }) });
  await expect(ada.locator('.srv-row.net .srv-val')).toHaveText('25.0 MB/s');
  await expect.poll(() => width(page, ada.locator('.srv-fill.net'))).toBe('22%');
});
