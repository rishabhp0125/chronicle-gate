import React, {useState} from 'react';
import {orderModes,orderFaultKinds,orderMaxAttempts,orderMaxStock,type OrderSandboxRequest,
  type OrderSandboxResult} from './operator.ts';

export function ReplayControls({busy,result,onRun,onClear}:{
  busy:boolean;result:OrderSandboxResult|null;onRun:(id:string,request:OrderSandboxRequest)=>void;onClear:()=>void;
}){
  const [orderId,setOrderId]=useState('');
  const [stock,setStock]=useState('');
  const [mode,setMode]=useState<OrderSandboxRequest['mode']>('Full');
  const [anchor,setAnchor]=useState(1);
  const [through,setThrough]=useState(2);
  const [attempt,setAttempt]=useState(1);
  const [kind,setKind]=useState<typeof orderFaultKinds[number]>('PaymentOutage');
  function submit(event:React.FormEvent){
    event.preventDefault();
    if(busy)return;
    // A missing stock assumption is never silently interpreted as zero.
    const assumed=stock.trim()===''?NaN:Number(stock);
    const request:OrderSandboxRequest=mode==='Selective'?{mode,stock:assumed,anchor,through}:
      mode==='Fault'?{mode,stock:assumed,attempt,kind}:{mode,stock:assumed};
    onRun(orderId.trim(),request);
  }
  return <section className="operator-review lineage" aria-labelledby="replay-heading" aria-busy={busy}>
    <h3 id="replay-heading">Order replay and fault simulation</h3>
    <p className="policy-help">Read a committed synthetic order using its UUID. Replay uses recorded payment attempts
      and hypothetical stock. No payment, inventory changes, broker events, or live workflow effects.</p>
    <form className="operator-form" onSubmit={submit}>
      <label>Synthetic order UUID<input value={orderId} required maxLength={36} disabled={busy}
        autoComplete="off" spellCheck={false} onChange={event=>{setOrderId(event.target.value);onClear();}}/></label>
      <label>Hypothetical stock at replay start<input type="number" required min={0} max={orderMaxStock} step={1}
        value={stock} disabled={busy} onChange={event=>{setStock(event.target.value);onClear();}}/></label>
      <label>Simulation mode<select value={mode} disabled={busy} onChange={event=>{
        const selected=orderModes.find(item=>item===event.target.value);
        if(selected!==undefined){setMode(selected);onClear();}
      }}>
        <option value="Full">Replay all recorded attempts</option>
        <option value="Selective">Replay a selected window</option>
        <option value="Fault">Inject one registered fault</option>
      </select></label>
      {mode==='Selective'&&<>
        <label>Start after pending attempt<select value={anchor} disabled={busy} onChange={event=>{
          const start=Number(event.target.value);setAnchor(start);if(through<=start)setThrough(start+1);onClear();
        }}>
          {Array.from({length:orderMaxAttempts-1},(_,i)=>i+1).map(n=><option key={n} value={n}>{n}</option>)}
        </select></label>
        <label>End at observed attempt<select value={through} disabled={busy}
          onChange={event=>{setThrough(Number(event.target.value));onClear();}}>
          {Array.from({length:orderMaxAttempts-anchor},(_,i)=>i+anchor+1).map(n=><option key={n} value={n}>{n}</option>)}
        </select></label>
      </>}
      {mode==='Fault'&&<>
        <label>Observed attempt to inject<select value={attempt} disabled={busy}
          onChange={event=>{setAttempt(Number(event.target.value));onClear();}}>
          {Array.from({length:orderMaxAttempts},(_,i)=>i+1).map(n=><option key={n} value={n}>{n}</option>)}
        </select></label>
        <label>Registered fault<select value={kind} disabled={busy} onChange={event=>{
          const selected=orderFaultKinds.find(item=>item===event.target.value);
          if(selected!==undefined){setKind(selected);onClear();}
        }}>
          <option value="PaymentOutage">Fake payment outage</option>
          <option value="PaymentRecovery">Fake payment recovery</option>
          <option value="DuplicateEvent">Duplicate event</option>
        </select></label>
      </>}
      <button type="submit" disabled={busy}>Run isolated simulation</button>
    </form>
    {result&&<>
      <p><strong>{result.mode==='Full'?'Full replay':result.mode==='Selective'?'Selective replay':'Fault simulation'}</strong>
        {' · '}Hypothetical starting stock: {result.assumedStock}</p>
      <p className="policy-help">Order <code>{result.orderId}</code>. Observed values are recorded outcomes for this order;
        simulated values use the chosen assumption, not observed shared stock. Consumption is attributable to this order only.</p>
      <div className="lineage-edges">
        <table>
          <caption>Observed evidence versus simulated outcome</caption>
          <thead><tr><th scope="col">Attempt / observed evidence</th><th scope="col">Observed outcome</th>
            <th scope="col">Simulated outcome</th><th scope="col">Hypothetical stock remaining</th>
            <th scope="col">Simulation note</th></tr></thead>
          <tbody>{result.steps.map(step=><tr key={step.observedEventId}>
            <th scope="row">{step.attempt} <code>{step.observedEventId}</code></th>
            <td>{step.observedState} · {step.observedConsumedUnits} consumed</td>
            <td>{step.simulatedState} · {step.simulatedConsumedUnits} consumed</td>
            <td>{step.simulatedStockAfter}</td>
            <td>{step.skippedAfterTerminal?'Skipped after terminal result':step.duplicateIgnored?'Duplicate ignored':
              step.simulatedState!==step.observedState||step.simulatedConsumedUnits!==step.observedConsumedUnits?
                'Outcome differs':'Same recorded outcome'}</td>
          </tr>)}</tbody>
        </table>
      </div>
    </>}
  </section>;
}
