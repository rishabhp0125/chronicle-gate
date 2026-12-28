import React, { useState } from 'react';
import { OperatorControls } from './OperatorControls.tsx';
import { type DraftRule, type PolicyDraft, type RuleEffect, type RowScope, MAX_RULES, MAX_DRAFT_CHARS, formatDraft, parseDraft, validateDraft, newRule } from './policyDraft.ts';

function validation(draft: PolicyDraft): string | null {
  try { validateDraft(draft); return null; }
  catch (e) { return e instanceof Error ? e.message : 'Invalid draft.'; }
}
const list = (text: string) => text === '' ? [] : text.split(',').map(x => x.trim());

function serverReadyRule(effect: RuleEffect, ruleId: string): DraftRule {
  const rule=newRule(effect,ruleId);
  return import.meta.env.VITE_ENABLE_PRIVATE_OPERATOR==='true'
    ? {...rule,requiredRole:effect==='allow'?'reader':null,requiredPurpose:'support'} : rule;
}

export function PolicyEditor() {
  const [draft, setDraft] = useState<PolicyDraft>({rules:[]});
  const [json, setJson] = useState(formatDraft({rules:[]}));
  const [dirty, setDirty] = useState(false);
  const [error, setError] = useState<string|null>(null);
  const update = (next: PolicyDraft) => { setDraft(next); setJson(formatDraft(next)); setDirty(false); setError(null); };
  const replace = (index: number, patch: Partial<DraftRule>) =>
    update({rules:draft.rules.map((rule,i) => i===index ? {...rule,...patch} : rule)});
  const add = (effect: RuleEffect) => {
    if (draft.rules.length >= MAX_RULES) return;
    if (!globalThis.crypto?.randomUUID) { setError('Secure browser context is required to create a rule ID.'); return; }
    update({rules:[...draft.rules,serverReadyRule(effect,globalThis.crypto.randomUUID())]});
  };
  const apply = () => {
    try { update(parseDraft(json)); } catch (e) { setError(e instanceof Error ? e.message : 'Invalid JSON.'); }
  };
  const invalid = validation(draft);
  return <section className="card policy-card" id="policies" aria-labelledby="policy-heading">
    <div className="card-heading"><div><h2 id="policy-heading">Policy draft editor</h2>
      <p className="policy-help">Edit rules locally. Private operator actions, if enabled, require explicit save, simulation and activation.</p></div></div>
    <div className="policy-layout">
      <div className="policy-visual">
        <div className="policy-actions"><button type="button" disabled={dirty||draft.rules.length>=MAX_RULES} onClick={()=>add('allow')}>Add allow</button>
          <button type="button" disabled={dirty||draft.rules.length>=MAX_RULES} onClick={()=>add('deny')}>Add deny</button></div>
        {draft.rules.length===0 && <p className="policy-help">No rules. Default deny.</p>}
        <fieldset disabled={dirty} className="policy-rules">
        {draft.rules.map((r,i)=><div className="policy-rule" key={r.ruleId}>
          <div className="policy-rule-title"><strong>Rule {i+1}</strong><button type="button" onClick={()=>update({rules:draft.rules.filter((_,n)=>n!==i)})}>Remove</button></div>
          <div className="policy-inputs">
            <label>Effect<select value={r.effect} onChange={e=>replace(i,{effect:e.target.value as RuleEffect,fields:[],maskedFields:[]})}><option value="allow">Allow</option><option value="deny">Deny</option></select></label>
            <label>Row scope<select value={r.scope} onChange={e=>replace(i,{scope:e.target.value as RowScope})}><option value="workspace">Workspace</option><option value="actorOwned">Actor owned</option></select></label>
            <label>Resource<input maxLength={64} value={r.resource} onChange={e=>replace(i,{resource:e.target.value})}/></label>
            <label>Action<input maxLength={64} value={r.action} onChange={e=>replace(i,{action:e.target.value})}/></label>
            <label>Required role<input maxLength={64} value={r.requiredRole??''} onChange={e=>replace(i,{requiredRole:e.target.value||null})}/></label>
            <label>Required purpose<input maxLength={64} value={r.requiredPurpose??''} onChange={e=>replace(i,{requiredPurpose:e.target.value||null})}/></label>
            {r.effect==='allow' && <><label>Visible fields (comma separated)<input maxLength={4160} value={r.fields.join(',')} onChange={e=>replace(i,{fields:list(e.target.value)})}/></label>
            <label>Masked fields (comma separated)<input maxLength={4160} value={r.maskedFields.join(',')} onChange={e=>replace(i,{maskedFields:list(e.target.value)})}/></label></>}
          </div>
        </div>)}
        </fieldset>
      </div>
      <div className="policy-source"><label htmlFor="draft-json">Declarative draft (JSON)</label>
        <textarea id="draft-json" maxLength={MAX_DRAFT_CHARS} value={json} onChange={e=>{setJson(e.target.value);setDirty(true);setError(null);}} spellCheck={false}/>
        <div className="policy-actions"><button type="button" disabled={!dirty} onClick={apply}>Apply JSON</button>
          <button type="button" disabled={!dirty} onClick={()=>update(draft)}>Discard JSON edits</button></div>
        {dirty && <p className="policy-help">Apply or discard JSON changes to resume visual editing.</p>}
        {error && <p className="policy-validation" role="alert">{error}</p>}
        {invalid && <p className="policy-validation" role="alert">{invalid}</p>}
        {!invalid&&!dirty&&!error&&<p className="policy-help" role="status">Draft structure valid. Server review is still required.</p>}
      </div>
    </div>
    <OperatorControls draft={draft} dirty={dirty}/>
  </section>;
}
