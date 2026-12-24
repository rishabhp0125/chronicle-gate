import assert from 'node:assert/strict';
import { test } from 'node:test';
import { fetchGatewayHealth, getHealthUrl, parseGatewayHealth } from '../src/gateway.ts';

const valid = { service: 'chronicle-gate', status: 'ok', profile: 'local' };

test('validates both observed gateway profile responses', () => {
  assert.deepEqual(parseGatewayHealth(valid), valid);
  assert.deepEqual(parseGatewayHealth({ ...valid, profile: 'consolidated' }), { ...valid, profile: 'consolidated' });
});

test('fails closed on malformed, unexpected, or additional response fields', () => {
  for (const data of [null, [], {}, { ...valid, service: 'wrong' }, { ...valid, status: 'down' }, { ...valid, profile: 'other' }, { ...valid, secret: 'not accepted' }]) {
    assert.throws(() => parseGatewayHealth(data), /Unexpected gateway response/);
  }
});

test('selects only the liveness endpoint and rejects URL credentials or arbitrary paths', () => {
  assert.equal(getHealthUrl(), '/health/live');
  assert.equal(getHealthUrl('https://example.invalid/'), 'https://example.invalid/health/live');
  for (const url of ['javascript:alert(1)', 'https://user:secret@example.invalid', 'https://example.invalid/api', 'https://example.invalid/?x=y', 'https://example.invalid/#x', '/api']) {
    assert.throws(() => getHealthUrl(url), /gateway origin is invalid/);
  }
});

test('fetches without credentials and validates the real response contract', async () => {
  const controller = new AbortController();
  const request: typeof fetch = async (input, init) => {
    assert.equal(input, '/health/live');
    assert.equal(init?.credentials, 'omit');
    assert.equal(init?.signal, controller.signal);
    assert.equal(init?.redirect, 'error');
    return Response.json(valid);
  };
  assert.deepEqual(await fetchGatewayHealth('', controller.signal, request), valid);
});

test('rejects non-success, invalid JSON, network failures and cancellation', async () => {
  const controller = new AbortController();
  await assert.rejects(fetchGatewayHealth('', controller.signal, async () => new Response('', { status: 503 })), /unsuccessful/);
  await assert.rejects(fetchGatewayHealth('', controller.signal, async () => new Response('not json')), /invalid JSON/);
  await assert.rejects(fetchGatewayHealth('', controller.signal, async () => { throw new Error('private network detail'); }), /could not be reached/);
  controller.abort();
  await assert.rejects(fetchGatewayHealth('', controller.signal, async () => { throw new Error('abort'); }), /timed out or was cancelled/);
});
