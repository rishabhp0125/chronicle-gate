import React, { useEffect, useRef, useState } from 'react';
import {
  AnonymousDemoClient, AnonymousDemoError, demoScenarios,
  type DemoScenarioResult, type DemoScenarioSlug, type DemoScope,
} from './anonymousDemo.ts';

type Operation = 'start' | 'verify' | 'verify-run' | 'download-run' | 'download-metrics' | 'end' | DemoScenarioSlug;
type Notice = { text: string; error?: boolean };

const guidedDescriptions: Record<DemoScenarioSlug, string> = {
  'agent-over-permission': 'Compare broad tool access with a scoped credential and a restricted grant.',
  'sensitive-field-exposure': 'Inspect which fields a restricted policy candidate exposes or masks.',
  'duplicate-order': 'Check whether repeated delivery consumes inventory more than once.',
  'payment-outage': 'Compare modeled recovery with a longer simulated outage.',
  'cross-tenant-attempt': 'Check foreign-tenant denial alongside the permitted local control.',
  'policy-regression': 'Review a proposed policy regression without changing the baseline.',
};

const policyReasons = [
  'Invalid context', 'Tenant mismatch', 'Explicit deny', 'No matching allow',
  'No visible fields', 'Allowed',
];

function ExecutionTrace({ trace }: { trace: DemoScenarioResult['executionTrace'] }) {
  return (
    <section aria-labelledby="anonymous-demo-execution-trace-heading">
      <h5 id="anonymous-demo-execution-trace-heading">Observed in-process execution trace</h5>
      {trace ? (
        <>
          <p>These spans measure a synthetic scenario within one gateway process. Distributed, network, and production traces and field-level lineage are outside this scope.</p>
          <dl className="anonymous-demo-scope">
            <div><dt>Trace ID</dt><dd><code>{trace.traceId}</code></dd></div>
            <div><dt>Correlation ID</dt><dd><code>{trace.correlationId}</code></dd></div>
          </dl>
          <ol className="anonymous-demo-steps">
            {trace.spans.map(span => (
              <li key={span.spanId}>
                <strong>{span.name}</strong>
                <dl>
                  <div><dt>Span ID</dt><dd><code>{span.spanId}</code></dd></div>
                  <div><dt>Parent span ID</dt><dd>{span.parentSpanId ? <code>{span.parentSpanId}</code> : 'None (root span)'}</dd></div>
                  <div><dt>Event ID</dt><dd><code>{span.eventId}</code></dd></div>
                  <div><dt>Causation ID</dt><dd>{span.causationId ? <code>{span.causationId}</code> : 'None'}</dd></div>
                  <div><dt>Measured duration</dt><dd>{span.elapsedMicroseconds} microseconds</dd></div>
                </dl>
              </li>
            ))}
          </ol>
        </>
      ) : <p>Execution trace unavailable for this run.</p>}
    </section>
  );
}

function ScenarioResult({ result }: { result: DemoScenarioResult }) {
  const label = demoScenarios.find(item => item.slug === result.scenario)?.label;

  return (
    <section className="anonymous-demo-result" aria-labelledby="anonymous-demo-result-heading">
      <h4 id="anonymous-demo-result-heading">{label} results</h4>
      <p><strong>{result.passed ? 'All checks passed' : 'Some checks failed'}</strong></p>
      <p>Run ID <code>{result.runId}</code></p>
      <h5>Modeled steps</h5>
      {result.kind === 'policy' ? (
        <ol className="anonymous-demo-steps">
          {result.observations.map((item, index) => (
            <li key={index}>
              <strong>{item.step}</strong>
              <dl>
                <div><dt>Credential</dt><dd>{item.credentialAllowed ? 'Allowed' : 'Denied'}</dd></div>
                <div><dt>Grant</dt><dd>{item.grantAllowed ? 'Allowed' : 'Denied'}</dd></div>
                <div><dt>Access</dt><dd>{item.allowed ? 'Allowed' : 'Denied'}</dd></div>
                <div><dt>Policy version</dt><dd>{item.policyVersion ?? 'None'}</dd></div>
                <div><dt>Policy reason</dt><dd>{item.reason === null ? 'Policy skipped' : policyReasons[item.reason]}</dd></div>
                <div><dt>Visible fields</dt><dd>{item.visibleFields.join(', ') || 'None'}</dd></div>
                <div><dt>Masked fields</dt><dd>{item.maskedFields.join(', ') || 'None'}</dd></div>
              </dl>
            </li>
          ))}
        </ol>
      ) : (
        <ol className="anonymous-demo-steps">
          {result.observations.map((item, index) => (
            <li key={index}>
              <strong>{item.step}</strong>
              <dl>
                <div><dt>State</dt><dd>{item.state}</dd></div>
                <div><dt>Units consumed</dt><dd>{item.consumedUnits}</dd></div>
                <div><dt>Stock after attempt</dt><dd>{item.stockAfter}</dd></div>
                <div><dt>Duplicate ignored</dt><dd>{item.duplicateIgnored ? 'Yes' : 'No'}</dd></div>
                <div><dt>Fault applied</dt><dd>{item.faultApplied ? 'Yes' : 'No'}</dd></div>
                <div><dt>Skipped after terminal state</dt><dd>{item.skippedAfterTerminal ? 'Yes' : 'No'}</dd></div>
              </dl>
            </li>
          ))}
        </ol>
      )}
      <h5>Checks</h5>
      <ul className="anonymous-demo-checks">
        {result.checks.map((check, index) => (
          <li key={index}>{check.passed ? 'Passed' : 'Failed'} · {check.name}</li>
        ))}
      </ul>
      <ExecutionTrace trace={result.executionTrace} />
    </section>
  );
}

export function AnonymousDemoControls({ origin }: { origin: string }) {
  const [client] = useState(() => new AnonymousDemoClient(origin));
  const [scope, setScope] = useState<DemoScope | null>(null);
  const [pending, setPending] = useState<Operation | null>(null);
  const [notice, setNotice] = useState<Notice | null>(null);
  const [result, setResult] = useState<DemoScenarioResult | null>(null);
  // null is the open sandbox; the array length represents the completed walkthrough.
  const [guidedStep, setGuidedStep] = useState<number | null>(null);
  const [verifiedRunId, setVerifiedRunId] = useState<string | null>(null);
  const request = useRef<AbortController | null>(null);

  const guided = guidedStep !== null;
  const guidedScenario = guidedStep === null ? undefined : demoScenarios[guidedStep];
  const canAdvance = !!guidedScenario && result?.scenario === guidedScenario.slug &&
    result.passed && result.runId === verifiedRunId;

  function leaveGuidedMode() {
    if (request.current) return;
    setGuidedStep(null);
    setVerifiedRunId(null);
    setResult(null);
    setNotice(null);
  }

  function startGuidedMode() {
    if (!scope || request.current || Date.now() >= scope.expiresAt) return;
    setGuidedStep(0);
    setVerifiedRunId(null);
    setResult(null);
    setNotice(null);
  }

  function advanceGuidedMode() {
    if (!scope || request.current || Date.now() >= scope.expiresAt || !canAdvance || guidedStep === null) return;
    setGuidedStep(guidedStep + 1);
    setVerifiedRunId(null);
    if (guidedStep + 1 < demoScenarios.length) setResult(null);
    setNotice(null);
  }

  useEffect(() => {
    function forgetOnPageHide() {
      request.current?.abort();
      request.current = null;
      client.forget();
      setScope(null);
      setResult(null);
      setGuidedStep(null);
      setVerifiedRunId(null);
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
      setResult(null);
      setGuidedStep(null);
      setVerifiedRunId(null);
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
    if (operation === 'end') {
      setScope(null);
      setResult(null);
      setGuidedStep(null);
      setVerifiedRunId(null);
    }

    try {
      const signal = controller.signal;
      if (operation === 'end') {
        await client.end(signal);
        if (request.current === controller) setNotice({ text: 'The gateway ended the demo session.' });
      } else if (operation === 'start' || operation === 'verify') {
        const next = await (operation === 'start' ? client.start(signal) : client.verify(signal));
        if (request.current === controller) {
          setScope(next);
          if (operation === 'start') {
            setResult(null);
            setGuidedStep(null);
            setVerifiedRunId(null);
          }
          setNotice({ text: operation === 'start' ? 'Demo session started.' : 'The gateway confirmed the session is active.' });
        }
      } else if (operation === 'verify-run') {
        if (!result) return;
        setVerifiedRunId(null);
        await client.verifySavedRun(result, signal);
        if (request.current === controller) {
          if (guidedScenario?.slug === result.scenario && result.passed) setVerifiedRunId(result.runId);
          setNotice({ text: 'Saved run verified.' });
        }
      } else if (operation === 'download-run' || operation === 'download-metrics') {
        if (!result || !scope) return;
        const metrics = operation === 'download-metrics';
        const download = metrics
          ? await client.exportVerifiedMetrics(result, signal)
          : await client.exportVerifiedRun(result, signal);
        if (request.current !== controller || signal.aborted) return;
        if (Date.now() >= scope.expiresAt) {
          client.forget();
          throw new AnonymousDemoError('inactive');
        }
        const link = document.createElement('a');
        const url = URL.createObjectURL(new Blob(
          ['csv' in download ? download.csv : download.json],
          { type: metrics ? 'text/csv;charset=utf-8' : 'application/json' },
        ));
        try {
          link.href = url;
          link.download = download.filename;
          link.click();
          setNotice({ text: metrics ? 'Verified metrics CSV download started.' : 'Verified run JSON download started.' });
        } finally {
          window.setTimeout(() => URL.revokeObjectURL(url), 1000);
        }
      } else {
        setVerifiedRunId(null);
        setResult(null);
        const next = await client.runScenario(operation, signal);
        if (request.current === controller) {
          setResult(next);
          setNotice({ text: next.passed ? 'Scenario completed. All checks passed.' : 'Scenario completed. Some checks failed.' });
        }
      }
    } catch (error) {
      if (request.current !== controller) return;
      setVerifiedRunId(null);
      const message = error instanceof AnonymousDemoError ? error.message : 'The demo request failed.';
      if (operation === 'end') {
        setNotice({ text: `The local session was cleared. Revocation could not be confirmed. ${message}`, error: true });
      } else {
        if (error instanceof AnonymousDemoError && (error.code === 'inactive' || error.code === 'invalid')) {
          setScope(null);
          setResult(null);
          setGuidedStep(null);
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
        <p>Start a temporary, isolated session to run registered scenarios.</p>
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
        {scope && (
          <section className="anonymous-demo-scenarios" aria-labelledby="anonymous-demo-scenarios-heading">
            <h3 id="anonymous-demo-scenarios-heading">Synthetic scenarios</h3>
            <p>Each run evaluates a predefined fixture. Modeled steps describe synthetic behavior. When available, the execution trace measures the fixture run inside the gateway.</p>
            <div className="anonymous-demo-actions">
              {guided ? (
                <button type="button" disabled={pending !== null} onClick={leaveGuidedMode}>Return to open sandbox</button>
              ) : (
                <button type="button" disabled={pending !== null} onClick={startGuidedMode}>Start guided walkthrough</button>
              )}
            </div>
            {guided && (
              <section aria-labelledby="anonymous-demo-guided-heading">
                <h4 id="anonymous-demo-guided-heading">Guided walkthrough</h4>
                {guidedScenario ? <>
                  <p>Scenario {(guidedStep ?? 0) + 1} of {demoScenarios.length}</p>
                  <p>{guidedDescriptions[guidedScenario.slug]}</p>
                  <p>Run this scenario, inspect its results, and verify the saved run before continuing.</p>
                </> : <p>Guided walkthrough complete</p>}
              </section>
            )}
            <div className="anonymous-demo-actions">
              {(guided ? (guidedScenario ? [guidedScenario] : []) : demoScenarios).map(({ slug, label }) => (
                <button type="button" key={slug} disabled={pending !== null} onClick={() => void run(slug)}>
                  {pending === slug ? `Running ${label.toLowerCase()}…` : label}
                </button>
              ))}
            </div>
            {result && <>
              <ScenarioResult result={result} />
              <div className="anonymous-demo-actions">
                <button type="button" disabled={pending !== null} onClick={() => void run('verify-run')}>
                  {pending === 'verify-run' ? 'Verifying…' : 'Verify saved run'}
                </button>
                <button type="button" disabled={pending !== null} onClick={() => void run('download-run')}>
                  {pending === 'download-run' ? 'Verifying for download…' : 'Download verified run JSON'}
                </button>
                <button type="button" disabled={pending !== null} onClick={() => void run('download-metrics')}>
                  {pending === 'download-metrics' ? 'Verifying metrics…' : 'Download verified metrics CSV'}
                </button>
              </div>
            </>}
            {canAdvance && (
              <div className="anonymous-demo-actions">
                <button type="button" disabled={pending !== null} onClick={advanceGuidedMode}>
                  {guidedStep === demoScenarios.length - 1 ? 'Finish walkthrough' : 'Next scenario'}
                </button>
              </div>
            )}
          </section>
        )}
      </div>
      {notice && <p role={notice.error ? 'alert' : 'status'} className={notice.error ? 'error-message' : 'card-footer'}>
        {notice.text}
      </p>}
      <p className="card-footer">Reloading or leaving this page clears the local session. Use End session to request revocation.</p>
    </section>
  );
}

