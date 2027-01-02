const sessionPath = '/api/demo/anonymous/session';
const scenariosPath = '/api/demo/anonymous/scenarios/';
const runsPath = '/api/demo/anonymous/runs/';

export const demoScenarios = [
  { slug: 'agent-over-permission', label: 'Agent over-permission', policy: 0 },
  { slug: 'sensitive-field-exposure', label: 'Sensitive field exposure', policy: 1 },
  { slug: 'duplicate-order', label: 'Duplicate order', policy: null },
  { slug: 'payment-outage', label: 'Payment outage', policy: null },
  { slug: 'cross-tenant-attempt', label: 'Cross-tenant attempt', policy: 2 },
  { slug: 'policy-regression', label: 'Policy regression', policy: 3 },
] as const;

type DemoScenario = typeof demoScenarios[number];
export type DemoScenarioSlug = DemoScenario['slug'];

type PolicyObservation = {
  step: string;
  policyVersion: string | null;
  credentialAllowed: boolean;
  grantAllowed: boolean;
  allowed: boolean;
  reason: number | null;
  visibleFields: string[];
  maskedFields: string[];
};

type OrderObservation = {
  step: string;
  state: 'Pending' | 'Paid' | 'Exhausted';
  consumedUnits: number;
  stockAfter: number;
  duplicateIgnored: boolean;
  faultApplied: boolean;
  skippedAfterTerminal: boolean;
};

type ScenarioChecks = { name: string; passed: boolean }[];

type DemoExecutionSpan = {
  name: 'registered-scenario' | 'policy-fixture' | 'order-fixture';
  spanId: string;
  parentSpanId: string | null;
  eventId: string;
  causationId: string | null;
  elapsedMicroseconds: number;
};

type DemoExecutionTrace = {
  evidence: 'observed-in-process';
  traceId: string;
  correlationId: string;
  spans: [DemoExecutionSpan, DemoExecutionSpan];
};

export type DemoScenarioResult = {
  runId: string;
  scenario: DemoScenarioSlug;
  checks: ScenarioChecks;
  passed: boolean;
  executionTrace?: DemoExecutionTrace;
} & (
  | { kind: 'policy'; observations: PolicyObservation[] }
  | { kind: 'order'; observations: OrderObservation[] }
);
const maxResponseBytes = 8192;
const maxExportBytes = 9216;
const maxExpiryOffset = 16 * 60 * 1000;
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const emptyUuid = '00000000-0000-0000-0000-000000000000';
const timestamp = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|\+00:00)$/;

export type DemoScope = Readonly<{
  sessionId: string;
  workspaceId: string;
  expiresAt: number;
}>;

type DemoSession = { scope: DemoScope; proof: string };

type DemoErrorCode = 'inactive' | 'limited' | 'unavailable' | 'invalid' | 'cancelled' |
  'scenario-denied' | 'invalid-scenario' | 'run-not-found' | 'run-mismatch';

export class AnonymousDemoError extends Error {
  readonly code: DemoErrorCode;

  constructor(code: DemoErrorCode) {
    super({
      inactive: 'The gateway could not authorize this session. Start a new session to continue.',
      limited: 'The gateway is limiting demo requests. Try again later.',
      unavailable: 'The anonymous session gateway is unavailable. Try again later.',
      invalid: 'The gateway returned an invalid session response.',
      cancelled: 'The session request was cancelled.',
      'scenario-denied': 'The gateway denied this scenario request. The session may have reached its action limit.',
      'invalid-scenario': 'The gateway returned an invalid scenario response.',
      'run-not-found': 'The saved run could not be found for this session.',
      'run-mismatch': 'The saved run did not match the displayed result.',
    }[code]);
    this.code = code;
  }
}

export function anonymousDemoOrigin(enabled: boolean, pageOrigin: string): string | null {
  if (!enabled) return null;
  try {
    const url = new URL(pageOrigin);
    return url.protocol === 'https:' && url.origin === pageOrigin ? pageOrigin : null;
  } catch {
    return null;
  }
}

function isId(value: unknown): value is string {
  return typeof value === 'string' && value.length === 36 && uuid.test(value) && value !== emptyUuid;
}

function parseScope(data: Record<string, unknown>, now: number): DemoScope {
  const { sessionId, workspaceId, expiresAt } = data;
  if (!isId(sessionId) || !isId(workspaceId) ||
      typeof expiresAt !== 'string' || !timestamp.test(expiresAt)) {
    throw new AnonymousDemoError('invalid');
  }
  const expiry = Date.parse(expiresAt);
  if (!Number.isFinite(expiry) || expiry - now > maxExpiryOffset) {
    throw new AnonymousDemoError('invalid');
  }
  if (expiry <= now) throw new AnonymousDemoError('inactive');
  return Object.freeze({ sessionId, workspaceId, expiresAt: expiry });
}

async function readPayload(
  response: Response,
  errorCode: 'invalid' | 'invalid-scenario' = 'invalid',
): Promise<Record<string, unknown>> {
  const reader = response.body?.getReader();
  if (!reader) throw new AnonymousDemoError(errorCode);
  try {
    const decoder = new TextDecoder('utf-8', { fatal: true });
    let body = '';
    let bytes = 0;
    for (;;) {
      const chunk = await reader.read();
      if (chunk.done) break;
      bytes += chunk.value.byteLength;
      if (bytes > maxResponseBytes) {
        void reader.cancel().catch(() => {});
        throw new AnonymousDemoError(errorCode);
      }
      body += decoder.decode(chunk.value, { stream: true });
    }
    const payload: unknown = JSON.parse(body + decoder.decode());
    if (isRecord(payload)) return payload;
  } catch {
    // Server response content can contain proof material.
  } finally {
    reader.releaseLock();
  }
  throw new AnonymousDemoError(errorCode);
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isLabel(value: unknown): value is string {
  return typeof value === 'string' && /^[a-z][a-z0-9-]{0,62}$/.test(value);
}

function isFieldList(value: unknown): value is string[] {
  return Array.isArray(value) && value.length <= 8 && value.every(
    field => field === 'name' || field === 'email' || field === 'internal-note',
  );
}

function parsePolicyObservation(value: unknown): PolicyObservation {
  if (!isRecord(value)) throw new AnonymousDemoError('invalid-scenario');
  const { step, policyVersion, credentialAllowed, grantAllowed, allowed, reason, visibleFields, maskedFields } = value;
  if (!isLabel(step) || (policyVersion !== null && !isId(policyVersion)) ||
      typeof credentialAllowed !== 'boolean' || typeof grantAllowed !== 'boolean' ||
      typeof allowed !== 'boolean' || (reason !== null &&
        (typeof reason !== 'number' || !Number.isInteger(reason) || reason < 0 || reason > 5)) ||
      !isFieldList(visibleFields) || !isFieldList(maskedFields)) {
    throw new AnonymousDemoError('invalid-scenario');
  }
  return { step, policyVersion, credentialAllowed, grantAllowed, allowed, reason, visibleFields, maskedFields };
}

function isNonnegativeInteger(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0;
}

function isTraceIdentifier(value: unknown, length: 16 | 32): value is string {
  return typeof value === 'string' && value.length === length && !/[^0-9a-f]/.test(value) && /[1-9a-f]/.test(value);
}

function parseExecutionSpan(value: unknown, expectedName: DemoExecutionSpan['name']): DemoExecutionSpan {
  if (!isRecord(value)) throw new AnonymousDemoError('invalid-scenario');
  const { name, spanId, parentSpanId, eventId, causationId, elapsedMicroseconds } = value;
  if (name !== expectedName || !isTraceIdentifier(spanId, 16) || !isId(eventId) ||
      (parentSpanId !== null && !isTraceIdentifier(parentSpanId, 16)) ||
      (causationId !== null && !isId(causationId)) || !isNonnegativeInteger(elapsedMicroseconds)) {
    throw new AnonymousDemoError('invalid-scenario');
  }
  return { name: expectedName, spanId, parentSpanId, eventId: eventId.toLowerCase(),
    causationId: causationId?.toLowerCase() ?? null, elapsedMicroseconds };
}

function parseExecutionTrace(value: unknown, registered: DemoScenario): DemoExecutionTrace {
  if (!isRecord(value)) throw new AnonymousDemoError('invalid-scenario');
  const { evidence, traceId, correlationId, spans } = value;
  if (evidence !== 'observed-in-process' || !isTraceIdentifier(traceId, 32) || !isId(correlationId) ||
      !Array.isArray(spans) || spans.length !== 2) {
    throw new AnonymousDemoError('invalid-scenario');
  }
  const root = parseExecutionSpan(spans[0], 'registered-scenario');
  const fixture = parseExecutionSpan(spans[1], registered.policy === null ? 'order-fixture' : 'policy-fixture');
  if (root.parentSpanId !== null || root.causationId !== null || fixture.parentSpanId !== root.spanId ||
      fixture.causationId !== root.eventId || fixture.spanId === root.spanId || fixture.eventId === root.eventId ||
      fixture.elapsedMicroseconds > root.elapsedMicroseconds) {
    throw new AnonymousDemoError('invalid-scenario');
  }
  return { evidence, traceId, correlationId: correlationId.toLowerCase(), spans: [root, fixture] };
}

function parseOrderObservation(value: unknown): OrderObservation {
  if (!isRecord(value)) throw new AnonymousDemoError('invalid-scenario');
  const { step, state, consumedUnits, stockAfter, duplicateIgnored, faultApplied, skippedAfterTerminal } = value;
  if ((step !== 'attempt-1' && step !== 'attempt-2' && step !== 'attempt-3') ||
      (state !== 'Pending' && state !== 'Paid' && state !== 'Exhausted') ||
      !isNonnegativeInteger(consumedUnits) || !isNonnegativeInteger(stockAfter) ||
      typeof duplicateIgnored !== 'boolean' || typeof faultApplied !== 'boolean' ||
      typeof skippedAfterTerminal !== 'boolean') {
    throw new AnonymousDemoError('invalid-scenario');
  }
  return { step, state, consumedUnits, stockAfter, duplicateIgnored, faultApplied, skippedAfterTerminal };
}

function parseScenario(data: Record<string, unknown>, registered: DemoScenario): DemoScenarioResult {
  const { runId, scenario, evidence, observations, checks, passed } = data;
  if (!isId(runId) || typeof passed !== 'boolean' || !Array.isArray(observations) ||
      !Array.isArray(checks) || checks.length < 1 || checks.length > 10) {
    throw new AnonymousDemoError('invalid-scenario');
  }
  const parsedChecks = checks.map((check: unknown) => {
    if (!isRecord(check) || !isLabel(check.name) || typeof check.passed !== 'boolean') {
      throw new AnonymousDemoError('invalid-scenario');
    }
    return { name: check.name, passed: check.passed };
  });
  if (passed !== parsedChecks.every(check => check.passed)) throw new AnonymousDemoError('invalid-scenario');

  const result = { runId, scenario: registered.slug, checks: parsedChecks, passed };
  const trace = Object.hasOwn(data, 'executionTrace')
    ? { executionTrace: parseExecutionTrace(data.executionTrace, registered) }
    : {};
  if (registered.policy === null) {
    if (scenario !== registered.slug || evidence !== 'synthetic-fixture' || observations.length !== 3) {
      throw new AnonymousDemoError('invalid-scenario');
    }
    return { ...result, ...trace, kind: 'order', observations: observations.map(parseOrderObservation) };
  }
  if (scenario !== registered.policy || observations.length < 1 || observations.length > 4) {
    throw new AnonymousDemoError('invalid-scenario');
  }
  return { ...result, ...trace, kind: 'policy', observations: observations.map(parsePolicyObservation) };
}

export class AnonymousDemoClient {
  #session: DemoSession | null = null;
  #generation = 0;
  readonly #pageOrigin: string;
  readonly #request: typeof fetch;
  readonly #now: () => number;

  constructor(
    pageOrigin: string,
    request: typeof fetch = (input, init) => globalThis.fetch(input, init),
    now: () => number = Date.now,
  ) {
    this.#pageOrigin = pageOrigin;
    this.#request = request;
    this.#now = now;
  }

  forget(): void {
    this.#session = null;
    this.#generation += 1;
  }

  async start(signal: AbortSignal): Promise<DemoScope> {
    const generation = this.#generation;
    const response = await this.#send('POST', sessionPath, signal);
    this.#expect(response, 201);
    const data = await readPayload(response);
    const scope = parseScope(data, this.#now());
    if (typeof data.secret !== 'string' || data.secret.length !== 64 || !/^[0-9a-f]{64}$/i.test(data.secret)) {
      throw new AnonymousDemoError('invalid');
    }
    if (signal.aborted || generation !== this.#generation) {
      throw new AnonymousDemoError('cancelled');
    }
    this.#session = { scope, proof: `ChronicleGateAnonymous ${scope.sessionId}.${data.secret}` };
    return scope;
  }

  async verify(signal: AbortSignal): Promise<DemoScope> {
    const { scope, proof } = this.#activeSession();
    try {
      const response = await this.#send('GET', sessionPath, signal, proof);
      this.#expect(response, 200);
      const data = await readPayload(response);
      const verified = parseScope(data, this.#now());
      if (Object.hasOwn(data, 'secret') || verified.sessionId !== scope.sessionId ||
          verified.workspaceId !== scope.workspaceId || verified.expiresAt !== scope.expiresAt) {
        throw new AnonymousDemoError('invalid');
      }
      if (signal.aborted || this.#session?.proof !== proof) {
        throw new AnonymousDemoError('cancelled');
      }
      return verified;
    } catch (error) {
      if (error instanceof AnonymousDemoError &&
          (error.code === 'inactive' || error.code === 'invalid') &&
          this.#session?.proof === proof) {
        this.forget();
      }
      throw error;
    }
  }

  async runScenario(scenario: DemoScenarioSlug, signal: AbortSignal): Promise<DemoScenarioResult> {
    const registered = demoScenarios.find(item => item.slug === scenario);
    if (!registered) throw new AnonymousDemoError('invalid-scenario');
    const session = this.#activeSession();
    const response = await this.#send('POST', scenariosPath + registered.slug, signal, session.proof);
    this.#assertCurrentSession(session, signal);
    if (response.status === 401) {
      this.forget();
      throw new AnonymousDemoError('inactive');
    }
    if (response.status === 403) throw new AnonymousDemoError('scenario-denied');
    this.#expect(response, 200);
    const result = parseScenario(await readPayload(response, 'invalid-scenario'), registered);
    this.#assertCurrentSession(session, signal);
    return result;
  }

  async verifySavedRun(displayed: DemoScenarioResult, signal: AbortSignal): Promise<void> {
    await this.#readMatchingSavedRun(displayed, signal);
  }

  async exportVerifiedRun(displayed: DemoScenarioResult, signal: AbortSignal): Promise<{ filename: string; json: string }> {
    const session = this.#activeSession();
    const saved = await this.#readMatchingSavedRun(displayed, signal);
    this.#assertCurrentSession(session, signal);
    const json = JSON.stringify({ format: 'chronicle-gate-anonymous-run/v1', result: saved });
    this.#assertSafeExport(session, json);
    return { filename: `chronicle-gate-run-${saved.runId}.json`, json };
  }

  async exportVerifiedMetrics(displayed: DemoScenarioResult, signal: AbortSignal): Promise<{ filename: string; csv: string }> {
    const session = this.#activeSession();
    const saved = await this.#readMatchingSavedRun(displayed, signal);
    this.#assertCurrentSession(session, signal);
    // Apply the same privacy gate even to normalized fields omitted from CSV.
    this.#assertSafeExport(session, JSON.stringify({ format: 'chronicle-gate-anonymous-run/v1', result: saved }));
    const passed = saved.checks.filter(check => check.passed).length;
    const rows: [string, number][] = [
      ['checks_total', saved.checks.length],
      ['checks_passed', passed],
      ['checks_failed', saved.checks.length - passed],
      ['observations_total', saved.observations.length],
    ];
    if (saved.kind === 'policy') {
      const allowed = saved.observations.filter(item => item.allowed).length;
      rows.push(['decisions_allowed', allowed], ['decisions_denied', saved.observations.length - allowed]);
    } else {
      rows.push(
        ['duplicate_ignored_steps', saved.observations.filter(item => item.duplicateIgnored).length],
        ['fault_applied_steps', saved.observations.filter(item => item.faultApplied).length],
        ['terminal_skipped_steps', saved.observations.filter(item => item.skippedAfterTerminal).length],
      );
    }
    if (saved.executionTrace) {
      rows.push(
        ['recorded_root_elapsed_microseconds', saved.executionTrace.spans[0].elapsedMicroseconds],
        ['recorded_fixture_elapsed_microseconds', saved.executionTrace.spans[1].elapsedMicroseconds],
      );
    }
    if (rows.some(([, value]) => !isNonnegativeInteger(value))) {
      throw new AnonymousDemoError('invalid-scenario');
    }
    // Only fixed metric names and nonnegative integer values enter CSV cells.
    const csv = ['metric,value', ...rows.map(([metric, value]) => `${metric},${value}`)].join('\r\n') + '\r\n';
    this.#assertSafeExport(session, csv);
    return { filename: 'chronicle-gate-metrics.csv', csv };
  }

  #assertSafeExport(session: DemoSession, content: string): void {
    const lowerCaseContent = content.toLowerCase();
    const secret = session.proof.slice(-64).toLowerCase();
    if (new TextEncoder().encode(content).byteLength > maxExportBytes ||
        lowerCaseContent.includes('chroniclegateanonymous') ||
        lowerCaseContent.includes(session.scope.sessionId.toLowerCase()) ||
        lowerCaseContent.includes(session.scope.workspaceId.toLowerCase()) || lowerCaseContent.includes(secret)) {
      throw new AnonymousDemoError('invalid-scenario');
    }
  }

  async #readMatchingSavedRun(displayed: DemoScenarioResult, signal: AbortSignal): Promise<DemoScenarioResult> {
    const registered = demoScenarios.find(item => item.slug === displayed.scenario);
    if (!registered || !isId(displayed.runId)) throw new AnonymousDemoError('invalid-scenario');
    const session = this.#activeSession();
    const response = await this.#send('GET', runsPath + displayed.runId, signal, session.proof);
    this.#assertCurrentSession(session, signal);
    if (response.status === 401 || response.status === 403) {
      this.forget();
      throw new AnonymousDemoError('inactive');
    }
    if (response.status === 404) throw new AnonymousDemoError('run-not-found');
    this.#expect(response, 200);
    const saved = parseScenario(await readPayload(response, 'invalid-scenario'), registered);
    this.#assertCurrentSession(session, signal);
    // parseScenario constructs both models in a fixed order, including any execution trace.
    if (saved.runId !== displayed.runId || JSON.stringify(saved) !== JSON.stringify(displayed)) {
      throw new AnonymousDemoError('run-mismatch');
    }
    return saved;
  }

  #assertCurrentSession(session: DemoSession, signal: AbortSignal): void {
    if (signal.aborted || this.#session !== session) throw new AnonymousDemoError('cancelled');
    this.#activeSession();
  }

  async end(signal: AbortSignal): Promise<void> {
    const { proof } = this.#activeSession();
    this.forget();
    const response = await this.#send('POST', sessionPath + '/revoke', signal, proof);
    this.#expect(response, 204);
  }

  #activeSession() {
    if (!this.#session || this.#session.scope.expiresAt <= this.#now()) {
      this.forget();
      throw new AnonymousDemoError('inactive');
    }
    return this.#session;
  }

  async #send(
    method: 'GET' | 'POST',
    path: string,
    signal: AbortSignal,
    proof?: string,
  ): Promise<Response> {
    const origin = anonymousDemoOrigin(true, this.#pageOrigin);
    if (!origin) throw new AnonymousDemoError('unavailable');
    if (signal.aborted) throw new AnonymousDemoError('cancelled');
    try {
      return await this.#request(origin + path, {
        method,
        credentials: 'omit',
        mode: 'same-origin',
        cache: 'no-store',
        redirect: 'error',
        referrerPolicy: 'no-referrer',
        headers: proof ? { Authorization: proof } : {},
        signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]),
      });
    } catch {
      throw new AnonymousDemoError(signal.aborted ? 'cancelled' : 'unavailable');
    }
  }

  #expect(response: Response, status: 200 | 201 | 204): void {
    if (response.status === status) return;
    if (response.status === 429) throw new AnonymousDemoError('limited');
    if (status !== 201 && (response.status === 401 || response.status === 403)) {
      throw new AnonymousDemoError('inactive');
    }
    throw new AnonymousDemoError('unavailable');
  }
}

