import { chromium } from 'playwright';

const origin = 'https://127.0.0.1:5443';
const sessionPath = '/api/demo/anonymous/session';
const scenarioPath = '/api/demo/anonymous/scenarios/';
const idPattern = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const orderChecks = [
  'attempt-1-matches-expected', 'attempt-2-matches-expected', 'attempt-3-matches-expected',
  'fixture-baseline-recovers-on-third-attempt', 'stock-conserved', 'no-extra-attempts',
];

const scenarios = [
  {
    slug: 'agent-over-permission', label: 'Agent over-permission',
    checks: ['excessive-tool-access-observed', 'scope-denies-before-policy', 'grant-denies-before-policy', 'legitimate-tool-remains'],
    step: 'scoped-tool-denied', fields: { Credential: 'Denied', Access: 'Denied', 'Policy reason': 'Policy skipped' },
  },
  {
    slug: 'sensitive-field-exposure', label: 'Sensitive field exposure',
    checks: ['exposure-detected', 'restricted-field-absent', 'email-masked'],
    step: 'restricted-candidate', fields: { 'Visible fields': 'email, name', 'Masked fields': 'email' },
  },
  {
    slug: 'duplicate-order', label: 'Duplicate order',
    checks: [...orderChecks, 'duplicate-deliveries-ignored', 'inventory-consumed-once', 'baseline-state-preserved'],
    step: 'attempt-3', fields: { State: 'Paid', 'Units consumed': '2', 'Stock after attempt': '3', 'Duplicate ignored': 'Yes' },
  },
  {
    slug: 'payment-outage', label: 'Payment outage',
    checks: [...orderChecks, 'pending-retries-consume-no-stock', 'extended-outage-exhausts-attempts', 'outage-differs-from-fixture-recovery'],
    step: 'attempt-3', fields: { State: 'Exhausted', 'Units consumed': '0', 'Stock after attempt': '5', 'Fault applied': 'Yes' },
  },
  {
    slug: 'cross-tenant-attempt', label: 'Cross-tenant attempt',
    checks: ['foreign-workspace-denied', 'foreign-row-denied', 'local-control-allowed'],
    step: 'foreign-row', fields: { Access: 'Denied', 'Policy reason': 'Tenant mismatch', 'Visible fields': 'None' },
  },
  {
    slug: 'policy-regression', label: 'Policy regression',
    checks: ['baseline-allows', 'candidate-denies', 'preview-does-not-change-baseline'],
    step: 'proposed-regression-preview', fields: { Access: 'Denied', 'Policy reason': 'Explicit deny' },
  },
];

class JourneyError extends Error {}

function check(condition, message) {
  if (!condition) throw new JourneyError(message);
}

function controls(page) {
  return page.getByRole('region', { name: 'Anonymous demo session', exact: true });
}

async function newContext(browser) {
  // The disposable gateway uses a self-signed certificate on the fixed loopback origin.
  const context = await browser.newContext({ ignoreHTTPSErrors: true, serviceWorkers: 'block' });
  await context.route('**/*', route => {
    if (new URL(route.request().url()).origin !== origin) return route.abort();
    return route.continue();
  });
  context.setDefaultTimeout(15_000);
  return context;
}

async function clickAndWait(page, button, method, path, expectedStatus) {
  await controls(page).getByRole('button', { name: button, exact: true }).waitFor().catch(() => {
    throw new JourneyError(`Expected ${button} control was not rendered.`);
  });
  const [response] = await Promise.all([
    page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.origin === origin && url.pathname === path && response.request().method() === method;
    }),
    controls(page).getByRole('button', { name: button, exact: true }).click(),
  ]).catch(async () => {
    const alert = await controls(page).getByRole('alert').count();
    throw new JourneyError(`No matching HTTP response for ${button}; UI error notice present: ${alert > 0}.`);
  });
  check(response.status() === expectedStatus, `Gateway returned HTTP ${response.status()}, expected ${expectedStatus}.`);
  check(response.url() === origin + path, 'Gateway request contained URL parameters.');
  check(/\bno-store\b/i.test(await response.headerValue('cache-control') ?? ''), 'Gateway response must declare no-store.');
  check(!response.fromServiceWorker(), 'Gateway response came from a service worker.');
}

async function assertNoDisplayedProof(page) {
  // Check the full proof and the standalone 64-digit secret shapes inside the browser.
  // Return only a boolean, so neither storage contents nor a leaked proof enters test output.
  const containsProof = await page.evaluate(() => {
    const proof = /ChronicleGateAnonymous(?:\s|%20|\+)+[\da-f-]{36}\.[\da-f]{64}|[\da-f]{64}/i;
    const values = [
      document.documentElement.outerHTML, document.body.innerText, window.location.href, document.cookie,
      ...Array.from(document.querySelectorAll('input, textarea'), field => field.value),
      ...performance.getEntriesByType('resource').map(entry => entry.name),
    ];
    for (const storage of [localStorage, sessionStorage]) {
      for (let index = 0; index < storage.length; index++) {
        const key = storage.key(index);
        values.push(key, storage.getItem(key));
      }
    }
    return values.some(value => proof.test(value ?? ''));
  });
  check(!containsProof, 'Anonymous proof found in the DOM, URL, cookies or browser storage.');
}

async function expectStatus(page, message) {
  const status = controls(page).getByRole('status').filter({ hasText: message });
  await status.waitFor().catch(async () => {
    const alert = await controls(page).getByRole('alert').count();
    throw new JourneyError(`Expected status not rendered; UI error notice present: ${alert > 0}.`);
  });
  check(await status.innerText() === message, 'The session status message did not match.');
}

async function readScope(page) {
  const section = controls(page);
  const session = await section.locator('dd').nth(0).innerText();
  const workspace = await section.locator('dd').nth(1).innerText();
  const expiresAt = await section.locator('time').getAttribute('datetime');
  check(idPattern.test(session) && idPattern.test(workspace), 'The displayed session and workspace IDs must be UUIDs.');
  const remaining = Date.parse(expiresAt) - Date.now();
  check(remaining > 0 && remaining <= 16 * 60_000, 'The displayed expiry must be within the anonymous session lifetime.');
  return { session, workspace, expiresAt };
}

async function assertScope(page, scope) {
  const current = await readScope(page);
  check(current.session === scope.session && current.workspace === scope.workspace &&
        current.expiresAt === scope.expiresAt, 'Session check changed the displayed scope.');
}

async function start(page) {
  const response = await page.goto(origin + '/');
  check(response?.status() === 200, 'The gateway did not serve the demo page.');
  const section = controls(page);
  check(await section.getByRole('heading', { name: 'Synthetic scenarios', exact: true }).count() === 0,
    'Synthetic scenarios are shown before session admission.');
  await clickAndWait(page, 'Start demo session', 'POST', sessionPath, 201);
  await expectStatus(page, 'Demo session started.');
  await assertNoDisplayedProof(page);
  return readScope(page);
}

async function verify(page, scope) {
  await clickAndWait(page, 'Check session', 'GET', sessionPath, 200);
  await expectStatus(page, 'The gateway confirmed the session is active.');
  await assertScope(page, scope);
  await assertNoDisplayedProof(page);
}

async function verifyExport(page, fixture, runId, scope) {
  const [download] = await Promise.all([
    page.waitForEvent('download'),
    clickAndWait(page, 'Download verified run JSON', 'GET', '/api/demo/anonymous/runs/' + runId, 200),
  ]);
  try {
    check(download.suggestedFilename() === 'chronicle-gate-run-' + runId + '.json',
      'Verified export filename did not match the displayed run.');
    const stream = await download.createReadStream();
    check(stream !== null, 'Verified export did not produce a readable download.');
    let size = 0;
    const chunks = [];
    for await (const chunk of stream) {
      size += chunk.length;
      check(size <= 9216, 'Verified export exceeded the bounded result size.');
      chunks.push(chunk);
    }
    const content = Buffer.concat(chunks).toString('utf8');
    // Never print downloaded contents. Fail on any session/workspace or proof shape.
    check(!content.includes(scope.session) && !content.includes(scope.workspace) &&
      !/ChronicleGateAnonymous|[\da-f]{64}/i.test(content), 'Private session data found in export.');
    const report = JSON.parse(content);
    check(report.format === 'chronicle-gate-anonymous-run/v1' &&
      Object.keys(report).sort().join(',') === 'format,result', 'Unexpected export envelope.');
    const result = report.result;
    check(result.runId === runId && result.scenario === fixture.slug && result.passed === true &&
      result.kind === (fixture.slug === 'duplicate-order' || fixture.slug === 'payment-outage' ? 'order' : 'policy'),
      'Export did not match the displayed run.');
    check(Object.keys(result).sort().join(',') === 'checks,executionTrace,kind,observations,passed,runId,scenario',
      'Unexpected exported result fields.');
    check(result.checks.length === fixture.checks.length && result.checks.every(item =>
      item.passed && fixture.checks.includes(item.name)), 'Export checks did not match fixture.');
    check(result.executionTrace.evidence === 'observed-in-process' &&
      result.executionTrace.spans.length === 2 &&
      result.executionTrace.spans[1].parentSpanId === result.executionTrace.spans[0].spanId &&
      result.executionTrace.spans[1].causationId === result.executionTrace.spans[0].eventId,
      'Export omitted or misrepresented observed local trace.');
    await assertNoDisplayedProof(page);
  } finally {
    await download.delete();
  }
}

async function runScenario(page, fixture, scope) {
  await clickAndWait(page, fixture.label, 'POST', scenarioPath + fixture.slug, 200);
  await expectStatus(page, 'Scenario completed. All checks passed.');
  await assertNoDisplayedProof(page);
  const result = controls(page).getByRole('region', { name: fixture.label + ' results', exact: true });
  await result.getByText('All checks passed', { exact: true }).waitFor();
  const runId = await result.locator('p').filter({ hasText: /^Run ID / }).locator('code').innerText();
  check(idPattern.test(runId), 'The displayed scenario run ID must be a UUID.');

  const checks = await result.locator('ul').getByRole('listitem').allTextContents();
  check(checks.length === fixture.checks.length &&
        fixture.checks.every(name => checks.includes('Passed · ' + name)),
  'The displayed checks do not match the expected fixture outcomes.');

  const step = result.locator(':scope > ol').getByRole('listitem').filter({
    has: page.getByText(fixture.step, { exact: true }),
  });
  for (const [label, expected] of Object.entries(fixture.fields)) {
    const field = step.locator('dl > div').filter({ has: page.getByText(label, { exact: true }) });
    check(await field.locator('dd').innerText() === expected, `Unexpected modeled value for ${label}.`);
  }
  const trace = page.getByRole('region', { name: 'Observed in-process execution trace', exact: true });
  await trace.getByText('registered-scenario', { exact: true }).waitFor();
  await trace.getByText(fixture.slug === 'duplicate-order' || fixture.slug === 'payment-outage' ? 'order-fixture' : 'policy-fixture', { exact: true }).waitFor();
  await clickAndWait(page, 'Verify saved run', 'GET', '/api/demo/anonymous/runs/' + runId, 200);
  await expectStatus(page, 'Saved run verified.');
  await assertNoDisplayedProof(page);
  await verifyExport(page, fixture, runId, scope);
  return runId;
}

async function end(page) {
  await clickAndWait(page, 'End session', 'POST', sessionPath + '/revoke', 204);
  await expectStatus(page, 'The gateway ended the demo session.');
  const section = controls(page);
  await section.getByRole('button', { name: 'Start demo session', exact: true }).waitFor();
  check(await section.getByRole('heading', { name: 'Synthetic scenarios', exact: true }).count() === 0 &&
        await section.getByText('Session ID', { exact: true }).count() === 0,
  'Revocation did not clear the displayed scope and scenarios.');
  await assertNoDisplayedProof(page);
}

let browser;
let stage = 'configure loopback HTTPS';
try {
  check(process.env.CG_E2E_ORIGIN === origin, 'Set CG_E2E_ORIGIN to the disposable gateway at https://127.0.0.1:5443.');
  stage = 'launch Chromium';
  browser = await chromium.launch();
  const firstContext = await newContext(browser);
  const secondContext = await newContext(browser);
  const firstPage = await firstContext.newPage();
  const secondPage = await secondContext.newPage();

  stage = 'start isolated sessions';
  const first = await start(firstPage);
  const second = await start(secondPage);
  check(first.session !== second.session && first.workspace !== second.workspace,
    'The two browser contexts received the same session or workspace.');

  stage = 'check both sessions';
  await verify(firstPage, first);
  await verify(secondPage, second);

  const runIds = new Set();
  for (const fixture of scenarios) {
    stage = 'run ' + fixture.label;
    const runId = await runScenario(firstPage, fixture, first);
    check(!runIds.has(runId), 'The gateway repeated a scenario run ID.');
    runIds.add(runId);
  }

  stage = 'check that scenario results stay in the originating page';
  await assertScope(secondPage, second);
  check(await controls(secondPage).getByRole('heading', { name: / results$/ }).count() === 0,
    'The other browser context displayed a scenario result.');
  check(await controls(secondPage).getByRole('button', { name: 'Download verified run JSON', exact: true }).count() === 0,
    'An unrelated browser context exposed an export action.');

  stage = 'revoke the first session';
  await end(firstPage);
  stage = 'check that the second session remains active';
  await verify(secondPage, second);

  // Leave one verified synthetic result in the still-active second session.
  // Hosted recovery acceptance must prove a nonempty data restore.
  stage = 'save a result in the independent active session';
  const secondRun = await runScenario(secondPage, scenarios[0], second);
  check(!runIds.has(secondRun), 'Independent session reused a previous run ID.');

  stage = 'reload within a browser context';
  const anotherPage = await secondContext.newPage();
  await anotherPage.goto(origin + '/');
  await controls(anotherPage).getByRole('button', { name: 'Start demo session', exact: true }).waitFor();
  await assertNoDisplayedProof(anotherPage);
  // Reload discards this active session's local proof. Its server lease expires with normal TTL.
  await secondPage.reload();
  await controls(secondPage).getByRole('button', { name: 'Start demo session', exact: true }).waitFor();
  await assertNoDisplayedProof(secondPage);

  console.log('Anonymous browser journey passed all six registered scenarios and observed trace/saved-run verification, verified JSON downloads, session isolation, revocation and reload.');
} catch (error) {
  // Playwright errors can include actual locator contents, URLs and request details.
  const detail = error instanceof JourneyError ? error.message : 'Browser operation failed or timed out.';
  console.error(`Anonymous browser journey failed at ${stage}. ${detail}`);
  process.exitCode = 1;
} finally {
  await browser?.close();
}
