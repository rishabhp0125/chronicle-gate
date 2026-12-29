import assert from 'node:assert/strict';
import {test} from 'node:test';
import {OperatorClient,operatorDraft,operatorOrigin,parseLineage,parseReview} from '../src/operator.ts';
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

const lineageEdge={edgeId:workspace,sourceId:versionId,sourceKind:'Transformation',
  targetId:reviewId,targetKind:'DerivedOutput',relation:'Derives',confidence:'Observed',evidenceEventId:reviewId};
const neighborhood={root:{nodeId:reviewId,kind:'DerivedOutput'},neighbors:[lineageEdge],truncated:false};

test('lineage parser checks expected root, one-hop edges, evidence and bounds',()=>{
  assert.deepEqual(parseLineage(neighborhood,reviewId),neighborhood);
  assert.deepEqual(parseLineage({...neighborhood,neighbors:[]},reviewId).neighbors,[]);
  const inferred={...lineageEdge,confidence:'Inferred',evidenceEventId:null};
  assert.deepEqual(parseLineage({...neighborhood,neighbors:[inferred]},reviewId).neighbors,[inferred]);
  for(const edge of [{...lineageEdge,rawValue:'must not render'},{...lineageEdge,confidence:'Inferred'},
    {...lineageEdge,evidenceEventId:null},{...lineageEdge,sourceKind:'Internal'},
    {...lineageEdge,targetKind:'Field'},{...lineageEdge,targetId:workspace},{...lineageEdge,sourceId:reviewId}]){
    assert.throws(()=>parseLineage({...neighborhood,neighbors:[edge]},reviewId),/Unexpected operator response/);
  }
  for(const invalid of [{...neighborhood,neighbors:[lineageEdge,lineageEdge]},
    {...neighborhood,neighbors:Array(129).fill(lineageEdge)},{...neighborhood,truncated:true}]){
    assert.throws(()=>parseLineage(invalid,reviewId),/Unexpected operator response/);
  }
  assert.throws(()=>parseLineage(neighborhood,versionId),/Unexpected operator response/);
  const neighbors=Array.from({length:128},(_,i)=>({...lineageEdge,edgeId:workspace.slice(0,-4)+i.toString(16).padStart(4,'0')}));
  assert.equal(parseLineage({...neighborhood,neighbors,truncated:true},reviewId).truncated,true);
});

test('customer read discards the projection and follows the validated root on a fixed GET route',async()=>{
  const signal=new AbortController().signal;
  const calls:string[]=[];
  let discarded=false;
  const request:typeof fetch=async(input,init)=>{
    calls.push(String(input));
    if(calls.length===1)return Response.json({accessToken:token,expiresAt:new Date(600_000).toISOString()},{status:201});
    assert.equal(init?.method,'GET');assert.equal(init?.redirect,'error');assert.equal(init?.credentials,'omit');
    assert.equal(init?.cache,'no-store');assert.equal(init?.referrerPolicy,'no-referrer');assert.equal(init?.signal,signal);
    assert.equal(init?.body,undefined);
    assert.equal(new Headers(init?.headers).get('Authorization'),'Bearer '+token);
    return calls.length===2
      ? new Response(new ReadableStream({cancel(){discarded=true;}}),{headers:{'cg-lineage-root-id':reviewId}})
      : Response.json(neighborhood);
  };
  const c=new OperatorClient('https://api.invalid',workspace,request,()=>0);
  await c.start(proof,signal);
  const root=await c.customerLineageRoot(signal);
  assert.equal(root,reviewId);
  assert.equal(discarded,true);
  assert.deepEqual(await c.lineage(root,signal),neighborhood);
  await assert.rejects(c.lineage('../customer',signal),/valid lineage node UUID/);
  assert.deepEqual(calls.map(url=>new URL(url).pathname),
    ['session','customer','lineage/'+reviewId].map(path=>'/api/workspaces/'+workspace+'/demo/'+path));
});

test('lineage rejects a missing or malformed customer root, opaque failures and oversized bodies',async()=>{
  const signal=new AbortController().signal;
  let next:Response;
  const request:typeof fetch=async(input)=>String(input).endsWith('/session')
    ? Response.json({accessToken:token,expiresAt:new Date(600_000).toISOString()},{status:201}) : next;
  const c=new OperatorClient('https://api.invalid',workspace,request,()=>0);
  await c.start(proof,signal);
  next=new Response('sensitive customer projection');
  await assert.rejects(c.customerLineageRoot(signal),/Customer lineage is unavailable/);
  next=new Response('sensitive customer projection',{headers:{'cg-lineage-root-id':'../../private'}});
  await assert.rejects(c.customerLineageRoot(signal),/Unexpected operator response/);
  next=new Response('sensitive gateway detail',{status:404});
  await assert.rejects(c.lineage(reviewId,signal),{message:'Lineage node unavailable.'});
  next=new Response(' '.repeat(65_536)+JSON.stringify(neighborhood));
  await assert.rejects(c.lineage(reviewId,signal),/Unexpected operator response/);
  c.forget();
  await assert.rejects(c.lineage(reviewId,signal),/session expired/);
});
