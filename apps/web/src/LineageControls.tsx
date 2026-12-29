import React from 'react';
import { type LineageNeighborhood } from './operator.ts';

export function LineageControls({busy,graph,nodeId,onNodeId,onOpen,onCustomer}:{
  busy:boolean;graph:LineageNeighborhood|null;nodeId:string;onNodeId:(id:string)=>void;
  onOpen:(id:string)=>void;onCustomer:()=>void;
}){
  return <section className="operator-review lineage" aria-labelledby="lineage-heading" aria-busy={busy}>
    <h3 id="lineage-heading">Lineage</h3>
    <p className="policy-help">Read a synthetic customer to open its projection lineage, or open a node by UUID.</p>
    <button type="button" disabled={busy} onClick={onCustomer}>Read customer and open lineage</button>
    <form className="operator-form" onSubmit={event=>{event.preventDefault();onOpen(nodeId.trim());}}>
      <label>Lineage node UUID<input required maxLength={36} autoComplete="off" spellCheck={false}
        value={nodeId} disabled={busy} onChange={event=>onNodeId(event.target.value)}/></label>
      <button type="submit" disabled={busy}>Open node</button>
    </form>
    {graph&&<>
      <p><strong>{graph.root.kind}</strong> <code>{graph.root.nodeId}</code></p>
      {graph.truncated&&<p role="status">Showing the first {graph.neighbors.length} edges. More edges exist.</p>}
      {graph.neighbors.length===0?<p>No adjacent edges.</p>:<>
        <p className="policy-help">One hop from the current node. Open an adjacent node to follow its edges.</p>
        <div className="lineage-edges">
          <table>
            <caption>Adjacent lineage edges</caption>
            <thead><tr><th scope="col">Direction</th><th scope="col">Relation</th><th scope="col">Adjacent node</th>
              <th scope="col">Confidence</th><th scope="col">Evidence event</th></tr></thead>
            <tbody>{graph.neighbors.map(edge=>{
              const outgoing=edge.sourceId===graph.root.nodeId;
              const adjacentId=outgoing?edge.targetId:edge.sourceId;
              const adjacentKind=outgoing?edge.targetKind:edge.sourceKind;
              return <tr key={edge.edgeId}>
                <td>{outgoing?'Outgoing':'Incoming'}</td>
                <td>{edge.relation}</td>
                <td><button type="button" className="lineage-node" disabled={busy} onClick={()=>onOpen(adjacentId)}>
                  {adjacentKind} <code>{adjacentId}</code></button></td>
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
