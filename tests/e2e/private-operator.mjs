import { chromium } from 'playwright';

// Fixed test-only loopback gateway, backed by disposable PostgreSQL fixture.
const origin = 'https://127.0.0.1:5443';
const workspace = '11111111-1111-4111-8111-111111111111';
const order = '33333333-3333-4333-8333-333333333333';
const foreignOnly = '44444444-4444-4444-8444-444444444444';
const foreignWorkspace = '55555555-5555-4555-8555-555555555555';
const absent = '66666666-6666-4666-8666-666666666666';
const bootstrap = process.env.CG_E2E_BOOTSTRAP ?? '';
const prefix = '/api/workspaces/' + workspace + '/demo/';
const expectedEvidence = new Map([[1,'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa1'],[2,'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa2']]);
const idPattern = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const tokenPattern = /^[a-z0-9_-]+\.[a-z0-9_-]+\.[a-z0-9_-]+$/i;

class JourneyError extends Error {}
function check(condition, detail) {
  if (!condition) throw new JourneyError(detail);
}
function operator(page) {
  return page.getByRole('region', { name: 'Private synthetic operator', exact: true });
}
function replay(page) {
  return operator(page).getByRole('region', { name: 'Order replay and fault simulation', exact: true });
}
function orderPath(id = order, tail = 'replay?stock=5') {
  return prefix + 'orders/' + id + '/' + tail;
}
async function createContext(browser) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, serviceWorkers: 'block' });
  // Only the fixed disposable HTTPS origin may be visited. No API mocks.
  await context.route('**/*', route =>
    new URL(route.request().url()).origin === origin ? route.continue() : route.abort());
  context.setDefaultTimeout(15_000);
  return context;
}
async function expectNotice(page, role, message) {
  const notice = operator(page).getByRole(role).filter({ hasText: message });
  await notice.waitFor();
  check(await notice.innerText() === message, 'Unexpected operator notice.');
}
async function clickResponse(page, button, method, path, expected, authorization) {
  let response;
  let exactRequests = 0;
  let otherLocalPosts = 0;
  let failedExactRequests = 0;
  const isExact = request => request.url() === origin + path && request.method() === method;
  const onRequest = request => {
    if (isExact(request)) exactRequests++;
    else if (request.method() === method && new URL(request.url()).origin === origin) otherLocalPosts++;
  };
  const onFailure = request => { if (isExact(request)) failedExactRequests++; };
  page.on('request', onRequest);
  page.on('requestfailed', onFailure);
  try {
    [response] = await Promise.all([
      page.waitForResponse(response =>
        response.url() === origin + path && response.request().method() === method),
      button.click().catch(() => { throw new JourneyError('Credential or simulation form button could not be activated.'); }),
    ]);
  } catch (error) {
    if (error instanceof JourneyError) throw error;
    // Only emit finite allowlisted UI classifications and counts, never raw DOM,
    // request URLs, headers, or browser exception text.
    const section = operator(page);
    const knownMessages = [
      ['invalid-proof', 'Enter the 64-hex-character operator bootstrap.'],
      ['invalid-workspace', 'Enter the configured workspace UUID.'],
      ['transport-unconfirmed', 'Operator request could not be confirmed.'],
      ['denied', 'Operator authorization denied.'],
      ['gateway-rejected', 'Operator gateway did not accept the request.'],
      ['unexpected-response', 'Unexpected operator response.'],
    ];
    let ui = 'no-known-alert';
    for (const [code, message] of knownMessages)
      if (await section.getByText(message, { exact: true }).count()) ui = code;
    throw new JourneyError('Expected real gateway response not observed; exact requests=' +
      exactRequests + ', other local same-method requests=' + otherLocalPosts +
      ', failed exact requests=' + failedExactRequests + ', UI=' + ui + '.');
  } finally {
    page.off('request', onRequest);
    page.off('requestfailed', onFailure);
  }
  check(response.status() === expected, 'Unexpected gateway response status.');
  check(!response.fromServiceWorker(), 'Gateway response came from a service worker.');
  check(/\bno-store\b/i.test(await response.headerValue('cache-control') ?? ''), 'Gateway response was cacheable.');
  const request = response.request();
  check(await request.headerValue('authorization') === authorization, 'Request did not use the expected scoped authorization.');
  check(!await request.headerValue('cookie'), 'Credential request included a cookie.');
  check(!await request.headerValue('referer'), 'Credential request included a referrer.');
  check(request.postData() === null, 'Unexpected credential request body.');
  return response;
}
async function assertNoPersistedCredential(page, tokens = []) {
  // Secrets remain only in the test process/in-memory client. Return booleans from the browser;
  // never print DOM, request headers, cookie data, storage state or actual response bodies.
  const values = [bootstrap, ...tokens].filter(Boolean);
  const leaked = await page.evaluate(secrets => {
    const searchable = [
      document.documentElement.outerHTML, document.body.innerText, location.href, document.cookie,
      ...Array.from(document.querySelectorAll('input, textarea'), field => field.value),
      ...performance.getEntriesByType('resource').map(entry => entry.name),
    ];
    for (const storage of [localStorage, sessionStorage]) {
      for (let index = 0; index < storage.length; index++) {
        const key = storage.key(index);
        searchable.push(key, storage.getItem(key));
      }
    }
    return searchable.some(value => secrets.some(secret => String(value ?? '').includes(secret)));
  }, values);
  check(!leaked, 'Private credential found in DOM, URL or browser storage.');
  // Includes HttpOnly cookies and IndexedDB. Do not write the snapshot to disk.
  const state = JSON.stringify(await page.context().storageState({ indexedDB: true }));
  check(!values.some(secret => state.includes(secret)), 'Private credential found in browser persistence.');
}
async function expectSignedOut(page) {
  await operator(page).getByRole('button', { name: 'Start session', exact: true }).waitFor();
  check(await replay(page).count() === 0, 'Private replay controls visible without operator session.');
  check(await operator(page).getByRole('table').count() === 0, 'Private evidence visible without operator session.');
}
async function open(page) {
  check((await page.goto(origin + '/'))?.status() === 200, 'Private console did not load.');
  await expectSignedOut(page);
}
async function logIn(page, targetWorkspace = workspace, expected = 201) {
  const section = operator(page);
  const workspaceInput = section.getByLabel('Workspace UUID', { exact: true });
  const bootstrapInput = section.locator('input[type=password]');
  try { await workspaceInput.fill(targetWorkspace); await bootstrapInput.fill(bootstrap); }
  catch { throw new JourneyError('Private operator form inputs could not be filled.'); }
  check(await workspaceInput.evaluate(el => el.validity.valid) && await bootstrapInput.evaluate(el => el.validity.valid),
    'Private operator form inputs failed native validation.');
  const response = await clickResponse(page, section.getByRole('button', { name: 'Start session', exact: true }),
    'POST', '/api/workspaces/' + targetWorkspace + '/demo/session', expected, 'ChronicleGateDemo ' + bootstrap);
  if (expected !== 201) {
    try { await expectNotice(page, 'alert', 'Operator authorization denied.'); }
    catch { throw new JourneyError('Denied response did not produce expected operator alert.'); }
    await expectSignedOut(page);
    check(await bootstrapInput.inputValue() === '',
      'Bootstrap input was not cleared.');
    await assertNoPersistedCredential(page);
    return;
  }
  const body = await response.json();
  check(typeof body.accessToken === 'string' && tokenPattern.test(body.accessToken), 'Invalid operator session token shape.');
  check(Date.parse(body.expiresAt) > Date.now(), 'Invalid operator session expiry.');
  try { await expectNotice(page, 'status', 'Private operator session started.'); }
  catch { throw new JourneyError('Session response did not produce expected operator status.'); }
  await replay(page).waitFor();
  await assertNoPersistedCredential(page, [body.accessToken]);
  return body.accessToken;
}
// A wrapping label around a native select may include option text when Playwright
// computes getByLabel text. Match the semantic combobox and label prefix instead.
async function selectReplayOption(section, label, value) {
  const control = section.getByRole('combobox', { name: new RegExp('^' + label + '(?:\\s|$)') });
  try {
    await control.selectOption(value);
    check(await control.inputValue() === value, 'Replay option was not selected: ' + label + '.');
  } catch (error) {
    if (error instanceof JourneyError) throw error;
    throw new JourneyError('Could not select replay option: ' + label + '.');
  }
}
async function fillReplayInputs(section, id, stock) {
  try { await section.getByLabel('Synthetic order UUID', { exact: true }).fill(id); }
  catch { throw new JourneyError('Could not fill synthetic order UUID.'); }
  try { await section.getByLabel('Hypothetical stock at replay start', { exact: true }).fill(String(stock)); }
  catch { throw new JourneyError('Could not fill hypothetical stock.'); }
}
async function model(page, token, fixture, evidenceIds) {
  const section = replay(page);
  await fillReplayInputs(section, order, fixture.stock);
  await selectReplayOption(section, 'Simulation mode', fixture.mode);
  if (fixture.mode === 'Selective') {
    await selectReplayOption(section, 'Start after pending attempt', '1');
    await selectReplayOption(section, 'End at observed attempt', '2');
  }
  if (fixture.mode === 'Fault') {
    await selectReplayOption(section, 'Observed attempt to inject', String(fixture.inject));
    await selectReplayOption(section, 'Registered fault', fixture.fault);
  }
  const response = await clickResponse(page, section.getByRole('button', { name: 'Run isolated simulation', exact: true }),
    'GET', orderPath(order, fixture.tail), 200, 'Bearer ' + token);
  const result = await response.json();
  check(Object.keys(result).sort().join(',') === 'assumedStock,mode,orderId,steps' &&
    result.orderId === order && result.mode === fixture.mode && result.assumedStock === fixture.stock &&
    Array.isArray(result.steps) && result.steps.length === fixture.steps.length,
    'Unexpected replay envelope or mode.');
  try { await expectNotice(page, 'status', 'Isolated synthetic simulation completed. No live effects.'); }
  catch { throw new JourneyError('Replay response did not produce expected completion notice.'); }
  const table = section.getByRole('table', { name: 'Observed evidence versus simulated outcome', exact: true });
  try { await table.waitFor(); }
  catch { throw new JourneyError('Replay result table was not rendered.'); }
  const rows = table.locator('tbody tr');
  check(await rows.count() === fixture.steps.length, 'Rendered result had unexpected attempt count.');
  for (const [index, expected] of fixture.steps.entries()) {
    const [attempt, observed, observedUnits, simulated, simulatedUnits, stockAfter, skipped, duplicate, note] = expected;
    const step = result.steps[index];
    check(Object.keys(step).sort().join(',') ===
      'attempt,duplicateIgnored,observedConsumedUnits,observedEventId,observedState,simulatedConsumedUnits,simulatedState,simulatedStockAfter,skippedAfterTerminal',
      'Unexpected replay response fields.');
    check(step.attempt === attempt && idPattern.test(step.observedEventId) && step.observedEventId === expectedEvidence.get(attempt) &&
      step.observedState === observed && step.observedConsumedUnits === observedUnits &&
      step.simulatedState === simulated && step.simulatedConsumedUnits === simulatedUnits &&
      step.simulatedStockAfter === stockAfter && step.skippedAfterTerminal === skipped &&
      step.duplicateIgnored === duplicate, 'Replay response differed from the fixture outcome.');
    if (evidenceIds.has(attempt)) {
      check(evidenceIds.get(attempt) === step.observedEventId, 'Replay changed recorded evidence.');
    } else {
      check(![...evidenceIds.values()].includes(step.observedEventId), 'Recorded attempt evidence IDs were duplicated.');
      evidenceIds.set(attempt, step.observedEventId);
    }
    const row = rows.nth(index);
    check((await row.getByRole('rowheader').textContent())?.trim().replace(/\s+/g, ' ') === attempt + ' ' + step.observedEventId,
      'Rendered recorded evidence did not match gateway.');
    const cells = await row.getByRole('cell').allTextContents();
    check(cells.join('|') === [
      observed + ' · ' + observedUnits + ' consumed', simulated + ' · ' + simulatedUnits + ' consumed',
      String(stockAfter), note,
    ].join('|'), 'Rendered comparison did not match gateway and fixture.');
  }
  await assertNoPersistedCredential(page, [token]);
}
async function missing(page, token, id) {
  const section = replay(page);
  await fillReplayInputs(section, id, 5);
  await selectReplayOption(section, 'Simulation mode', 'Full');
  const response = await clickResponse(page, section.getByRole('button', { name: 'Run isolated simulation', exact: true }),
    'GET', orderPath(id), 404, 'Bearer ' + token);
  try { await expectNotice(page, 'alert', 'Synthetic order unavailable.'); }
  catch { throw new JourneyError('Unavailable order did not produce the expected identical alert.'); }
  check(await section.getByRole('table').count() === 0, 'Unavailable order left stale private evidence displayed.');
  // The client deliberately cancels non-success response streams. Chromium may
  // discard their bodies, so verify the empty denial independently over the
  // identical real scoped endpoint, without altering browser behavior.
  check(response.status() === 404, 'Unavailable order returned an unexpected status.');
  await apiStatus(page, orderPath(id), 404, token);
  try { await assertNoPersistedCredential(page, [token]); }
  catch (error) {
    if (error instanceof JourneyError) throw error;
    throw new JourneyError('Could not verify browser persistence after denial.');
  }
}
async function apiStatus(page, path, expected, token) {
  // Direct real request checks scope and revocation independently of local UI state.
  // No redirects or arbitrary host; never output headers or body.
  const response = await page.context().request.get(origin + path, {
    maxRedirects: 0,
    headers: token ? { Authorization: 'Bearer ' + token } : {},
  });
  try {
    check(response.status() === expected, 'Unexpected direct authorization response.');
    check(/\bno-store\b/i.test(response.headers()['cache-control'] ?? ''), 'Direct response was cacheable.');
    check(await response.text() === '', 'Denied response exposed an unexpected body.');
  } finally {
    await response.dispose();
  }
}
const fixtures = [
  { mode: 'Full', stock: 5, tail: 'replay?stock=5', steps: [
    [1, 'Pending', 0, 'Pending', 0, 5, false, false, 'Same recorded outcome'],
    [2, 'Paid', 2, 'Paid', 2, 3, false, false, 'Same recorded outcome'],
  ] },
  { mode: 'Selective', stock: 1, tail: 'replay?stock=1&anchor=1&through=2', steps: [
    [2, 'Paid', 2, 'SoldOut', 0, 1, false, false, 'Outcome differs'],
  ] },
  { mode: 'Fault', stock: 5, fault: 'PaymentRecovery', inject: 1,
    tail: 'fault?stock=5&attempt=1&kind=PaymentRecovery', steps: [
      [1, 'Pending', 0, 'Paid', 2, 3, false, false, 'Outcome differs'],
      [2, 'Paid', 2, 'Paid', 2, 3, true, false, 'Skipped after terminal result'],
    ] },
  { mode: 'Fault', stock: 5, fault: 'DuplicateEvent', inject: 2,
    tail: 'fault?stock=5&attempt=2&kind=DuplicateEvent', steps: [
      [1, 'Pending', 0, 'Pending', 0, 5, false, false, 'Same recorded outcome'],
      [2, 'Paid', 2, 'Paid', 2, 3, false, true, 'Duplicate ignored'],
    ] },
];

let browser;
let stage = 'validate disposable configuration';
try {
  check(process.env.CG_E2E_ORIGIN === origin && /^[0-9a-f]{64}$/i.test(bootstrap),
    'A fixed loopback origin and disposable 64-hex bootstrap are required.');
  stage = 'load private console';
  browser = await chromium.launch();
  const context = await createContext(browser);
  const page = await context.newPage();
  await open(page);
  stage = 'independent gateway denial probe before browser login';
  const denial = await context.request.post(origin + '/api/workspaces/' + foreignWorkspace + '/demo/session', {
    maxRedirects: 0,
    headers: { Authorization: 'ChronicleGateDemo ' + bootstrap },
  });
  try {
    check(denial.status() === 403, 'Independent wrong-workspace gateway denial did not return HTTP 403.');
    check(/\bno-store\b/i.test(denial.headers()['cache-control'] ?? ''), 'Independent denial was cacheable.');
    check(await denial.text() === '', 'Independent denial exposed a response body.');
  } finally { await denial.dispose(); }
  stage = 'deny wrong workspace login';
  await logIn(page, foreignWorkspace, 403);
  stage = 'start authorized human session';
  const token = await logIn(page);
  const evidenceIds = new Map();
  for (const fixture of fixtures) {
    stage = 'compare ' + fixture.mode + (fixture.fault ? ' ' + fixture.fault : '');
    await model(page, token, fixture, evidenceIds);
  }
  stage = 'compare unchanged recorded outcome after simulations';
  await model(page, token, fixtures[0], evidenceIds);
  stage = 'deny foreign-only order without evidence';
  await missing(page, token, foreignOnly);
  stage = 'deny absent order with identical empty denial';
  await missing(page, token, absent);
  stage = 'deny foreign workspace route using valid local session';
  await apiStatus(page, orderPath().replace(workspace, foreignWorkspace), 403, token);
  stage = 'prove fresh page isolation';
  const fresh = await context.newPage();
  await open(fresh);
  await assertNoPersistedCredential(fresh, [token]);
  await apiStatus(fresh, orderPath(), 401);
  // Restore a visible comparison so logout must remove both proof and result.
  stage = 'restore private result before logout';
  await model(page, token, fixtures[0], evidenceIds);
  stage = 'revoke and clear private state';
  await clickResponse(page, operator(page).getByRole('button', { name: 'Revoke and sign out', exact: true }),
    'POST', prefix + 'session/revoke', 204, 'Bearer ' + token);
  await expectNotice(page, 'status', 'Server confirmed session revocation.');
  await expectSignedOut(page);
  await assertNoPersistedCredential(page, [token]);
  await apiStatus(page, orderPath(), 403, token);
  stage = 'verify reload remains signed out';
  await page.reload();
  await expectSignedOut(page);
  await assertNoPersistedCredential(page, [token]);
  console.log('Private operator browser journey passed real session, full/selective replay, recovery/duplicate fault, scope denial, unchanged observed evidence, revocation and storage isolation.');
} catch (error) {
  // Playwright errors can contain sensitive request headers or input values.
  console.error('Private operator browser journey failed at ' + stage + '. ' +
    (error instanceof JourneyError ? error.message : 'Browser operation failed or timed out.'));
  process.exitCode = 1;
} finally {
  await browser?.close();
}
