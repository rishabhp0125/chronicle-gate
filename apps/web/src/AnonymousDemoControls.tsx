import React, { useEffect, useRef, useState } from 'react';
import { AnonymousDemoClient, AnonymousDemoError, type DemoScope } from './anonymousDemo.ts';

type Operation = 'start' | 'verify' | 'end';
type Notice = { text: string; error?: boolean };

export function AnonymousDemoControls({ origin }: { origin: string }) {
  const [client] = useState(() => new AnonymousDemoClient(origin));
  const [scope, setScope] = useState<DemoScope | null>(null);
  const [pending, setPending] = useState<Operation | null>(null);
  const [notice, setNotice] = useState<Notice | null>(null);
  const request = useRef<AbortController | null>(null);

  useEffect(() => {
    function forgetOnPageHide() {
      request.current?.abort();
      request.current = null;
      client.forget();
      setScope(null);
      setPending(null);
      setNotice(null);
    }

    window.addEventListener('pagehide', forgetOnPageHide);
    return () => {
      window.removeEventListener('pagehide', forgetOnPageHide);
      request.current?.abort();
      request.current = null;
      client.forget();
    };
  }, [client]);

  useEffect(() => {
    if (!scope) return;
    const expiresAt = scope.expiresAt;

    function expireIfDue() {
      if (Date.now() < expiresAt) return;
      request.current?.abort();
      request.current = null;
      client.forget();
      setScope(null);
      setPending(null);
      setNotice({ text: 'The demo session expired. Start a new session to continue.' });
    }

    const timer = window.setTimeout(expireIfDue, Math.max(0, expiresAt - Date.now()));
    document.addEventListener('visibilitychange', expireIfDue);
    return () => {
      window.clearTimeout(timer);
      document.removeEventListener('visibilitychange', expireIfDue);
    };
  }, [client, scope]);

  async function run(operation: Operation) {
    if (request.current) return;
    const controller = new AbortController();
    request.current = controller;
    setPending(operation);
    setNotice(null);
    if (operation === 'end') setScope(null);

    try {
      const signal = controller.signal;
      if (operation === 'end') {
        await client.end(signal);
        if (request.current === controller) setNotice({ text: 'The gateway ended the demo session.' });
      } else {
        const next = await (operation === 'start' ? client.start(signal) : client.verify(signal));
        if (request.current === controller) {
          setScope(next);
          setNotice({ text: operation === 'start' ? 'Demo session started.' : 'The gateway confirmed the session is active.' });
        }
      }
    } catch (error) {
      if (request.current !== controller) return;
      const message = error instanceof AnonymousDemoError ? error.message : 'The session request failed.';
      if (operation === 'end') {
        setNotice({ text: `The local session was cleared. Revocation could not be confirmed. ${message}`, error: true });
      } else {
        if (error instanceof AnonymousDemoError && (error.code === 'inactive' || error.code === 'invalid')) {
          setScope(null);
        }
        setNotice({ text: message, error: true });
      }
    } finally {
      if (request.current === controller) {
        request.current = null;
        setPending(null);
      }
    }
  }

  return (
    <section className="card anonymous-demo" id="anonymous-demo" aria-labelledby="anonymous-demo-heading">
      <div className="card-heading">
        <div><h2 id="anonymous-demo-heading">Anonymous demo session</h2></div>
      </div>
      <div className="anonymous-demo-body" aria-busy={pending !== null}>
        <p>Start a temporary, isolated session. These controls manage the session lifecycle.</p>
        {scope && (
          <dl className="anonymous-demo-scope">
            <div><dt>Session ID</dt><dd>{scope.sessionId}</dd></div>
            <div><dt>Workspace ID</dt><dd>{scope.workspaceId}</dd></div>
            <div><dt>Expires</dt><dd><time dateTime={new Date(scope.expiresAt).toISOString()}>
              {new Date(scope.expiresAt).toLocaleString([], { dateStyle: 'short', timeStyle: 'medium' })}
            </time></dd></div>
          </dl>
        )}
        <div className="anonymous-demo-actions">
          {scope ? <>
            <button type="button" disabled={pending !== null} onClick={() => void run('verify')}>
              {pending === 'verify' ? 'Checking…' : 'Check session'}
            </button>
            <button type="button" disabled={pending !== null} onClick={() => void run('end')}>End session</button>
          </> : <button type="button" disabled={pending !== null} onClick={() => void run('start')}>
            {pending === 'start' ? 'Starting…' : pending === 'end' ? 'Ending…' : 'Start demo session'}
          </button>}
        </div>
      </div>
      {notice && <p role={notice.error ? 'alert' : 'status'} className={notice.error ? 'error-message' : 'card-footer'}>
        {notice.text}
      </p>}
      <p className="card-footer">Reloading or leaving this page clears the local session. Use End session to request revocation.</p>
    </section>
  );
}
