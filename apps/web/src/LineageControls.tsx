import React, { useState } from 'react';
import { lineageDepths, lineageEdgeLimit, type LineageNeighborhood, type LineageTraversal } from './operator.ts';

export function LineageControls({busy,graph,nodeId,onNodeId,onOpen,onCustomer}:{
  busy:boolean;graph:LineageNeighborhood|null;nodeId:string;onNodeId:(id:string)=>void;
  onOpen:(id:string,traversal?:LineageTraversal)=>void;onCustomer:(traversal?:LineageTraversal)=>void;
}){
  const [direction,setDirection]=useState<'both'|LineageTraversal['direction']>('both');
  const [depth,setDepth]=useState<LineageTraversal['depth']>(1);
  const traversal=direction==='both'?undefined:{direction,depth};
  const graphTraversal=graph?.direction===undefined?undefined:{direction:graph.direction,depth:graph.depth};
  function nodeLink(id:string,kind:string){
    if(id===graph?.root.nodeId)return <>{kind} <code>{id}</code></>;
    return <button type="button" className="lineage-node" disabled={busy} onClick={()=>onOpen(id,graphTraversal)}>
      {kind} <code>{id}</code></button>;
  }

  return <section className="operator-review lineage" aria-labelledby="lineage-heading" aria-busy={busy}>
    <h3 id="lineage-heading">Lineage</h3>
    <p className="policy-help">Read a synthetic customer to open its projection lineage, or open a node by UUID.</p>
    <form className="operator-form" onSubmit={event=>{event.preventDefault();onOpen(nodeId.trim(),traversal);}}>
      <label>Direction{' '}
        <select value={direction} disabled={busy} onChange={event=>{
          const selected=event.target.value;
          setDirection(selected==='upstream'||selected==='downstream'?selected:'both');
        }}>
          <option value="both">Both directions (one hop)</option>
          <option value="upstream">Upstream</option>
          <option value="downstream">Downstream</option>
        </select>
      </label>
      <label>Maximum depth{' '}
        <select value={depth} disabled={busy||direction==='both'} onChange={event=>{
          const selected=lineageDepths.find(hop=>String(hop)===event.target.value);
          if(selected!==undefined)setDepth(selected);
        }}>
          {lineageDepths.map(hop=><option key={hop} value={hop}>{hop} {hop===1?'hop':'hops'}</option>)}
        </select>
      </label>
      <label>Lineage node UUID<input required maxLength={36} autoComplete="off" spellCheck={false}
        value={nodeId} disabled={busy} onChange={event=>onNodeId(event.target.value)}/></label>
      <button type="submit" disabled={busy}>Open node</button>
      <button type="button" disabled={busy} onClick={()=>onCustomer(traversal)}>Read customer and open lineage</button>
    </form>
    {graph&&<>
      <p><strong>{graph.root.kind}</strong> <code>{graph.root.nodeId}</code></p>
      {graphTraversal&&<p className="policy-help">
        {graphTraversal.direction==='upstream'?'Upstream':'Downstream'} exploration · up to {graphTraversal.depth}
        {' '}{graphTraversal.depth===1?'hop':'hops'} · {graph.neighbors.length} edges shown (limit {lineageEdgeLimit})
      </p>}
      {graph.truncated&&<p role="status">{graphTraversal
        ? `Reached the ${lineageEdgeLimit}-edge limit. Additional edges within the requested depth were omitted.`
        : `Showing the first ${graph.neighbors.length} edges. More edges exist.`}</p>}
      {graph.neighbors.length===0?<p>{graphTraversal?'No edges within this direction and depth.':'No adjacent edges.'}</p>:<>
        <p className="policy-help">
          {graphTraversal?'Open an endpoint to explore from that node.':'One hop from the current node. Open an adjacent node to follow its edges.'}
          {' '}Observed edges cite an evidence event. Inferred edges indicate possible relationships.
        </p>
        <div className="lineage-edges">
          <table>
            <caption>{graphTraversal?'Directional lineage edges':'Adjacent lineage edges'}</caption>
            <thead><tr><th scope="col">{graphTraversal?'Source node':'Direction'}</th>
              <th scope="col">Relation</th><th scope="col">{graphTraversal?'Target node':'Adjacent node'}</th>
              <th scope="col">Confidence</th><th scope="col">Evidence event</th></tr></thead>
            <tbody>{graph.neighbors.map(edge=>{
              const outgoing=edge.sourceId===graph.root.nodeId;
              return <tr key={edge.edgeId}>
                <td>{graphTraversal?nodeLink(edge.sourceId,edge.sourceKind):outgoing?'Outgoing':'Incoming'}</td>
                <td>{edge.relation}</td>
                <td>{graphTraversal||outgoing?nodeLink(edge.targetId,edge.targetKind):nodeLink(edge.sourceId,edge.sourceKind)}</td>
                <td>{edge.confidence}</td>
                <td>{edge.evidenceEventId?<code>{edge.evidenceEventId}</code>:'None'}</td>
              </tr>;
            })}</tbody>
          </table>
        </div>
      </>}
    </>}
  </section>;
}
