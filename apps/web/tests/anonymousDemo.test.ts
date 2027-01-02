import assert from 'node:assert/strict';
import { test } from 'node:test';
import { AnonymousDemoClient, AnonymousDemoError, anonymousDemoOrigin } from '../src/anonymousDemo.ts';

const origin = 'https://console.example.test';
const path = '/api/demo/anonymous/session';
const now = Date.parse('2026-12-29T12:00:00Z');
const scopeResponse = {
  sessionId: '91c03ab1-a0d8-48d4-8256-52350ddf2018',
  workspaceId: '6e7c2556-124b-4bc3-9c73-b85be522c718',
  expiresAt: '2026-12-29T12:15:00.1234567+00:00',
};
const secret = 'b9'.repeat(32);
const issued = { ...scopeResponse, secret };
const proof = 'ChronicleGateAnonymous ' + scopeResponse.sessionId + '.' + secret;

function mockClient(...responses: Response[]) {
  const requests: { url: string; init?: RequestInit }[] = [];
  const client = new AnonymousDemoClient(origin, async (input, init) => {
    requests.push({ url: String(input), init });
    const response = responses.shift();
    assert.ok(response, 'unexpected request');
    return response;
  }, () => now);
  return { client, requests };
}

function signal() {
  return new AbortController().signal;
}

function hasCode(code: AnonymousDemoError['code']) {
  return (error: unknown) => error instanceof AnonymousDemoError && error.code === code &&
    !error.message.includes(secret);
}

test('requires explicit opt-in and a canonical HTTPS page origin', async () => {
  assert.equal(anonymousDemoOrigin(false, origin), null);
  assert.equal(anonymousDemoOrigin(true, origin), origin);
  for (const input of ['http://localhost:5173', '//console.example.test', origin + '/', origin + '?next=x',
    origin + '#secret', 'https://name@console.example.test', 'null', 'file:///index.html']) {
    assert.equal(anonymousDemoOrigin(true, input), null, input);
  }
  let sent = false;
  const client = new AnonymousDemoClient('http://localhost:5173', async () => {
    sent = true;
    return Response.json(issued, { status: 201 });
  });
  await assert.rejects(client.start(signal()), hasCode('unavailable'));
  assert.equal(sent, false);
});

test('uses only the anonymous lifecycle routes, with proof confined to the verified origin and header', async () => {
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }), Response.json(scopeResponse), new Response(null, { status: 204 }),
  );
  assert.equal(requests.length, 0);
  const scope = await client.start(signal());
  const { sessionId, workspaceId, expiresAt } = scopeResponse;
  assert.deepEqual(scope, { sessionId, workspaceId, expiresAt: Date.parse(expiresAt) });
  assert.deepEqual(await client.verify(signal()), scope);
  await client.end(signal());
  await assert.rejects(client.verify(signal()), hasCode('inactive'));

  assert.deepEqual(requests.map(({url, init}) => [url, init?.method, new Headers(init?.headers).get('authorization')]), [
    [origin + path, 'POST', null], [origin + path, 'GET', proof], [origin + path + '/revoke', 'POST', proof],
  ]);
  for (const { init } of requests) {
    assert.equal(init?.body, undefined);
    assert.equal(init?.mode, 'same-origin');
    assert.equal(init?.credentials, 'omit');
    assert.equal(init?.cache, 'no-store');
    assert.equal(init?.redirect, 'error');
    assert.equal(init?.referrerPolicy, 'no-referrer');
    assert.ok(init?.signal);
  }
});

test('rejects malformed or expired starts and surfaces limited and unavailable separately', async () => {
  const cases: [Response, AnonymousDemoError['code']][] = [
    [new Response(secret, { status: 201 }), 'invalid'],
    [Response.json({ ...issued, sessionId: '00000000-0000-0000-0000-000000000000' }, { status: 201 }), 'invalid'],
    [Response.json({ ...issued, workspaceId: null }, { status: 201 }), 'invalid'],
    [Response.json({ ...issued, expiresAt: 'later' }, { status: 201 }), 'invalid'],
    [Response.json({ ...issued, expiresAt: '2026-12-29T12:17:00Z' }, { status: 201 }), 'invalid'],
    [Response.json({ ...issued, expiresAt: new Date(now).toISOString() }, { status: 201 }), 'inactive'],
    [Response.json({ ...issued, secret: 'g'.repeat(64) }, { status: 201 }), 'invalid'],
    [Response.json(issued, { status: 200 }), 'unavailable'],
    [new Response(secret, { status: 429 }), 'limited'],
    [new Response(secret, { status: 503 }), 'unavailable'],
  ];
  for (const [response, code] of cases) {
    const { client, requests } = mockClient(response);
    await assert.rejects(client.start(signal()), hasCode(code));
    await assert.rejects(client.verify(signal()), hasCode('inactive'));
    assert.equal(requests.length, 1);
  }
});

test('rejects and cancels oversized streamed session responses before accepting proof', async () => {
  const encoder = new TextEncoder();
  let cancelled = false;
  const oversized = new ReadableStream<Uint8Array>({
    start(controller) {
      controller.enqueue(encoder.encode(JSON.stringify(issued)));
      controller.enqueue(encoder.encode(' '.repeat(8192)));
    },
    cancel() { cancelled = true; },
  });
  const { client } = mockClient(new Response(oversized, { status: 201 }));
  await assert.rejects(client.start(signal()), hasCode('invalid'));
  assert.equal(cancelled, true);
  await assert.rejects(client.verify(signal()), hasCode('inactive'));
});

test('drops proof after the gateway rejects authorization or changes the verified scope', async () => {
  const cases: [Response, AnonymousDemoError['code']][] = [
    [new Response(null, { status: 401 }), 'inactive'],
    [new Response(null, { status: 403 }), 'inactive'],
    [Response.json({ ...scopeResponse, workspaceId: scopeResponse.sessionId }), 'invalid'],
    [Response.json({ ...scopeResponse, expiresAt: '2026-12-29T12:16:00Z' }), 'invalid'],
    [Response.json(issued), 'invalid'],
  ];
  for (const [response, code] of cases) {
    const { client, requests } = mockClient(Response.json(issued, { status: 201 }), response);
    await client.start(signal());
    await assert.rejects(client.verify(signal()), hasCode(code));
    await assert.rejects(client.verify(signal()), hasCode('inactive'));
    assert.equal(requests.length, 2);
  }
});

test('keeps an active proof after rate limited verification and discards it on unconfirmed end', async () => {
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }), new Response(null, { status: 429 }),
    Response.json(scopeResponse), new Response(null, { status: 503 }),
  );
  await client.start(signal());
  await assert.rejects(client.verify(signal()), hasCode('limited'));
  await client.verify(signal());
  await assert.rejects(client.end(signal()), hasCode('unavailable'));
  await assert.rejects(client.verify(signal()), hasCode('inactive'));
  assert.equal(requests.length, 4);
});

test('discards expired proof before issuing a request', async () => {
  let current = now;
  let requestCount = 0;
  const client = new AnonymousDemoClient(origin, async () => {
    requestCount += 1;
    return Response.json(issued, { status: 201 });
  }, () => current);
  await client.start(signal());
  current = Date.parse(scopeResponse.expiresAt);
  await assert.rejects(client.verify(signal()), hasCode('inactive'));
  await assert.rejects(client.end(signal()), hasCode('inactive'));
  assert.equal(requestCount, 1);
});

test('cancellation and page-state reset prevent late issuance from restoring a proof', async () => {
  for (const cancel of ['abort', 'forget']) {
    const controller = new AbortController();
    const client = new AnonymousDemoClient(origin, async () => {
      if (cancel === 'abort') controller.abort();
      else client.forget();
      return Response.json(issued, { status: 201 });
    }, () => now);
    await assert.rejects(client.start(controller.signal), hasCode('cancelled'));
    await assert.rejects(client.verify(signal()), hasCode('inactive'));
  }
});

const scenarioPath = '/api/demo/anonymous/scenarios/';
const runsPath = '/api/demo/anonymous/runs/';
const runId = 'e5aa0871-56a5-4d01-96f2-e5216e732eea';
const policyObservation = {
  step: 'foreign-row',
  policyVersion: 'f3fe10e7-786a-45b6-9ef5-b850c7aed156',
  credentialAllowed: true,
  grantAllowed: true,
  allowed: false,
  reason: 1,
  visibleFields: [],
  maskedFields: [],
};
const checks = [{ name: 'foreign-row-denied', passed: true }];
const policyResult = { runId, scenario: 2, observations: [policyObservation], checks, passed: true };
const orderResult = {
  runId, scenario: 'duplicate-order', evidence: 'synthetic-fixture',
  observations: ['attempt-1', 'attempt-2', 'attempt-3'].map(step => ({
    step,
    state: 'Paid',
    consumedUnits: 1,
    stockAfter: 9,
    duplicateIgnored: true,
    faultApplied: false,
    skippedAfterTerminal: false,
  })),
  checks: [{ name: 'inventory-consumed-once', passed: true }],
  passed: true,
};
const rootSpan = {
  name: 'registered-scenario', spanId: '0123456789abcdef', parentSpanId: null,
  eventId: 'bc9af265-0db0-4957-8c78-85a0ebcd79ae', causationId: null, elapsedMicroseconds: 120,
};
const policySpan = {
  name: 'policy-fixture', spanId: 'fedcba9876543210', parentSpanId: rootSpan.spanId,
  eventId: '43c5cda2-aae8-4828-98f5-2e9e3143e7b7', causationId: rootSpan.eventId, elapsedMicroseconds: 82,
};
const executionTrace = {
  evidence: 'observed-in-process', traceId: '0123456789abcdef0123456789abcdef',
  correlationId: 'b739094d-5303-4fb9-a83b-d8cbf71680df', spans: [rootSpan, policySpan],
};

test('runs the six registered scenario routes with header-only proof and returns bounded display data', async () => {
  const cases = [
    ['agent-over-permission', { ...policyResult, scenario: 0 }, 'policy'],
    ['sensitive-field-exposure', { ...policyResult, scenario: 1 }, 'policy'],
    ['duplicate-order', orderResult, 'order'],
    ['payment-outage', { ...orderResult, scenario: 'payment-outage' }, 'order'],
    ['cross-tenant-attempt', policyResult, 'policy'],
    ['policy-regression', { ...policyResult, scenario: 3 }, 'policy'],
  ] as const;
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }),
    ...cases.map(([, payload]) => Response.json({ ...payload, secret })),
  );
  await client.start(signal());
  for (const [slug, payload, kind] of cases) {
    const result = await client.runScenario(slug, signal());
    assert.deepEqual(result, {
      runId, scenario: slug, kind, observations: payload.observations, checks: payload.checks, passed: true,
    });
    assert.equal(JSON.stringify(result).includes(secret), false);
  }
  assert.deepEqual(requests.slice(1).map(({ url }) => url), cases.map(([slug]) => origin + scenarioPath + slug));
  for (const { init } of requests.slice(1)) {
    assert.equal(init?.method, 'POST');
    assert.deepEqual([...new Headers(init?.headers)], [['authorization', proof]]);
    assert.equal(init?.body, undefined);
    assert.equal(init?.credentials, 'omit');
    assert.equal(init?.mode, 'same-origin');
    assert.equal(init?.redirect, 'error');
    assert.equal(init?.cache, 'no-store');
    assert.equal(init?.referrerPolicy, 'no-referrer');
  }
});

test('verifies a displayed policy or order result through the same-origin, header-only saved run GET', async () => {
  const cases = [
    ['cross-tenant-attempt', policyResult],
    ['duplicate-order', orderResult],
  ] as const;
  for (const [slug, payload] of cases) {
    const { client, requests } = mockClient(
      Response.json(issued, { status: 201 }),
      Response.json(payload),
      Response.json({ secret, ...Object.fromEntries(Object.entries(payload).reverse()) }),
    );
    await client.start(signal());
    const displayed = await client.runScenario(slug, signal());
    assert.equal(await client.verifySavedRun(displayed, signal()), undefined);
    assert.equal(requests.length, 3);
    const { url, init } = requests[2];
    assert.equal(url, origin + runsPath + runId);
    assert.equal(init?.method, 'GET');
    assert.deepEqual([...new Headers(init?.headers)], [['authorization', proof]]);
    assert.equal(init?.body, undefined);
    assert.equal(init?.mode, 'same-origin');
    assert.equal(init?.credentials, 'omit');
    assert.equal(init?.cache, 'no-store');
    assert.equal(init?.redirect, 'error');
    assert.equal(init?.referrerPolicy, 'no-referrer');
    assert.ok(init?.signal);
  }
});

test('re-fetches an authorized saved run and exports only normalized result data', async () => {
  const traced = { ...policyResult, executionTrace };
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }), Response.json(traced), Response.json(traced),
    Response.json({
      ...traced, ...issued, proof,
      observations: [{ ...policyObservation, workspaceId: scopeResponse.workspaceId }],
      checks: [{ ...checks[0], proof }],
      executionTrace: { ...executionTrace, proof, spans: [{ ...rootSpan, secret }, policySpan] },
    }),
  );
  await client.start(signal());
  const displayed = await client.runScenario('cross-tenant-attempt', signal());
  await client.verifySavedRun(displayed, signal());
  const { filename, json } = await client.exportVerifiedRun(displayed, signal());
  assert.equal(requests.length, 4);
  assert.equal(requests[3].url, origin + runsPath + runId);
  const init = requests[3].init;
  assert.equal(init?.method, 'GET');
  assert.deepEqual([...new Headers(init?.headers)], [['authorization', proof]]);
  assert.equal(init?.body, undefined);
  assert.equal(init?.mode, 'same-origin');
  assert.equal(init?.credentials, 'omit');
  assert.equal(init?.cache, 'no-store');
  assert.equal(init?.redirect, 'error');
  assert.equal(init?.referrerPolicy, 'no-referrer');
  assert.ok(init?.signal);

  assert.equal(filename, `chronicle-gate-run-${runId}.json`);
  assert.ok(Buffer.byteLength(json) <= 9216);
  assert.deepEqual(JSON.parse(json), { format: 'chronicle-gate-anonymous-run/v1', result: displayed });
  for (const value of [secret, proof, scopeResponse.sessionId, scopeResponse.workspaceId]) {
    assert.equal(json.includes(value), false);
  }
});

test('blocks export when the saved result diverges or the gateway denies the session', async () => {
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }), Response.json(orderResult),
    Response.json({ ...orderResult, checks: [{ name: 'changed-check', passed: true }] }),
    new Response(secret, { status: 403 }),
  );
  await client.start(signal());
  const displayed = await client.runScenario('duplicate-order', signal());
  await assert.rejects(client.exportVerifiedRun(displayed, signal()), hasCode('run-mismatch'));
  await assert.rejects(client.exportVerifiedRun(displayed, signal()), hasCode('inactive'));
  await assert.rejects(client.exportVerifiedRun(displayed, signal()), hasCode('inactive'));
  assert.equal(requests.length, 4);
});

test('blocks export if allowed fields contain session/workspace IDs or credential markers', async () => {
  const spoofed = [
    { ...policyResult, runId: scopeResponse.sessionId },
    { ...policyResult, observations: [{ ...policyObservation, policyVersion: scopeResponse.workspaceId.toUpperCase() }] },
    { ...policyResult, observations: [{ ...policyObservation, step: 'chroniclegateanonymous' }] },
  ];
  for (const payload of spoofed) {
    const { client } = mockClient(Response.json(issued, { status: 201 }), Response.json(payload), Response.json(payload));
    await client.start(signal());
    const displayed = await client.runScenario('cross-tenant-attempt', signal());
    await assert.rejects(client.exportVerifiedRun(displayed, signal()), hasCode('invalid-scenario'));
  }
});

test('discards a verified export when its request is aborted, forgotten or expired before completion', async () => {
  for (const [interrupt, code] of [['abort', 'cancelled'], ['forget', 'cancelled'], ['expire', 'inactive']] as const) {
    const controller = new AbortController();
    let current = now;
    const client = new AnonymousDemoClient(origin, async input => {
      if (String(input) === origin + path) return Response.json(issued, { status: 201 });
      if (String(input) === origin + runsPath + runId) {
        if (interrupt === 'abort') controller.abort();
        else if (interrupt === 'forget') client.forget();
        else current = Date.parse(scopeResponse.expiresAt);
      }
      return Response.json(orderResult);
    }, () => current);
    await client.start(signal());
    const displayed = await client.runScenario('duplicate-order', signal());
    await assert.rejects(client.exportVerifiedRun(displayed, controller.signal), hasCode(code));
  }
});

test('rejects invalid run routes and a saved result with a different ID, scenario, check or observation', async () => {
  const cases: [Response, AnonymousDemoError['code']][] = [
    [Response.json({ ...policyResult, runId: scopeResponse.sessionId }), 'run-mismatch'],
    [Response.json({ ...policyResult, scenario: 0 }), 'invalid-scenario'],
    [Response.json({ ...policyResult, checks: [{ name: 'other-check', passed: true }] }), 'run-mismatch'],
    [Response.json({ ...policyResult, checks: [{ ...checks[0], passed: false }], passed: false }), 'run-mismatch'],
    [Response.json({ ...policyResult, observations: [{ ...policyObservation, allowed: true }] }), 'run-mismatch'],
    [new Response(JSON.stringify(policyResult) + ' '.repeat(8192)), 'invalid-scenario'],
  ];
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }), Response.json(policyResult), ...cases.map(([response]) => response),
  );
  await client.start(signal());
  const displayed = await client.runScenario('cross-tenant-attempt', signal());
  await assert.rejects(
    client.verifySavedRun({ ...displayed, runId: '../session/revoke' }, signal()), hasCode('invalid-scenario'),
  );
  assert.equal(requests.length, 2);
  for (const [, code] of cases) {
    await assert.rejects(client.verifySavedRun(displayed, signal()), hasCode(code));
  }
});

test('parses and verifies bounded trace evidence for policy and order fixtures without retaining extra data', async () => {
  const cases = [
    ['cross-tenant-attempt', policyResult, policySpan],
    ['duplicate-order', orderResult, { ...policySpan, name: 'order-fixture', elapsedMicroseconds: 0 }],
  ] as const;
  for (const [slug, payload, fixture] of cases) {
    const trace = { ...executionTrace, spans: [rootSpan, fixture] };
    const { client } = mockClient(
      Response.json(issued, { status: 201 }),
      Response.json({ ...payload, executionTrace: { ...trace, spans: [{ ...rootSpan, secret }, fixture], secret } }),
      Response.json({ ...payload, executionTrace: {
        ...Object.fromEntries(Object.entries(trace).reverse()),
        spans: trace.spans.map(span => Object.fromEntries(Object.entries(span).reverse())),
      } }),
    );
    await client.start(signal());
    const displayed = await client.runScenario(slug, signal());
    assert.deepEqual(displayed.executionTrace, trace);
    assert.equal(JSON.stringify(displayed).includes(secret), false);
    await client.verifySavedRun(displayed, signal());
  }
});

test('rejects malformed present traces and invalid fixture relationships', async () => {
  const invalidTraces = [
    null,
    { ...executionTrace, evidence: 'distributed' },
    { ...executionTrace, traceId: '0'.repeat(32) },
    { ...executionTrace, traceId: executionTrace.traceId.toUpperCase() },
    { ...executionTrace, correlationId: 'invalid' },
    { ...executionTrace, spans: [rootSpan] },
    { ...executionTrace, spans: [policySpan, rootSpan] },
    ...[
      { ...rootSpan, spanId: '0123456789abcde\n' },
      { ...rootSpan, parentSpanId: policySpan.spanId },
      { ...rootSpan, causationId: policySpan.eventId },
      { ...rootSpan, elapsedMicroseconds: -1 },
    ].map(root => ({ ...executionTrace, spans: [root, policySpan] })),
    ...[
      { ...policySpan, name: 'order-fixture' },
      { ...policySpan, spanId: '0'.repeat(16) },
      { ...policySpan, spanId: rootSpan.spanId },
      { ...policySpan, parentSpanId: policySpan.spanId },
      { ...policySpan, eventId: rootSpan.eventId.toUpperCase() },
      { ...policySpan, causationId: policySpan.eventId },
      { ...policySpan, elapsedMicroseconds: 1.5 },
      { ...policySpan, elapsedMicroseconds: Number.MAX_SAFE_INTEGER + 1 },
      { ...policySpan, elapsedMicroseconds: rootSpan.elapsedMicroseconds + 1 },
    ].map(fixture => ({ ...executionTrace, spans: [rootSpan, fixture] })),
  ];
  const { client } = mockClient(
    Response.json(issued, { status: 201 }),
    ...invalidTraces.map(trace => Response.json({ ...policyResult, executionTrace: trace })),
  );
  await client.start(signal());
  for (const trace of invalidTraces) {
    await assert.rejects(client.runScenario('cross-tenant-attempt', signal()), hasCode('invalid-scenario'), JSON.stringify(trace));
  }
});

test('verifies legacy runs without trace evidence and rejects added, missing, changed, or malformed saved traces', async () => {
  const tracedResult = { ...policyResult, executionTrace };
  const { client } = mockClient(
    Response.json(issued, { status: 201 }),
    Response.json(policyResult), Response.json(policyResult), Response.json(tracedResult),
    Response.json(tracedResult), Response.json(policyResult),
    Response.json({ ...policyResult, executionTrace: { ...executionTrace, spans: [rootSpan, {
      ...policySpan, elapsedMicroseconds: policySpan.elapsedMicroseconds - 1,
    }] } }),
    Response.json({ ...policyResult, executionTrace: null }),
  );
  await client.start(signal());
  const legacy = await client.runScenario('cross-tenant-attempt', signal());
  assert.equal(Object.hasOwn(legacy, 'executionTrace'), false);
  await client.verifySavedRun(legacy, signal());
  await assert.rejects(client.verifySavedRun(legacy, signal()), hasCode('run-mismatch'));

  const traced = await client.runScenario('cross-tenant-attempt', signal());
  await assert.rejects(client.verifySavedRun(traced, signal()), hasCode('run-mismatch'));
  await assert.rejects(client.verifySavedRun(traced, signal()), hasCode('run-mismatch'));
  await assert.rejects(client.verifySavedRun(traced, signal()), hasCode('invalid-scenario'));
});

test('handles saved run HTTP failures privately and clears proof when the gateway denies authorization', async () => {
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }), Response.json(orderResult),
    ...[404, 429, 503, 403].map(status => new Response(secret, { status })),
  );
  await client.start(signal());
  const displayed = await client.runScenario('duplicate-order', signal());
  const codes = ['run-not-found', 'limited', 'unavailable', 'inactive'] as const;
  for (const code of codes) {
    await assert.rejects(client.verifySavedRun(displayed, signal()), hasCode(code));
  }
  await assert.rejects(client.verifySavedRun(displayed, signal()), hasCode('inactive'));
  assert.equal(requests.length, 6);
});

test('discards saved run responses when cancelled or when the session is forgotten', async () => {
  for (const cancel of ['abort', 'forget']) {
    const controller = new AbortController();
    const client = new AnonymousDemoClient(origin, async input => {
      if (String(input) === origin + path) return Response.json(issued, { status: 201 });
      if (String(input) === origin + runsPath + runId) {
        if (cancel === 'abort') controller.abort();
        else client.forget();
      }
      return Response.json(orderResult);
    }, () => now);
    await client.start(signal());
    const displayed = await client.runScenario('duplicate-order', signal());
    await assert.rejects(client.verifySavedRun(displayed, controller.signal), hasCode('cancelled'));
  }
});

test('does not send non-registered routes or scenarios without an active session', async () => {
  const { client, requests } = mockClient(Response.json(issued, { status: 201 }));
  await assert.rejects(client.runScenario('duplicate-order', signal()), hasCode('inactive'));
  await client.start(signal());
  await assert.rejects(
    client.runScenario('../session/revoke' as Parameters<typeof client.runScenario>[0], signal()),
    hasCode('invalid-scenario'),
  );
  assert.equal(requests.length, 1);
});

test('rejects malformed or oversized scenario data while preserving proof for revocation', async () => {
  const cases = [
    Response.json({ ...policyResult, scenario: 0 }),
    Response.json({ ...policyResult, observations: [{ ...policyObservation, reason: 6 }] }),
    Response.json({ ...policyResult, observations: [{ ...policyObservation, visibleFields: [secret] }] }),
    Response.json({ ...policyResult, checks: [{ name: secret, passed: true }] }),
    Response.json({ ...policyResult, checks: Array(11).fill(checks[0]) }),
    Response.json({ ...policyResult, passed: false }),
    new Response(JSON.stringify(policyResult) + ' '.repeat(8192)),
  ];
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }), ...cases, new Response(null, { status: 204 }),
  );
  await client.start(signal());
  for (const _ of cases) {
    await assert.rejects(client.runScenario('cross-tenant-attempt', signal()), hasCode('invalid-scenario'));
  }
  await client.end(signal());
  assert.equal(requests.at(-1)?.url, origin + path + '/revoke');
  assert.equal(new Headers(requests.at(-1)?.init?.headers).get('authorization'), proof);
});

test('requires explicit fixture evidence and bounded order observations, and accepts a failed check', async () => {
  const cases = [
    { ...orderResult, evidence: 'observed' },
    { ...orderResult, observations: [] },
    { ...orderResult, observations: Array(3).fill({ ...orderResult.observations[0], stockAfter: -1 }) },
  ];
  const failed = { ...orderResult, checks: [{ name: 'stock-conserved', passed: false }], passed: false };
  const { client } = mockClient(
    Response.json(issued, { status: 201 }), ...cases.map(item => Response.json(item)), Response.json(failed),
  );
  await client.start(signal());
  for (const _ of cases) {
    await assert.rejects(client.runScenario('duplicate-order', signal()), hasCode('invalid-scenario'));
  }
  const result = await client.runScenario('duplicate-order', signal());
  assert.equal(result.passed, false);
  assert.deepEqual(result.checks, failed.checks);
});

test('scenario 403 and 429 preserve proof, and 401 and expiry clear it', async () => {
  const { client, requests } = mockClient(
    Response.json(issued, { status: 201 }), new Response(secret, { status: 403 }),
    new Response(secret, { status: 429 }), new Response(null, { status: 204 }),
    Response.json(issued, { status: 201 }), new Response(secret, { status: 401 }),
  );
  await client.start(signal());
  await assert.rejects(client.runScenario('duplicate-order', signal()), hasCode('scenario-denied'));
  await assert.rejects(client.runScenario('duplicate-order', signal()), hasCode('limited'));
  await client.end(signal());
  assert.equal(new Headers(requests[3]?.init?.headers).get('authorization'), proof);
  await client.start(signal());
  await assert.rejects(client.runScenario('duplicate-order', signal()), hasCode('inactive'));
  await assert.rejects(client.end(signal()), hasCode('inactive'));
  assert.equal(requests.length, 6);

  let current = now;
  let sent = 0;
  const expired = new AnonymousDemoClient(origin, async () => {
    sent++;
    return Response.json(issued, { status: 201 });
  }, () => current);
  await expired.start(signal());
  current = Date.parse(scopeResponse.expiresAt);
  await assert.rejects(expired.runScenario('duplicate-order', signal()), hasCode('inactive'));
  assert.equal(sent, 1);
});

test('discards late scenario responses when the request is cancelled or the page forgets the session', async () => {
  for (const cancel of ['abort', 'forget']) {
    const controller = new AbortController();
    const client = new AnonymousDemoClient(origin, async input => {
      if (String(input) === origin + path) return Response.json(issued, { status: 201 });
      if (cancel === 'abort') controller.abort();
      else client.forget();
      return Response.json(orderResult);
    }, () => now);
    await client.start(signal());
    await assert.rejects(client.runScenario('duplicate-order', controller.signal), hasCode('cancelled'));
  }
});

test('default transport invokes browser-style fetch with the global receiver', async () => {
  const original = globalThis.fetch;
  let sent = false;
  try {
    globalThis.fetch = async function (this: typeof globalThis, input, init) {
      assert.equal(this, globalThis);
      assert.equal(String(input), origin + path);
      assert.equal(init?.method, 'POST');
      sent = true;
      return Response.json(issued, { status: 201 });
    };
    const client = new AnonymousDemoClient(origin, undefined, () => now);
    assert.equal((await client.start(signal())).sessionId, scopeResponse.sessionId);
    assert.equal(sent, true);
  } finally {
    globalThis.fetch = original;
  }
});


test('exports fixed numeric policy and order metrics from a fresh authorized saved run', async () => {
  const cases = [
    ['cross-tenant-attempt', { ...policyResult, executionTrace }, [
      'checks_total,1', 'checks_passed,1', 'checks_failed,0', 'observations_total,1',
      'decisions_allowed,0', 'decisions_denied,1',
      'recorded_root_elapsed_microseconds,120', 'recorded_fixture_elapsed_microseconds,82',
    ]],
    ['duplicate-order', { ...orderResult, checks: [{ ...orderResult.checks[0], passed: false }], passed: false }, [
      'checks_total,1', 'checks_passed,0', 'checks_failed,1', 'observations_total,3',
      'duplicate_ignored_steps,3', 'fault_applied_steps,0', 'terminal_skipped_steps,0',
    ]],
  ] as const;
  for (const [slug, payload, rows] of cases) {
    const { client, requests } = mockClient(Response.json(issued, { status: 201 }),
      Response.json(payload), Response.json({ ...payload, ...issued, proof, ignored: '=SUM(1,2)' }));
    await client.start(signal());
    const displayed = await client.runScenario(slug, signal());
    const { filename, csv } = await client.exportVerifiedMetrics(displayed, signal());
    assert.equal(filename, 'chronicle-gate-metrics.csv');
    assert.equal(csv, ['metric,value', ...rows].join('\r\n') + '\r\n');
    assert.ok(Buffer.byteLength(csv) <= 1024);
    for (const value of [secret, proof, runId, scopeResponse.sessionId, scopeResponse.workspaceId, '=SUM']) {
      assert.equal(csv.includes(value), false);
    }
    assert.equal(requests.length, 3);
    assert.equal(requests[2].url, origin + runsPath + runId);
    assert.equal(requests[2].init?.method, 'GET');
    assert.deepEqual([...new Headers(requests[2].init?.headers)], [['authorization', proof]]);
    assert.equal(requests[2].init?.cache, 'no-store');
  }
});

test('metrics export fails closed on changed, unauthorized or privacy-invalid saved results', async () => {
  const { client, requests } = mockClient(Response.json(issued, { status: 201 }), Response.json(policyResult),
    Response.json({ ...policyResult, checks: [{ name: 'changed-check', passed: true }] }),
    new Response(null, { status: 403 }));
  await client.start(signal());
  const displayed = await client.runScenario('cross-tenant-attempt', signal());
  await assert.rejects(client.exportVerifiedMetrics(displayed, signal()), hasCode('run-mismatch'));
  await assert.rejects(client.exportVerifiedMetrics(displayed, signal()), hasCode('inactive'));
  await assert.rejects(client.exportVerifiedMetrics(displayed, signal()), hasCode('inactive'));
  assert.equal(requests.length, 4);
  const spoofed = { ...policyResult, observations: [{ ...policyObservation, policyVersion: scopeResponse.workspaceId }] };
  const other = mockClient(Response.json(issued, { status: 201 }), Response.json(spoofed), Response.json(spoofed));
  await other.client.start(signal());
  const spoofedDisplay = await other.client.runScenario('cross-tenant-attempt', signal());
  await assert.rejects(other.client.exportVerifiedMetrics(spoofedDisplay, signal()), hasCode('invalid-scenario'));
});

test('discards metrics export when aborted, forgotten or expired during verification', async () => {
  for (const [interrupt, code] of [['abort', 'cancelled'], ['forget', 'cancelled'], ['expire', 'inactive']] as const) {
    const controller = new AbortController();
    let current = now;
    const client = new AnonymousDemoClient(origin, async input => {
      if (String(input) === origin + path) return Response.json(issued, { status: 201 });
      if (String(input) === origin + runsPath + runId) {
        if (interrupt === 'abort') controller.abort();
        else if (interrupt === 'forget') client.forget();
        else current = Date.parse(scopeResponse.expiresAt);
      }
      return Response.json(orderResult);
    }, () => current);
    await client.start(signal());
    const displayed = await client.runScenario('duplicate-order', signal());
    await assert.rejects(client.exportVerifiedMetrics(displayed, controller.signal), hasCode(code));
  }
});
