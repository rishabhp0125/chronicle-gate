export type DeploymentProfile = 'local' | 'consolidated';

export type GatewayHealth = {
  service: 'chronicle-gate';
  status: 'ok';
  profile: DeploymentProfile;
};

export function parseGatewayHealth(value: unknown): GatewayHealth {
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    throw new Error('Unexpected gateway response.');
  }
  const data = value as Record<string, unknown>;
  if (
    data.service !== 'chronicle-gate' ||
    data.status !== 'ok' ||
    (data.profile !== 'local' && data.profile !== 'consolidated') ||
    Object.keys(data).length !== 3
  ) {
    throw new Error('Unexpected gateway response.');
  }
  return { service: data.service, status: data.status, profile: data.profile };
}

// Browser configuration is public. Only an origin is accepted, never credentials,
// paths or arbitrary same-origin routes.
export function getHealthUrl(base = ''): string {
  const trimmed = base.trim();
  if (!trimmed) return '/health/live';
  let url: URL;
  try {
    url = new URL(trimmed);
  } catch {
    throw new Error('The gateway origin is invalid.');
  }
  if (
    (url.protocol !== 'http:' && url.protocol !== 'https:') ||
    url.username || url.password || url.pathname !== '/' || url.search || url.hash
  ) {
    throw new Error('The gateway origin is invalid.');
  }
  return url.origin + '/health/live';
}

export async function fetchGatewayHealth(
  base: string,
  signal: AbortSignal,
  request: typeof fetch = fetch,
): Promise<GatewayHealth> {
  const url = getHealthUrl(base);
  let response: Response;
  try {
    response = await request(url, {
      method: 'GET',
      headers: { Accept: 'application/json' },
      credentials: 'omit',
      cache: 'no-store',
      redirect: 'error',
      signal,
    });
  } catch {
    if (signal.aborted) throw new Error('The gateway check timed out or was cancelled.');
    throw new Error('The gateway could not be reached.');
  }
  if (!response.ok) throw new Error('The gateway returned an unsuccessful response.');
  let json: unknown;
  try {
    json = await response.json();
  } catch {
    throw new Error('The gateway returned invalid JSON.');
  }
  return parseGatewayHealth(json);
}
