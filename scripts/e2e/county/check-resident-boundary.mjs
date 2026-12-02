import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { get } from 'node:https';
import { createRequire } from 'node:module';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';

const { values } = parseArgs({
  options: Object.fromEntries(
    ['samples', 'html', 'port', 'ca', 'api-key-file', 'task', 'screenshot'].map(name => [name, { type: 'string' }])
  )
});
for (const option of ['samples', 'html', 'port', 'ca', 'api-key-file', 'task']) {
  assert.ok(values[option], `Missing --${option}`);
}
assert.match(values.task, /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i);
const port = Number(values.port);
assert.ok(Number.isInteger(port) && port >= 1 && port <= 65535, 'Invalid loopback port');

async function checkNativeTask() {
  const ca = await readFile(values.ca);
  const apiKey = (await readFile(values['api-key-file'], 'utf8')).trim();
  assert.ok(apiKey, 'Empty fixture API key');
  async function readTask(suffix, authenticated) {
    const response = await new Promise((accept, reject) => {
      const request = get({
        hostname: '127.0.0.1', port, ca, path: `/api/v1/tasks/${values.task}${suffix}`,
        headers: authenticated ? { 'X-API-Key': apiKey } : {}
      }, accept);
      request.setTimeout(10000, () => request.destroy(new Error('Task fixture timed out')));
      request.once('error', reject);
    });
    let body = '';
    response.setEncoding('utf8');
    for await (const chunk of response) body += chunk;
    assert.equal(response.statusCode, authenticated ? 200 : 401, `GET task${suffix}, authenticated=${authenticated}`);
    return JSON.parse(body);
  }

  const task = await readTask('', true);
  assert.equal(task.taskId.toLowerCase(), values.task.toLowerCase());
  assert.equal(task.status.toLowerCase(), 'completed');
  const { items } = await readTask('/history', true);
  assert.ok(items.some(event => event.action === 'complete'), 'Missing private completion event');
  for (const suffix of ['', '/history']) {
    const error = await readTask(suffix, false);
    assert.equal(error.status, 401);
    for (const privateField of ['taskId', 'assignee', 'form', 'geometry', 'items']) {
      assert.ok(!(privateField in error), `Anonymous response contained ${privateField}`);
    }
  }
  return { id: task.taskId, authenticatedTask: 200, authenticatedHistory: 200, historyEvents: items.length,
    anonymousTask: 401, anonymousHistory: 401 };
}

async function checkPublishedSample() {
  const samples = resolve(values.samples);
  const { chromium } = createRequire(resolve(samples, 'package.json'))('@playwright/test');
  const { verifyRequestLoop } = await import(pathToFileURL(resolve(samples, 'scripts/lib/verify-request-loop.mjs')));
  const html = await readFile(values.html);
  const url = 'http://127.0.0.1/resident-sample/';
  const browser = await chromium.launch();
  const writes = [];
  const errors = [];
  async function openSession() {
    const context = await browser.newContext({ serviceWorkers: 'block' });
    await context.route('**/*', route => {
      if (!['GET', 'HEAD'].includes(route.request().method())) writes.push(route.request().method());
      if (route.request().method() === 'GET' && route.request().url() === url) {
        return route.fulfill({ contentType: 'text/html; charset=utf-8', body: html });
      }
      return route.abort();
    });
    const page = await context.newPage();
    page.on('pageerror', error => errors.push(error.message));
    await page.goto(url);
    return page;
  }
  try {
    const page = await openSession();
    const receipt = { htmlSha256: createHash('sha256').update(html).digest('hex') };
    receipt.upstreamDriver = await verifyRequestLoop(page, { capture: async () => {
      const row = page.locator('[data-request-view="public"] article');
      receipt.id = await row.getAttribute('data-report-id');
      assert.match(receipt.id, /^DEMO-/);
      assert.match(await row.innerText(), /Fictional browser report/);
      const photo = await row.locator('img').getAttribute('src');
      assert.match(photo, /^data:image\/png;base64,/);
      receipt.publicPhotoSha256 = createHash('sha256').update(Buffer.from(photo.split(',')[1], 'base64')).digest('hex');
      if (values.screenshot) await row.screenshot({ path: values.screenshot });
      const freshPage = await openSession();
      const board = freshPage.locator('#request-loop');
      await board.locator('summary').click();
      await board.locator('[name="report-search"]').fill(receipt.id);
      await board.getByRole('button', { name: 'Public status', exact: true }).click();
      await board.locator('[data-request-view="public"]').getByText('No demo reports match this search.', { exact: true }).waitFor();
      receipt.newBrowserSessionMatches = await board.locator('[data-request-view="public"] article').count();
      assert.equal(receipt.newBrowserSessionMatches, 0);
      await freshPage.context().close();
    } });
    assert.deepEqual(writes, []);
    assert.deepEqual(errors, []);
    return { ...receipt, networkMutationAttempts: writes, pageErrors: errors };
  } finally {
    await browser.close();
  }
}

const native = await checkNativeTask();
const sample = await checkPublishedSample();
console.log(JSON.stringify({ native, sample }, null, 2));
