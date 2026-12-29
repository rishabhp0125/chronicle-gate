const sessionPath = '/api/demo/anonymous/session';
const maxResponseBytes = 8192;
const maxExpiryOffset = 16 * 60 * 1000;
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const emptyUuid = '00000000-0000-0000-0000-000000000000';
const timestamp = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|\+00:00)$/;

export type DemoScope = Readonly<{
  sessionId: string;
  workspaceId: string;
  expiresAt: number;
}>;

type DemoErrorCode = 'inactive' | 'limited' | 'unavailable' | 'invalid' | 'cancelled';

export class AnonymousDemoError extends Error {
  readonly code: DemoErrorCode;

  constructor(code: DemoErrorCode) {
    super({
      inactive: 'The gateway could not authorize this session. Start a new session to continue.',
      limited: 'The gateway is limiting demo requests. Try again later.',
      unavailable: 'The anonymous session gateway is unavailable. Try again later.',
      invalid: 'The gateway returned an invalid session response.',
      cancelled: 'The session request was cancelled.',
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

async function readPayload(response: Response): Promise<Record<string, unknown>> {
  const reader = response.body?.getReader();
  if (!reader) throw new AnonymousDemoError('invalid');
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
        throw new AnonymousDemoError('invalid');
      }
      body += decoder.decode(chunk.value, { stream: true });
    }
    const payload: unknown = JSON.parse(body + decoder.decode());
    if (payload && typeof payload === 'object' && !Array.isArray(payload)) {
      return payload as Record<string, unknown>;
    }
  } catch {
    // Server response content can contain proof material.
  } finally {
    reader.releaseLock();
  }
  throw new AnonymousDemoError('invalid');
}

export class AnonymousDemoClient {
  #session: { scope: DemoScope; proof: string } | null = null;
  #generation = 0;
  readonly #pageOrigin: string;
  readonly #request: typeof fetch;
  readonly #now: () => number;

  constructor(
    pageOrigin: string,
    request: typeof fetch = fetch,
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
    const response = await this.#send('POST', '', signal);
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
      const response = await this.#send('GET', '', signal, proof);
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

  async end(signal: AbortSignal): Promise<void> {
    const { proof } = this.#activeSession();
    this.forget();
    const response = await this.#send('POST', '/revoke', signal, proof);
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
    suffix: '' | '/revoke',
    signal: AbortSignal,
    proof?: string,
  ): Promise<Response> {
    const origin = anonymousDemoOrigin(true, this.#pageOrigin);
    if (!origin) throw new AnonymousDemoError('unavailable');
    if (signal.aborted) throw new AnonymousDemoError('cancelled');
    try {
      return await this.#request(origin + sessionPath + suffix, {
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
