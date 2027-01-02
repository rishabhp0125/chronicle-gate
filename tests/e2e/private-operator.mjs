import { chromium } from 'playwright';
import { createHash } from 'node:crypto';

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
async function clickResponse(page, button, method, path, expected, authorization, body = null) {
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
  if (body === null) check(request.postData() === null, 'Unexpected credential request body.');
  else {
    check(/^application\/json(?:;|$)/i.test(await request.headerValue('content-type') ?? ''), 'Policy request was not JSON.');
    let submitted;
    try { submitted = request.postDataJSON(); }
    catch { throw new JourneyError('Malformed policy request JSON.'); }
    check(JSON.stringify(submitted) === JSON.stringify(body), 'Unexpected policy request JSON.');
  }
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
  check(await lineageSection(page).count() === 0, 'Private lineage controls visible without operator session.');
  for (const name of ['Save new draft', 'Simulate saved version', 'Activate reviewed version'])
    check(await operator(page).getByRole('button', { name, exact: true }).count() === 0, 'Policy action visible without operator session.');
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
  // Replay is a read-only simulation. Independently verify the same real
  // request and compare exact DTO and fixture values against browser rendering,
  // without depending on Chromium's retention of the intercepted body.
  const result = await readOnlyMetadata(page, response, orderPath(order, fixture.tail));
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
function policyEditor(page) {
  return page.getByRole('region', { name: 'Policy draft editor', exact: true });
}
function policyButton(page, name) {
  return operator(page).getByRole('button', { name, exact: true });
}
function policyPath(operation, targetWorkspace = workspace) {
  return '/api/workspaces/' + targetWorkspace + '/demo/policy/' + operation;
}
async function policyDenial(page, operation, expected, body, token, targetWorkspace = workspace) {
  const response = await page.context().request.post(origin + policyPath(operation, targetWorkspace), {
    maxRedirects: 0,
    headers: token ? { Authorization: 'Bearer ' + token } : {},
    data: body,
  });
  try {
    check(response.status() === expected, 'Unexpected policy denial status.');
    check(/\bno-store\b/i.test(response.headers()['cache-control'] ?? ''), 'Policy denial was cacheable.');
    check(await response.text() === '', 'Policy denial exposed an unexpected body.');
  } finally { await response.dispose(); }
}
async function saveDraft(page, token, rules) {
  const response = await clickResponse(page, policyButton(page, 'Save new draft'),
    'POST', policyPath('drafts'), 201, 'Bearer ' + token, { rules });
  const body = await response.json();
  check(Object.keys(body).join(',') === 'versionId' && typeof body.versionId === 'string' &&
    idPattern.test(body.versionId), 'Unexpected saved version envelope.');
  await expectNotice(page, 'status', 'Draft saved as a new immutable version; not activated.');
  await operator(page).getByText('Saved version: ' + body.versionId, { exact: true }).waitFor();
  check(await policyButton(page, 'Activate reviewed version').count() === 0,
    'Saving unexpectedly displayed an activation control.');
  check(await policyButton(page, 'Simulate saved version').isEnabled(), 'Saved version could not be simulated.');
  await assertNoPersistedCredential(page, [token]);
  return body.versionId;
}
async function simulateDraft(page, token, versionId, expectedAllowed) {
  const response = await clickResponse(page, policyButton(page, 'Simulate saved version'),
    'POST', policyPath('simulate'), 200, 'Bearer ' + token, { versionId });
  const result = await response.json();
  check(Object.keys(result).sort().join(',') ===
    'baselineAllowed,candidateAllowed,cases,changed,generation,reviewId,versionId' &&
    typeof result.reviewId === 'string' && idPattern.test(result.reviewId) &&
    result.versionId === versionId && result.generation === 1 && result.cases === 18 &&
    result.baselineAllowed === 0 && result.candidateAllowed === expectedAllowed &&
    result.changed === expectedAllowed, 'Unexpected synthetic policy review results.');
  await expectNotice(page, 'status', 'Synthetic review ready; no active policy change.');
  await operator(page).getByRole('heading', { name: 'Server simulation · generation 1', exact: true }).waitFor();
  const metrics = operator(page).locator('dl.operator-metrics');
  check((await metrics.locator('dt').allTextContents()).join('|') === 'Cases|Baseline allowed|Candidate allowed|Changed' &&
    (await metrics.locator('dd').allTextContents()).join('|') === '18|0|' + expectedAllowed + '|' + expectedAllowed,
    'Rendered policy review metrics did not match the fixture and gateway.');
  const confirm = operator(page).getByRole('checkbox', {
    name: 'I reviewed these synthetic results and intend to activate this exact version.', exact: true,
  });
  check(!await confirm.isChecked() && await policyButton(page, 'Activate reviewed version').isDisabled(),
    'Activation was not gated on explicit review confirmation.');
  await assertNoPersistedCredential(page, [token]);
  return result.reviewId;
}
async function policyJourney(page, token) {
  const editor = policyEditor(page);
  const source = editor.getByLabel('Declarative draft (JSON)', { exact: true });
  const confirm = operator(page).getByRole('checkbox', {
    name: 'I reviewed these synthetic results and intend to activate this exact version.', exact: true,
  });
  const policyRequests = [];
  const captureRequest = request => {
    if (request.method() !== 'POST') return;
    const url = new URL(request.url());
    if (url.origin === origin && url.pathname.includes('/demo/policy/'))
      policyRequests.push(url.pathname);
  };
  page.on('request', captureRequest);
  try {
    stage = 'policy visual draft and local validation';
    check(await policyButton(page, 'Simulate saved version').isDisabled() &&
      await policyButton(page, 'Activate reviewed version').count() === 0,
      'Policy simulation or activation was available without a saved draft.');
    await editor.getByRole('button', { name: 'Add allow', exact: true }).click();
    const scope = editor.getByRole('combobox', { name: /^Row scope(?:\s|$)/ });
    await scope.selectOption('actorOwned');
    check(await scope.inputValue() === 'actorOwned', 'Visual row scope did not update.');
    await editor.getByLabel('Visible fields (comma separated)', { exact: true }).fill('name,email');
    await editor.getByLabel('Masked fields (comma separated)', { exact: true }).fill('email');
    const firstDraft = JSON.parse(await source.inputValue());
    check(firstDraft.rules.length === 1 && idPattern.test(firstDraft.rules[0].ruleId) &&
      firstDraft.rules[0].effect === 'allow' && firstDraft.rules[0].scope === 'actorOwned' &&
      firstDraft.rules[0].resource === 'customer' && firstDraft.rules[0].action === 'read' &&
      firstDraft.rules[0].requiredRole === 'reader' && firstDraft.rules[0].requiredPurpose === 'support' &&
      firstDraft.rules[0].fields.join(',') === 'name,email' && firstDraft.rules[0].maskedFields.join(',') === 'email',
      'Visual policy draft did not synchronize to declarative JSON.');
    check(policyRequests.length === 0, 'Local editor unexpectedly contacted a policy mutation route.');

    stage = 'save and review actor-owned candidate without activation';
    const actorRule = { effect:'allow', role:'reader', scope:'actor-owned', fields:['name','email'], maskedFields:['email'] };
    const firstVersion = await saveDraft(page, token, [actorRule]);
    const firstReview = await simulateDraft(page, token, firstVersion, 2);
    await confirm.check();
    check(await policyButton(page, 'Activate reviewed version').isEnabled(),
      'Explicit confirmation did not enable activation.');

    stage = 'invalidate confirmed review on declarative edit';
    const nextDraft = { rules: [{ ...firstDraft.rules[0], scope:'workspace' }] };
    await source.fill(JSON.stringify(nextDraft, null, 2));
    await operator(page).getByRole('heading', { name: /^Server simulation/ }).waitFor({ state: 'hidden' });
    check(await confirm.count() === 0 && await policyButton(page, 'Activate reviewed version').count() === 0 &&
      await policyButton(page, 'Save new draft').isDisabled() && await policyButton(page, 'Simulate saved version').isDisabled(),
      'Unapplied declarative changes left stale confirmation or enabled policy actions.');
    await editor.getByRole('button', { name: 'Apply JSON', exact: true }).click();
    check(await scope.inputValue() === 'workspace', 'Declarative scope did not update the visual editor.');
    check(await policyButton(page, 'Save new draft').isEnabled() && await policyButton(page, 'Simulate saved version').isDisabled() &&
      await policyButton(page, 'Activate reviewed version').count() === 0,
      'Changed draft did not require a new save and review.');
    check(policyRequests.length === 2, 'Editing or confirming caused an unexpected policy request.');

    stage = 'save and review updated workspace candidate';
    const secondVersion = await saveDraft(page, token, [{ ...actorRule, scope:'workspace' }]);
    check(secondVersion !== firstVersion, 'New draft did not receive a new immutable version.');
    const secondReview = await simulateDraft(page, token, secondVersion, 4);
    check(firstReview !== secondReview, 'New review reused a previous review ID.');

    stage = 'deny unauthenticated, cross-workspace and invalid policy requests';
    await policyDenial(page, 'simulate', 401, { versionId: secondVersion });
    await policyDenial(page, 'activate', 403, { reviewId: secondReview }, token, foreignWorkspace);
    await policyDenial(page, 'activate', 400, { reviewId: secondReview, extra: true }, token);
    check(policyRequests.length === 4 && !await confirm.isChecked() &&
      await policyButton(page, 'Activate reviewed version').isDisabled(),
      'Policy review changed without an explicit browser confirmation.');

    stage = 'explicitly confirm and activate only the exact second review';
    await confirm.check();
    check(await policyButton(page, 'Activate reviewed version').isEnabled(),
      'Explicit confirmation did not enable reviewed activation.');
    await clickResponse(page, policyButton(page, 'Activate reviewed version'),
      'POST', policyPath('activate'), 204, 'Bearer ' + token, { reviewId: secondReview });
    await expectNotice(page, 'status', 'Server confirmed reviewed policy activation.');
    check(await confirm.count() === 0 && await policyButton(page, 'Activate reviewed version').count() === 0,
      'Consumed review or confirmation remained available after activation.');
    check(policyRequests.join('|') === ['drafts','simulate','drafts','simulate','activate'].map(operation => policyPath(operation)).join('|'),
      'Unexpected browser policy mutation sequence.');

    stage = 'reject stale and consumed reviews after activation';
    await policyDenial(page, 'activate', 409, { reviewId: firstReview }, token);
    await policyDenial(page, 'activate', 409, { reviewId: secondReview }, token);
    await assertNoPersistedCredential(page, [token]);
  } finally { page.off('request', captureRequest); }
}
// The only customer URLs are the fixed disposable synthetic route and its bounded
// lineage metadata route. The client cancels the customer body by design.
const foreignLineageNode = '99999999-9999-4999-8999-999999999999';
// Verify the fixed fixture's opaque identities independently using the documented
// synthetic projection namespace. .NET Guid uses little endian for the first
// three fields. No raw values are derived or serialized.
function projectionId(label, seed) {
  const bytes = createHash('sha256').update('cg-customer-lineage-v1:' + workspace + ':' + seed + ':' + label, 'utf8').digest();
  const hex = bytes.subarray(0,16);
  const parts = [
    Buffer.from(hex.subarray(0,4)).reverse(), Buffer.from(hex.subarray(4,6)).reverse(),
    Buffer.from(hex.subarray(6,8)).reverse(), hex.subarray(8,10), hex.subarray(10,16),
  ];
  return parts.map(part => part.toString('hex')).join('-');
}
function lineageSection(page) {
  return operator(page).getByRole('region', { name: 'Lineage', exact: true });
}
function lineagePath(id, direction, depth) {
  return prefix + 'lineage/' + id + (direction ? '?direction=' + direction + '&depth=' + depth : '');
}
async function assertNoCustomerValues(page) {
  await assertNoPersistedCredential(page, ['Synthetic Customer', 'synthetic@example.invalid', 'SYNTHETIC-ONLY']);
}
async function denyBaselineCustomer(page, token) {
  // The browser client intentionally signs out on any 403. Check the baseline
  // independently without causing a second login or creating a duplicate audit.
  const response = await page.context().request.get(origin + prefix + 'customer', {
    maxRedirects: 0, headers: { Authorization: 'Bearer ' + token },
  });
  try {
    check(response.status() === 403, 'Default-deny customer policy did not deny the projection.');
    check(/\bno-store\b/i.test(response.headers()['cache-control'] ?? ''), 'Denied customer response was cacheable.');
    check(!response.headers()['cg-lineage-root-id'] && await response.text() === '',
      'Denied customer projection exposed a root or response body.');
  } finally { await response.dispose(); }
  check(await lineageSection(page).getByRole('table').count() === 0, 'Denied baseline showed lineage evidence.');
}
async function checkLineageResponse(response, expectedPath, token) {
  check(response.url() === origin + expectedPath && response.request().method() === 'GET' &&
    response.status() === 200 && !response.fromServiceWorker(), 'Unexpected real lineage response.');
  check(/\bno-store\b/i.test(await response.headerValue('cache-control') ?? ''), 'Lineage response was cacheable.');
  const request = response.request();
  check(await request.headerValue('authorization') === 'Bearer ' + token && !await request.headerValue('cookie') &&
    !await request.headerValue('referer') && request.postData() === null, 'Unexpected lineage request scope or body.');
}
async function readOnlyMetadata(page, response, path) {
  // A real browser response and independent real GET are required. The
  // read-only DTO is compared with browser rendering; mutable requests still
  // use their actual response body. No request interception changes or mocks.
  const authorization = await response.request().headerValue('authorization');
  check(response.url() === origin + path && response.status() === 200 &&
    /^application\/json(?:;|$)/i.test(await response.headerValue('content-type') ?? '') &&
    typeof authorization === 'string' && authorization.startsWith('Bearer '),
    'Unexpected browser read-only metadata response.');
  const probe = await page.context().request.get(origin + path, {
    maxRedirects: 0, headers: { Authorization: authorization },
  });
  try {
    check(probe.status() === 200 &&
      /\bno-store\b/i.test(probe.headers()['cache-control'] ?? '') &&
      /^application\/json(?:;|$)/i.test(probe.headers()['content-type'] ?? ''),
      'Independent read-only metadata request did not return uncached JSON.');
    try { return await probe.json(); }
    catch { throw new JourneyError('Independent read-only metadata response was not readable JSON.'); }
  } finally { await probe.dispose(); }
}
async function readLineage(page, response, root, kind, expectedCount, direction, depth) {
  const graph = await readOnlyMetadata(page, response, lineagePath(root, direction, depth));
  check(Object.keys(graph).sort().join(',') === (direction ? 'depth,direction,neighbors,root,truncated' : 'neighbors,root,truncated') &&
    Object.keys(graph.root).sort().join(',') === 'kind,nodeId' && graph.root.nodeId === root && graph.root.kind === kind &&
    graph.truncated === false && Array.isArray(graph.neighbors) && graph.neighbors.length === expectedCount &&
    (!direction || graph.direction === direction && graph.depth === depth), 'Unexpected bounded lineage envelope.');
  check(new Set(graph.neighbors.map(e => e.edgeId)).size === expectedCount, 'Duplicate lineage edges.');
  for (const e of graph.neighbors) {
    check(Object.keys(e).sort().join(',') === 'confidence,edgeId,evidenceEventId,relation,sourceId,sourceKind,targetId,targetKind' &&
      [e.edgeId,e.sourceId,e.targetId,e.evidenceEventId].every(id => typeof id === 'string' && idPattern.test(id)) &&
      e.sourceId !== e.targetId && e.confidence === 'Observed', 'Lineage edge lacked expected observed metadata.');
  }
  const section = lineageSection(page);
  await expectNotice(page, 'status', 'Lineage loaded.');
  check(await section.getByLabel('Lineage node UUID', { exact: true }).inputValue() === root, 'Lineage root input did not match gateway.');
  await section.getByText(kind + ' ' + root, { exact: true }).first().waitFor();
  if (direction) {
    const summary = (direction === 'upstream' ? 'Upstream' : 'Downstream') + ' exploration · up to ' + depth +
      (depth === 1 ? ' hop' : ' hops') + ' · ' + expectedCount + ' edges shown (limit 128)';
    await section.getByText(summary, { exact: true }).waitFor();
  }
  if (expectedCount === 0) {
    await section.getByText(direction ? 'No edges within this direction and depth.' : 'No adjacent edges.', { exact: true }).waitFor();
    check(await section.getByRole('table').count() === 0, 'Empty graph displayed stale edges.');
  } else {
    const table = section.getByRole('table', { name: direction ? 'Directional lineage edges' : 'Adjacent lineage edges', exact: true });
    await table.waitFor();
    const rows = table.locator('tbody tr');
    check(await rows.count() === expectedCount, 'Rendered lineage edge count did not match gateway.');
    for (const [index, edge] of graph.neighbors.entries()) {
      const outgoing = edge.sourceId === root;
      const adjacent = outgoing ? edge.targetKind + ' ' + edge.targetId : edge.sourceKind + ' ' + edge.sourceId;
      const expected = direction
        ? [edge.sourceKind + ' ' + edge.sourceId, edge.relation, edge.targetKind + ' ' + edge.targetId, edge.confidence, edge.evidenceEventId]
        : [outgoing ? 'Outgoing' : 'Incoming', edge.relation, adjacent, edge.confidence, edge.evidenceEventId];
      const actual = (await rows.nth(index).getByRole('cell').allTextContents()).map(value => value.trim().replace(/\s+/g,' '));
      check(actual.join('|') === expected.join('|'), 'Rendered lineage evidence differed from gateway metadata.');
    }
  }
  return graph;
}
async function lineageJourney(page, token) {
  const section = lineageSection(page);
  const node = section.getByLabel('Lineage node UUID', { exact: true });
  const openNode = section.getByRole('button', { name: 'Open node', exact: true });
  stage = 'read allowed customer and open observed lineage';
  // Register both response waits before clicking—the second URL depends on a
  // root allocated with the observed audit. Never read the canceled customer body.
  const [customer, initial] = await Promise.all([
    page.waitForResponse(r => r.url() === origin + prefix + 'customer' && r.request().method() === 'GET'),
    page.waitForResponse(r => r.url().startsWith(origin + prefix + 'lineage/') && r.request().method() === 'GET'),
    section.getByRole('button', { name: 'Read customer and open lineage', exact: true }).click(),
  ]);
  await checkLineageResponse(customer, prefix + 'customer', token);
  const root = await customer.headerValue('cg-lineage-root-id');
  check(typeof root === 'string' && idPattern.test(root), 'Allowed customer did not expose an opaque lineage root.');
  await checkLineageResponse(initial, lineagePath(root), token);
  const oneHop = await readLineage(page, initial, root, 'DerivedOutput', 2);
  const audit = oneHop.neighbors[0].evidenceEventId;
  const transforms = new Set(oneHop.neighbors.map(e => e.sourceId));
  const expectedTransforms = new Set([projectionId('project:name', audit), projectionId('mask:email', audit)]);
  check(root === projectionId('output', audit) && [...expectedTransforms].every(id => transforms.has(id)),
    'Observed transforms did not correspond to projected name and masked email.');
  check(transforms.size === 2 && oneHop.neighbors.every(e => e.targetId === root &&
    e.sourceKind === 'Transformation' && e.targetKind === 'DerivedOutput' && e.relation === 'Derives' &&
    e.evidenceEventId === audit), 'Projection did not cite the same observed event for both visible fields.');

  stage = 'inspect two-hop upstream projection relationships';
  await selectReplayOption(section, 'Direction', 'upstream');
  await selectReplayOption(section, 'Maximum depth', '2');
  const upstream = await readLineage(page, await clickResponse(page, openNode, 'GET', lineagePath(root,'upstream',2), 200, 'Bearer ' + token),
    root, 'DerivedOutput', 4, 'upstream', 2);
  const reads = upstream.neighbors.filter(e => e.relation === 'Reads');
  const derivations = upstream.neighbors.filter(e => e.relation === 'Derives');
  const customerResource = '88888888-8888-4888-8888-888888888888';
  check(reads.some(e => e.sourceId === projectionId('field:name', customerResource) &&
    e.targetId === projectionId('project:name', audit)) &&
    reads.some(e => e.sourceId === projectionId('field:email', customerResource) &&
    e.targetId === projectionId('mask:email', audit)),
    'Upstream graph did not bind projected and masked fields to their corresponding transforms.');
  check(reads.length === 2 && derivations.length === 2 && new Set(reads.map(e => e.sourceId)).size === 2 &&
    new Set(reads.map(e => e.targetId)).size === 2 && reads.every(e => e.sourceKind === 'Field' &&
      e.targetKind === 'Transformation' && transforms.has(e.targetId)) &&
    upstream.neighbors.every(e => e.evidenceEventId === audit) &&
    derivations.every(e => oneHop.neighbors.some(original => JSON.stringify(original) === JSON.stringify(e))),
    'Upstream exploration did not preserve observed field-to-transformation-to-projection evidence.');

  stage = 'follow field endpoint and inspect downstream evidence';
  const field = reads[0].sourceId;
  const fieldButton = section.getByRole('button', { name: 'Field ' + field, exact: true });
  const empty = await clickResponse(page, fieldButton, 'GET', lineagePath(field,'upstream',2), 200, 'Bearer ' + token);
  await readLineage(page, empty, field, 'Field', 0, 'upstream', 2);
  await selectReplayOption(section, 'Direction', 'downstream');
  const downstream = await readLineage(page, await clickResponse(page, openNode, 'GET', lineagePath(field,'downstream',2), 200, 'Bearer ' + token),
    field, 'Field', 2, 'downstream', 2);
  check(downstream.neighbors.some(e => JSON.stringify(e) === JSON.stringify(reads[0])) &&
    downstream.neighbors.some(e => derivations.some(d => d.sourceId === reads[0].targetId && JSON.stringify(e) === JSON.stringify(d))),
    'Downstream exploration did not reconstruct the same observed branch.');
  await assertNoCustomerValues(page);
  await assertNoPersistedCredential(page, [token]);

  stage = 'deny foreign-only and absent lineage roots identically';
  await selectReplayOption(section, 'Direction', 'both');
  for (const missingId of [foreignLineageNode, absent]) {
    await node.fill(missingId);
    await clickResponse(page, openNode, 'GET', lineagePath(missingId), 404, 'Bearer ' + token);
    await expectNotice(page, 'alert', 'Lineage node unavailable.');
    check(await section.getByRole('table').count() === 0, 'Denied lineage request retained stale evidence.');
    // Empty denial independently over the same real route, no browser stream inspection.
    await apiStatus(page, lineagePath(missingId), 404, token);
  }
  await apiStatus(page, lineagePath(root).replace(workspace, foreignWorkspace), 403, token);
  await apiStatus(page, lineagePath(root), 401);
  await assertNoCustomerValues(page);

  // Leave a real visible projection in the current session for the logout check.
  stage = 'restore authorized graph before logout';
  await node.fill(root);
  await readLineage(page, await clickResponse(page, openNode, 'GET', lineagePath(root), 200, 'Bearer ' + token),
    root, 'DerivedOutput', 2);
  return root;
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
  stage = 'default-deny customer projection before policy activation';
  await denyBaselineCustomer(page, token);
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
  await policyJourney(page, token);
  const lineageRoot = await lineageJourney(page, token);
  stage = 'revoke and clear private state';
  await clickResponse(page, operator(page).getByRole('button', { name: 'Revoke and sign out', exact: true }),
    'POST', prefix + 'session/revoke', 204, 'Bearer ' + token);
  await expectNotice(page, 'status', 'Server confirmed session revocation.');
  await expectSignedOut(page);
  await assertNoPersistedCredential(page, [token]);
  await apiStatus(page, orderPath(), 403, token);
  await policyDenial(page, 'simulate', 403, { versionId: absent }, token);
  await apiStatus(page, lineagePath(lineageRoot), 403, token);
  await assertNoCustomerValues(page);
  stage = 'verify reload remains signed out';
  await page.reload();
  await expectSignedOut(page);
  await assertNoPersistedCredential(page, [token]);
  console.log('Private operator browser journey passed real session, full/selective replay, recovery/duplicate fault, scope denial, unchanged observed evidence, visual/declarative policy save, synthetic review, confirmed activation, stale review denial, observed projection lineage, bounded directional exploration, lineage denial, revocation and storage isolation.');
} catch (error) {
  // Playwright errors can contain sensitive request headers or input values.
  console.error('Private operator browser journey failed at ' + stage + '. ' +
    (error instanceof JourneyError ? error.message : 'Browser operation failed or timed out.'));
  process.exitCode = 1;
} finally {
  await browser?.close();
}


