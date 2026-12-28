import assert from 'node:assert/strict';
import {test} from 'node:test';
import {OperatorClient,operatorDraft,operatorOrigin,parseReview} from '../src/operator.ts';
import {newRule} from '../src/policyDraft.ts';
const workspace='11111111-1111-4111-8111-111111111111';
const versionId='22222222-2222-4222-8222-222222222222';
const reviewId='33333333-3333-4333-8333-333333333333';
const draft={rules:[{...newRule('allow',versionId),requiredRole:'reader'}]};
const review={reviewId,versionId,generation:0,cases:18,baselineAllowed:0,candidateAllowed:1,changed:1};
const token='synthetic.header.signature';
const proof='a'.repeat(64);
test('only secure trusted origin and fixed workspace routing',()=>{
  assert.equal(operatorOrigin('','https://console.invalid'),'https://console.invalid');
  assert.equal(operatorOrigin('https://api.invalid/','https://console.invalid'),'https://api.invalid');
  for(const origin of ['http://localhost','https://user:x@api.invalid','https://api.invalid/path','https://api.invalid?q=1','javascript:alert(1)'])
    assert.throws(()=>operatorOrigin(origin,'https://console.invalid'));
  assert.throws(()=>operatorOrigin('https://api.invalid','http://console.invalid'));
  assert.throws(()=>new OperatorClient('https://api.invalid','../../private'));
});
test('operator mapper refuses incompatible local selectors and unknown response fields',()=>{
  assert.deepEqual(operatorDraft(draft),{rules:[{effect:'allow',role:'reader',scope:'actor-owned',fields:['name'],maskedFields:[]}]});
  for(const bad of [{...draft.rules[0]!,requiredRole:'support'},{...draft.rules[0]!,fields:['internal-note']},{...draft.rules[0]!,requiredPurpose:'other'}])
    assert.throws(()=>operatorDraft({rules:[bad]}));
  assert.deepEqual(parseReview(review,versionId),review);
  for(const bad of [{...review,candidateAllowed:19},{...review,changed:0},{...review,extra:'x'},{...review,versionId:workspace}])
    assert.throws(()=>parseReview(bad,versionId));
});
test('fixed POST workflow uses auth headers only; explicit activate and revoke',async()=>{
  const clock=()=>Date.parse('2026-12-28T00:00:00Z');
  const signal=new AbortController().signal;
  const actions=['session','policy/drafts','policy/simulate','policy/activate','session/revoke'];
  const bodies=[undefined,operatorDraft(draft),{versionId},{reviewId},undefined];
  const responses=[Response.json({accessToken:token,expiresAt:new Date(clock()+600_000).toISOString()},{status:201}),
    Response.json({versionId},{status:201}),Response.json(review),new Response(null,{status:204}),new Response(null,{status:204})];
  let n=0;
  const request:typeof fetch=async(input,init)=>{
    assert.equal(input,'https://api.invalid/api/workspaces/'+workspace+'/demo/'+actions[n]);
    assert.equal(init?.method,'POST');assert.equal(init?.redirect,'error');assert.equal(init?.credentials,'omit');
    assert.equal(init?.cache,'no-store');assert.equal(init?.referrerPolicy,'no-referrer');assert.equal(init?.signal,signal);
    assert.equal(new Headers(init?.headers).get('Authorization'),n===0?'ChronicleGateDemo '+proof:'Bearer '+token);
    assert.equal(init?.body,bodies[n]===undefined?undefined:JSON.stringify(bodies[n]));
    return responses[n++]!;
  };
  const c=new OperatorClient('https://api.invalid',workspace,request,clock);
  await c.start(proof,signal);assert.equal(await c.save(draft,signal),versionId);
  assert.deepEqual(await c.simulate(versionId,signal),review);await c.activate(reviewId,signal);
  await c.revoke(signal);assert.equal(n,5);
  await assert.rejects(c.save(draft,signal),/expired/);assert.equal(n,5);
});
test('failed revoke and expired session erase local authorization; errors do not disclose body',async()=>{
  let now=0; const signal=new AbortController().signal;
  const request:typeof fetch=async(input)=> String(input).endsWith('/session')
    ? Response.json({accessToken:token,expiresAt:new Date(now+600_000).toISOString()},{status:201})
    : new Response('private detail',{status:503});
  const c=new OperatorClient('https://api.invalid',workspace,request,()=>now);
  await c.start(proof,signal);
  await assert.rejects(c.revoke(signal),/did not accept/);
  await assert.rejects(c.save(draft,signal),/expired/);
  await c.start(proof,signal);
  now=600_000;await assert.rejects(c.save(draft,signal),/expired/);
});
