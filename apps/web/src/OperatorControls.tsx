import React, { useEffect, useRef, useState } from 'react';
import { type PolicyDraft, formatDraft } from './policyDraft.ts';
import { OperatorClient, OperatorGatewayError, operatorDraft, operatorOrigin,
  type PolicyReview, type LineageNeighborhood, type LineageTraversal, type OrderSandboxRequest, type OrderSandboxResult } from './operator.ts';
import { LineageControls } from './LineageControls.tsx';
import { ReplayControls } from './ReplayControls.tsx';

type Saved = {key:string; versionId:string};
const flag=import.meta.env.VITE_ENABLE_PRIVATE_OPERATOR==='true';
const origin=import.meta.env.VITE_GATEWAY_ORIGIN??'';

export function OperatorControls({draft,dirty}:{draft:PolicyDraft;dirty:boolean}) {
  const client=useRef<OperatorClient|null>(null);
  const inflight=useRef<AbortController|null>(null);
  const password=useRef<HTMLInputElement|null>(null);
  const [workspace,setWorkspace]=useState('');
  const [expires,setExpires]=useState<number|null>(null);
  const [saved,setSaved]=useState<Saved|null>(null);
  const [review,setReview]=useState<PolicyReview|null>(null);
  const [confirmed,setConfirmed]=useState(false);
  const [lineage,setLineage]=useState<LineageNeighborhood|null>(null);
  const [nodeId,setNodeId]=useState('');
  const [replay,setReplay]=useState<OrderSandboxResult|null>(null);
  const [busy,setBusy]=useState(false);
  const [message,setMessage]=useState('');
  const [failure,setFailure]=useState(false);
  const key=formatDraft(draft);
  const current=!dirty&&saved?.key===key;
  let supported=false;
  if(flag&&window.isSecureContext){
    try{operatorOrigin(origin,window.location.origin);supported=true;}catch{/* disabled */}
  }
  let validation='';
  if(!dirty){try{operatorDraft(draft);}catch(e){validation=e instanceof Error?e.message:'Invalid operator draft.';}}
  function clear(){
    client.current?.forget();client.current=null;
    setExpires(null);setSaved(null);setReview(null);setConfirmed(false);setLineage(null);setNodeId('');setReplay(null);
  }
  useEffect(()=>{
    if(expires===null)return;
    const timer=window.setTimeout(()=>{
      inflight.current?.abort();clear();
      setFailure(true);setMessage('Operator session expired; an in-flight change may have completed. No automatic retry.');
    },Math.max(0,expires-Date.now()));
    return ()=>window.clearTimeout(timer);
  },[expires]);
  useEffect(()=>()=>{inflight.current?.abort();inflight.current=null;client.current?.forget();client.current=null;},[]);
  useEffect(()=>{setConfirmed(false);setReview(null);},[key,dirty]);
  async function run(action:(signal:AbortSignal)=>Promise<void>, activation=false) {
    if(inflight.current)return;
    const controller=new AbortController();inflight.current=controller;
    setBusy(true);setMessage('');setFailure(false);
    const timer=window.setTimeout(()=>controller.abort(),8000);
    try{await action(controller.signal);}
    catch(e){
      if(controller.signal.aborted && client.current===null)return;
      if(e instanceof OperatorGatewayError&&(e.status===401||e.status===403)){clear();}
      setFailure(true);
      setMessage(activation?'Activation not confirmed. Check server state and review again before making another change.':
        e instanceof Error?e.message:'Operator request not confirmed.');
    } finally {
      window.clearTimeout(timer);
      if(inflight.current===controller){inflight.current=null;setBusy(false);}
    }
  }
  const start=()=>void run(async signal=>{
    const proof=password.current?.value??'';
    if(password.current)password.current.value='';
    const next=new OperatorClient(operatorOrigin(origin,window.location.origin),workspace.trim());
    client.current=next;
    try{const expiry=await next.start(proof,signal);setExpires(expiry);setMessage('Private operator session started.');}
    catch(e){next.forget();client.current=null;throw e;}
  });
  const save=()=>void run(async signal=>{
    const active=client.current;if(!active||dirty||validation)return;
    setSaved(null);setReview(null);setConfirmed(false);
    const versionId=await active.save(draft,signal);
    setSaved({key,versionId});setMessage('Draft saved as a new immutable version; not activated.');
  });
  const simulate=()=>void run(async signal=>{
    const active=client.current;if(!active||!saved||!current)return;
    setReview(null);setConfirmed(false);
    setReview(await active.simulate(saved.versionId,signal));setMessage('Synthetic review ready; no active policy change.');
  });
  const activate=()=>void run(async signal=>{
    const active=client.current;if(!active||!review||!confirmed||!current)return;
    const id=review.reviewId;
    setReview(null);setConfirmed(false);
    await active.activate(id,signal);
    setMessage('Server confirmed reviewed policy activation.');
  },true);
  const inspectLineage=(requestedNode?:string,traversal?:LineageTraversal)=>void run(async signal=>{
    const active=client.current;if(!active)return;
    setLineage(null);
    const root=requestedNode??await active.customerLineageRoot(signal);
    const neighborhood=await active.lineage(root,signal,traversal);
    if(signal.aborted||client.current!==active)return;
    setNodeId(neighborhood.root.nodeId);setLineage(neighborhood);setMessage('Lineage loaded.');
  });
  const runReplay=(orderId:string,request:OrderSandboxRequest)=>void run(async signal=>{
    const active=client.current;if(!active)return;
    setReplay(null);
    const result=await active.orderSandbox(orderId,request,signal);
    if(signal.aborted||client.current!==active)return;
    setReplay(result);setMessage('Isolated synthetic simulation completed. No live effects.');
  });
  const logout=()=>void run(async signal=>{
    const active=client.current;if(!active)return;
    try{await active.revoke(signal);setMessage('Server confirmed session revocation.');}
    catch{setFailure(true);setMessage('Local credentials cleared. Revocation not confirmed; server expiry still applies.');}
    finally{clear();}
  });
  if(!flag)return null;
  if(!supported)return <div className="card-footer">Private operator controls unavailable: secure HTTPS frontend and gateway origins are required.</div>;
  return <section className="operator-controls" aria-label="Private synthetic operator">
    <h2>Private synthetic operator</h2>
    <p className="policy-help">Only for an explicitly configured fictional workspace. Not public signup.</p>
    {!expires?<form onSubmit={e=>{e.preventDefault();start();}} className="operator-form">
      <label>Workspace UUID<input required maxLength={36} value={workspace} onChange={e=>setWorkspace(e.target.value)} disabled={busy}/></label>
      <label>Operator bootstrap<input required type="password" ref={password} maxLength={64} minLength={64} autoComplete="off" disabled={busy}/></label>
      <button disabled={busy} type="submit">Start session</button>
    </form>:<>
      <p className="policy-help">Expires at <time dateTime={new Date(expires).toISOString()}>{new Date(expires).toLocaleTimeString()}</time>.</p>
      <div className="policy-actions operator-actions">
        <button disabled={busy||dirty||!!validation} onClick={save}>Save new draft</button>
        <button disabled={busy||!current} onClick={simulate}>Simulate saved version</button>
        <button disabled={busy} onClick={logout}>Revoke and sign out</button>
      </div>
      {validation&&<p role="alert" className="policy-validation">{validation}</p>}
      {saved&&<p className="policy-help">Saved version: {saved.versionId}{!current?' (draft changed; save again before reviewing)':''}</p>}
      {current&&review&&<div className="operator-review">
        <h3>Server simulation · generation {review.generation}</h3>
        <dl className="operator-metrics">
          <div><dt>Cases</dt><dd>{review.cases}</dd></div><div><dt>Baseline allowed</dt><dd>{review.baselineAllowed}</dd></div>
          <div><dt>Candidate allowed</dt><dd>{review.candidateAllowed}</dd></div><div><dt>Changed</dt><dd>{review.changed}</dd></div>
        </dl>
        <label><input type="checkbox" checked={confirmed} disabled={busy} onChange={e=>setConfirmed(e.target.checked)}/> I reviewed these synthetic results and intend to activate this exact version.</label>
        <button type="button" disabled={busy||!confirmed} onClick={activate}>Activate reviewed version</button>
      </div>}
      <LineageControls busy={busy} graph={lineage} nodeId={nodeId} onNodeId={setNodeId}
        onOpen={inspectLineage} onCustomer={traversal=>inspectLineage(undefined,traversal)}/>
      <ReplayControls busy={busy} result={replay} onRun={runReplay} onClear={()=>setReplay(null)}/>
    </>}
    {message&&<p className={failure?'policy-validation':'policy-help'} role={failure?'alert':'status'}>{message}</p>}
  </section>;
}
