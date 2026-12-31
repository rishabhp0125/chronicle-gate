import http from 'k6/http';
import { check } from 'k6';
import { Counter, Trend } from 'k6/metrics';

// A disposable CI fixture only, never a public endpoint or production load test.
const origin = 'https://127.0.0.1:5443';
const sessionPath = '/api/demo/anonymous/session';
const runsPath = '/api/demo/anonymous/runs/';
const scenariosPath = '/api/demo/anonymous/scenarios/';
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const secretPattern = /^[0-9a-f]{64}$/i;
const maxBody = 8192;
const fixtures = [
  { slug: 'agent-over-permission', scenario: 0, metric: 'policy_fixture', span: 'policy-fixture', checks: [
    'excessive-tool-access-observed', 'scope-denies-before-policy', 'grant-denies-before-policy', 'legitimate-tool-remains',
  ] },
  { slug: 'duplicate-order', scenario: 'duplicate-order', metric: 'order_fixture', span: 'order-fixture', checks: [
    'attempt-1-matches-expected', 'attempt-2-matches-expected', 'attempt-3-matches-expected',
    'fixture-baseline-recovers-on-third-attempt', 'stock-conserved', 'no-extra-attempts',
    'duplicate-deliveries-ignored', 'inventory-consumed-once', 'baseline-state-preserved',
  ] },
];

const observed = {
  policy_fixture: { count: new Counter('cg_policy_samples'), time: new Trend('cg_policy_latency', true) },
  order_fixture: { count: new Counter('cg_order_samples'), time: new Trend('cg_order_latency', true) },
  saved_run: { count: new Counter('cg_saved_samples'), time: new Trend('cg_saved_latency', true) },
};

export const options = {
  scenarios: { hosted: { executor: 'per-vu-iterations', vus: 2, iterations: 1, maxDuration: '75s', gracefulStop: '0s' } },
  insecureSkipTLSVerify: false,
  maxRedirects: 0,
  throw: true,
  discardResponseBodies: false,
  // In particular, omit URL and free-form error tags; a saved-run path contains an ID.
  systemTags: ['status', 'method', 'name', 'check', 'scenario', 'expected_response'],
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(95)', 'count'],
  thresholds: {
    checks: ['rate==1'],
    iterations: ['count==2'],
    http_reqs: ['count==12'],
    http_req_failed: ['rate==0'],
    // Transport timeout guards, not claimed production latency targets. Submetrics
    // expose actual per-fixture request latency (one sample per fixture each round).
    cg_policy_samples: ['count==1'], cg_order_samples: ['count==1'], cg_saved_samples: ['count==2'],
    cg_policy_latency: ['p(95)<10000'], cg_order_latency: ['p(95)<10000'], cg_saved_latency: ['p(95)<10000'],
  },
};

function assertCheck(ok, name) {
  if (!check(Boolean(ok), { [name]: value => value })) throw new Error('benchmark assertion failed');
}

function validId(value) {
  return typeof value === 'string' && uuid.test(value) && value !== '00000000-0000-0000-0000-000000000000';
}

function request(method, path, name, status, proof) {
  // All path components are static or a validated UUID from this disposable service.
  const params = {
    tags: { name }, timeout: '10s', redirects: 0,
    responseCallback: http.expectedStatuses(status),
    headers: proof ? { Authorization: proof } : {},
  };
  const response = http.request(method, origin + path, null, params);
  assertCheck(response.status === status, name + ' status');
  assertCheck(/\bno-store\b/i.test(response.headers['Cache-Control'] || ''), name + ' no-store');
  if (observed[name]) {
    observed[name].count.add(1);
    observed[name].time.add(response.timings.duration);
  }
  return response;
}

function readPayload(response) {
  assertCheck(typeof response.body === 'string' && response.body.length <= maxBody, 'bounded response');
  const value = JSON.parse(response.body);
  assertCheck(value !== null && typeof value === 'object' && !Array.isArray(value), 'response object');
  return value;
}

function expiryIsBounded(value) {
  if (typeof value !== 'string') return false;
  const expiry = Date.parse(value.replace(/(\.\d{3})\d+/, '$1'));
  const remaining = expiry - Date.now();
  return remaining > 0 && remaining <= 16 * 60 * 1000;
}

function fixturePassed(value, expected) {
  const trace = value.executionTrace;
  const spans = trace && trace.spans;
  return validId(value.runId) && value.scenario === expected.scenario && value.passed === true &&
    Array.isArray(value.checks) && value.checks.length === expected.checks.length &&
    expected.checks.every(name => value.checks.some(item => item.name === name && item.passed === true)) &&
    trace.evidence === 'observed-in-process' && Array.isArray(spans) && spans.length === 2 &&
    spans[0].name === 'registered-scenario' && spans[1].name === expected.span &&
    spans[1].parentSpanId === spans[0].spanId && spans[1].causationId === spans[0].eventId;
}

// Stored JSON may have different key order. Compare normalized values in memory only.
function canonical(value) {
  if (Array.isArray(value)) return '[' + value.map(canonical).join(',') + ']';
  if (value !== null && typeof value === 'object') {
    return '{' + Object.keys(value).sort().map(key => JSON.stringify(key) + ':' + canonical(value[key])).join(',') + '}';
  }
  return JSON.stringify(value);
}

function noPrivateValues(response, scope) {
  return !response.body.includes(scope.sessionId) && !response.body.includes(scope.workspaceId) &&
    !/ChronicleGateAnonymous|[0-9a-f]{64}/i.test(response.body);
}

export default function () {
  // Prevent an accidental override from targeting additional sessions or another host.
  if (__ENV.CG_E2E_ORIGIN !== origin || (__VU !== 1 && __VU !== 2) || __ITER !== 0) {
    check(false, { 'disposable origin and fixed iteration': v => v });
    return;
  }
  const expected = fixtures[__VU - 1];
  let proof;
  let passed = false;
  try {
    const scope = readPayload(request('POST', sessionPath, 'session_create', 201));
    assertCheck(validId(scope.sessionId) && typeof scope.secret === 'string' && secretPattern.test(scope.secret), 'issued proof shape');
    proof = 'ChronicleGateAnonymous ' + scope.sessionId + '.' + scope.secret;
    assertCheck(validId(scope.workspaceId) && expiryIsBounded(scope.expiresAt), 'issued isolated scope');
    const verified = readPayload(request('GET', sessionPath, 'session_verify', 200, proof));
    assertCheck(verified.sessionId === scope.sessionId && verified.workspaceId === scope.workspaceId &&
      verified.expiresAt === scope.expiresAt && !Object.prototype.hasOwnProperty.call(verified, 'secret'), 'verified scope');
    const scenarioResponse = request('POST', scenariosPath + expected.slug, expected.metric, 200, proof);
    const result = readPayload(scenarioResponse);
    assertCheck(fixturePassed(result, expected), expected.metric + ' expected checks and trace');
    assertCheck(noPrivateValues(scenarioResponse, scope), 'scenario sanitized');
    const savedResponse = request('GET', runsPath + result.runId, 'saved_run', 200, proof);
    const saved = readPayload(savedResponse);
    assertCheck(canonical(result) === canonical(saved), 'saved scenario matches');
    assertCheck(noPrivateValues(savedResponse, scope), 'saved scenario sanitized');
    passed = true;
  } catch (_) {
    // Never propagate errors with URLs, response content, credentials or identifiers.
    passed = false;
  } finally {
    if (proof) {
      try {
        request('POST', sessionPath + '/revoke', 'session_revoke', 204, proof);
        request('GET', sessionPath, 'revoked_denied', 403, proof);
      } catch (_) {
        passed = false;
      }
      proof = undefined;
    }
    check(passed, { 'complete bounded journey': v => v });
  }
}


// k6 v2's official machine-readable end-of-test schema (summary/1.0.0).
// Explicit projection: never emit raw metrics, checks, config or dynamic tags.
export function handleSummary(data) {
  const results = data && data.results;
  const metrics = results && Array.isArray(results.metrics) ? results.metrics : [];
  const checks = results && results.checks && Array.isArray(results.checks.metrics) ? results.checks.metrics : [];
  const values = (items, key) => {
    const item = items.find(x => x.name === key);
    return item && item.values ? item.values : {};
  };
  const number = value => typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : null;
  const latency = key => {
    const valuesForKey = values(metrics, key);
    return { avg_ms: number(valuesForKey.avg), p95_ms: number(valuesForKey['p(95)']), max_ms: number(valuesForKey.max) };
  };
  const requests = number(values(metrics, 'http_reqs').count);
  const duration = number(data && data.config && data.config.duration);
  const summary = {
    duration_s: duration,
    requests,
    requests_per_s: requests !== null && duration > 0 ? number(requests / duration) : null,
    iterations: number(values(metrics, 'iterations').count),
    checks_total: number(values(checks, 'checks_total').count),
    checks_passed: number(values(checks, 'checks_succeeded').matches),
    checks_failed: number(values(checks, 'checks_failed').matches),
    http_errors: number(values(metrics, 'http_req_failed').matches),
    http_error_rate: number(values(metrics, 'http_req_failed').rate),
    http: latency('http_req_duration'),
    policy: { samples: number(values(metrics, 'cg_policy_samples').count), ...latency('cg_policy_latency') },
    order: { samples: number(values(metrics, 'cg_order_samples').count), ...latency('cg_order_latency') },
    saved_run: { samples: number(values(metrics, 'cg_saved_samples').count), ...latency('cg_saved_latency') },
  };
  return { stdout: 'CG_BENCHMARK ' + JSON.stringify(summary) + '\n' };
}
