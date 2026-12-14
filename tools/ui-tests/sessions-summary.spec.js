const { test, expect } = require('@playwright/test');

// The AI sessions widget's Summary layout (#1580): counts, then the rows that need action, at every size.

const fixture = [
  ['finished-older', 'completed', 3, 'claude'], ['input-older', 'waiting', 1, 'codex'], ['failed', 'failed', 4, 'codex'],
  ['running-one', 'busy', 7, 't3'], ['stopped', 'stopped', 5, 'claude'], ['input-newer', 'waiting', 2, 't3', 'Choose a release target'],
  ['finished-newer', 'completed', 6, 't3'], ['running-two', 'busy', 8, 'cursor'], ['shell', 'shell', 9, 'claude'],
  ['unknown', 'unknown', 10, 't3'], ['idle', 'idle', 11, 'claude'],
];

async function show(page, w, h, options, language = 'en', rows = fixture) {
  await page.addInitScript(({ w, h, options, language }) => {
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { language },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 's', type: 'sessions', x: 0, y: 0, w, h, options }] }],
    }));
  }, { w, h, options, language });
  await page.goto('/panel/');
  const widget = page.locator('.w-sessions');
  await expect(widget).toBeVisible();
  await page.evaluate(async (fixture) => {
    const { D, emit, agentClock } = await import('/panel/main.js');
    window.onAppPause(true);
    const now = agentClock();
    D.work = { sessions: fixture.map(([project, status, order, tool, title]) => ({
      id: project, project, status, tool, title, since: now - (12 - order) * 1000,
    })) };
    emit('work');
  }, rows);
  return widget;
}

test('Summary counts every row and orders action rows by group and recency', async ({ page }) => {
  await page.setViewportSize({ width: 1100, height: 600 });
  const widget = await show(page, 12, 6, { layout: 'summary' });
  await expect(widget.locator('.s-summary-count')).toHaveText(['3Running', '2Needs input', '4Finished']);
  await expect(widget.locator('li .nm')).toHaveText([
    'input-newer', 'input-older', 'finished-newer', 'stopped', 'failed', 'finished-older',
  ]);
  await expect(widget.locator('li .sess-meta').first()).toHaveText('T3 Code · Choose a release target');
  await expect(widget.locator('li .sess-meta').nth(2)).toHaveText('T3 Code');
  await expect(widget.locator('li:first-child .st, li:first-child .tl')).toHaveCount(2);
  await expect(widget.getByRole('button')).toHaveCount(0);
});

test('Summary caps whole rows to the available height and recalculates on resize', async ({ page }) => {
  const widget = await show(page, 7, 4, { layout: 'summary' });
  const rows = widget.locator('li .nm');
  await expect(rows).toHaveText(['input-newer', 'input-older', 'finished-newer']);
  await expect(widget.locator('.s-summary-count b')).toHaveText(['3', '2', '4']);
  expect(await widget.locator('ul').evaluate((list) => {
    const last = list.lastElementChild.getBoundingClientRect();
    const bounds = list.getBoundingClientRect();
    return last.bottom <= bounds.bottom;
  })).toBe(true);
  await page.setViewportSize({ width: 780, height: 560 });
  await expect(rows).toHaveText(['input-newer', 'input-older', 'finished-newer', 'stopped', 'failed', 'finished-older']);
});

test('Summary at the minimum size shows counts only', async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 240 });
  const widget = await show(page, 3, 2, { layout: 'summary' });
  await expect(widget.locator('.s-summary-count')).toHaveText(['3Running', '2Needs input', '4Finished']);
  await expect(widget.locator('li')).toHaveCount(0);
});

test('Long count labels fit in a narrow Summary with room for a list', async ({ page }) => {
  await page.setViewportSize({ width: 360, height: 240 });
  const widget = await show(page, 3, 3, { layout: 'summary' }, 'fr');
  await expect(widget.locator('.s-summary-count span')).toHaveText(['En cours', 'Attend une réponse', 'Terminé']);
  expect(await widget.locator('.s-summary-count span').evaluateAll((labels) => {
    const { top, bottom } = labels[0].closest('.w-sessions').getBoundingClientRect();
    return labels.every((label) => {
      const rect = label.getBoundingClientRect();
      return rect.top >= top && rect.bottom <= bottom;
    });
  })).toBe(true);
});

test('Summary names a session by its project while titles are not shared', async ({ page }) => {
  // the agent leaves the title out while the tool's title switch is off
  const widget = await show(page, 12, 6, { layout: 'summary' }, 'en', fixture.map(([project, status, order, tool]) => [project, status, order, tool]));
  await expect(widget.locator('li').first()).toHaveText(/^.*input-newer.*T3 Code$/);
  await expect(widget).not.toContainText('Choose a release target');
});

test('Grid remains the default layout', async ({ page }) => {
  const widget = await show(page, 12, 6, {});
  await expect(widget.locator('button.sess')).toHaveCount(fixture.length);
  await expect(widget.locator('.s-list')).not.toHaveClass(/s-rows/);
  await expect(widget.locator('.s-summary-counts')).toHaveCount(0);
});
