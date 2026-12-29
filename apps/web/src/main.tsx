import React, { useCallback, useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { fetchGatewayHealth, type GatewayHealth } from './gateway.ts';
import './styles.css';
import { PolicyEditor } from './PolicyEditor.tsx';
import { AnonymousDemoControls } from './AnonymousDemoControls.tsx';
import { anonymousDemoOrigin } from './anonymousDemo.ts';

type Check =
  | { kind: 'loading' }
  | { kind: 'ready'; data: GatewayHealth; checkedAt: Date }
  | { kind: 'error'; message: string };

const gatewayOrigin = import.meta.env.VITE_GATEWAY_ORIGIN ?? '';
const demoOrigin = anonymousDemoOrigin(
  import.meta.env.VITE_ENABLE_ANONYMOUS_DEMO === 'true', window.location.origin,
);

function Console() {
  const [check, setCheck] = useState<Check>({ kind: 'loading' });
  const active = useRef<AbortController | null>(null);

  const refresh = useCallback(() => {
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    setCheck({ kind: 'loading' });
    const timeout = window.setTimeout(() => controller.abort(), 8000);
    void (async () => {
      try {
        const data = await fetchGatewayHealth(gatewayOrigin, controller.signal);
        if (active.current === controller) {
          setCheck({ kind: 'ready', data, checkedAt: new Date() });
        }
      } catch (error) {
        if (active.current === controller) {
          setCheck({
            kind: 'error',
            message: error instanceof Error ? error.message : 'The gateway check failed.',
          });
        }
      } finally {
        window.clearTimeout(timeout);
      }
    })();
  }, []);

  useEffect(() => {
    refresh();
    return () => { active.current?.abort(); active.current = null; };
  }, [refresh]);

  const status = check.kind === 'loading' ? 'Checking' :
    check.kind === 'ready' ? 'Reachable' : 'Unavailable';

  return (
    <>
      <a className="skip-link" href="#main">Skip to overview</a>
      <div className="shell">
        <aside className="rail" aria-label="Console navigation">
          <div className="brand">
            <span className="brand-mark" aria-hidden="true">CG</span>
            <div><strong>ChronicleGate</strong><span>Developer console</span></div>
          </div>
          <nav>
            <p className="nav-caption">Workspace</p>
            <a href="#main" className="nav-item active" aria-current="page">
              <span aria-hidden="true" className="nav-icon">▦</span> Overview
            </a>
            {demoOrigin && <a href="#anonymous-demo" className="nav-item"><span aria-hidden="true" className="nav-icon">◉</span> Demo session</a>}
            <a href="#policies" className="nav-item"><span aria-hidden="true" className="nav-icon">◇</span> Policies</a>
          </nav>
          <div className="rail-footer"><span className="small-dot" /> Early implementation</div>
        </aside>
        <main id="main" className="workspace" tabIndex={-1}>
          <header className="topbar">
            <span className="breadcrumb">Console <span aria-hidden="true">/</span> Overview</span>
            <span className="top-status">Gateway status</span>
          </header>
          <div className="content">
            <div className="page-heading">
              <div>
                <h1>Overview</h1>
                <p>Check the current availability of your ChronicleGate gateway.</p>
              </div>
              <button onClick={refresh} disabled={check.kind === 'loading'}>
                {check.kind === 'loading' ? 'Checking…' : 'Refresh status'}
              </button>
            </div>
            <section className="card" aria-labelledby="gateway-heading" aria-busy={check.kind === 'loading'}>
              <div className="card-heading">
                <div><p className="eyebrow">Live endpoint</p><h2 id="gateway-heading">API gateway</h2></div>
                <div className={'state ' + check.kind} role="status" aria-live="polite">
                  <span aria-hidden="true" className="status-dot" /> {status}
                </div>
              </div>
              {check.kind === 'loading' && <p role="status" className="message">Checking gateway liveness…</p>}
              {check.kind === 'error' && (
                <div className="error-message" role="alert">
                  <strong>Unable to verify gateway status</strong>
                  <p>{check.message} Start the gateway or verify its configured origin, then refresh.</p>
                </div>
              )}
              {check.kind === 'ready' && (
                <dl className="facts">
                  <div><dt>Process</dt><dd>Live</dd></div>
                  <div><dt>Deployment profile</dt><dd>{check.data.profile}</dd></div>
                  <div><dt>Last checked</dt><dd><time dateTime={check.checkedAt.toISOString()}>{check.checkedAt.toLocaleTimeString([], {hour:'2-digit',minute:'2-digit',second:'2-digit'})}</time></dd></div>
                </dl>
              )}
              <div className="card-footer">
                <code>GET /health/live</code>
                <span>Process liveness only; dependency readiness is not checked.</span>
              </div>
            </section>
            {demoOrigin && <AnonymousDemoControls origin={demoOrigin} />}
            <PolicyEditor />
            <div className="note">
              <h2>What is available now</h2>
              <p>The overview checks process liveness only. Local policy drafts are available. Private operator policy actions require an explicitly enabled secure environment.</p>
            </div>
          </div>
        </main>
      </div>
    </>
  );
}

const root = document.getElementById('root');
if (!root) throw new Error('Missing console root.');
createRoot(root).render(<React.StrictMode><Console /></React.StrictMode>);
