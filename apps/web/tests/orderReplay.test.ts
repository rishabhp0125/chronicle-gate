import assert from 'node:assert/strict';
import {test} from 'node:test';
import {OperatorClient, parseOrderSandbox, type OrderSandboxRequest} from '../src/operator.ts';

const workspace='11111111-1111-4111-8111-111111111111';
const orderId='22222222-2222-4222-8222-222222222222';
const eventId='33333333-3333-4333-8333-333333333333';
const eventId2='44444444-4444-4444-8444-444444444444';
const token='synthetic.header.signature';
const proof='a'.repeat(64);
const full={mode:'Full',stock:3} as const;
const selective={mode:'Selective',stock:3,anchor:1,through:2} as const;
const fault={mode:'Fault',stock:3,attempt:1,kind:'PaymentRecovery'} as const;
const duplicate={mode:'Fault',stock:3,attempt:2,kind:'DuplicateEvent'} as const;
const first={attempt:1,observedEventId:eventId,observedState:'Pending',observedConsumedUnits:0,
  simulatedState:'Pending',simulatedConsumedUnits:0,simulatedStockAfter:3,skippedAfterTerminal:false,duplicateIgnored:false};
const second={...first,attempt:2,observedEventId:eventId2,observedState:'Paid',observedConsumedUnits:2,
  simulatedState:'Paid',simulatedConsumedUnits:2,simulatedStockAfter:1};
const normal={orderId,mode:'Full',assumedStock:3,steps:[first,second]};
const windowed={...normal,mode:'Selective',steps:[second]};
const earlyRecovery={...normal,mode:'Fault',steps:[
  {...first,simulatedState:'Paid',simulatedConsumedUnits:2,simulatedStockAfter:1},
  {...second,skippedAfterTerminal:true}]};
const redelivery={...normal,mode:'Fault',steps:[first,{...second,duplicateIgnored:true}]};

test('order sandbox validates precise bounded results for full, selective and registered fault modes',()=>{
  assert.deepEqual(parseOrderSandbox(normal,orderId,full),normal);
  assert.deepEqual(parseOrderSandbox(windowed,orderId,selective),windowed);
  assert.deepEqual(parseOrderSandbox(earlyRecovery,orderId,fault),earlyRecovery);
  assert.deepEqual(parseOrderSandbox(redelivery,orderId,duplicate),redelivery);
  // Explicit zero stock is allowed; only the simulated outcome changes.
  const zero={...normal,assumedStock:0,steps:[{...first,simulatedStockAfter:0},
    {...second,simulatedState:'SoldOut',simulatedConsumedUnits:0,simulatedStockAfter:0}]};
  assert.deepEqual(parseOrderSandbox(zero,orderId,{...full,stock:0}),zero);
});

test('order sandbox rejects mismatched order/mode/assumption, unbounded, invalid, or secret-bearing responses',()=>{
  for(const invalid of [{...normal,orderId:workspace},{...normal,orderId:'../../private'},
    {...normal,mode:'Fault'},{...normal,assumedStock:4},{...normal,extra:'internal'},
    {...normal,steps:[]},{...normal,steps:Array(4).fill(first)},{...normal,steps:[second,first]},
    {...normal,steps:[first,{...second,observedEventId:eventId}]},
    {...normal,steps:[first,{...second,observedEventId:'00000000-0000-0000-0000-000000000000'}]},
    {...normal,steps:[first,{...second,rawPayment:'must not display'}]},
    {...normal,steps:[first,{...second,simulatedState:'Unknown'}]},
    {...normal,steps:[first,{...second,observedConsumedUnits:101}]},
    {...normal,steps:[first,{...second,simulatedConsumedUnits:0}]},
    {...normal,steps:[first,{...second,simulatedStockAfter:2}]},
    {...normal,steps:[first,{...second,skippedAfterTerminal:true}]},
    {...normal,steps:[first,{...second,duplicateIgnored:true}]},
    {...normal,steps:[{...first,observedState:'SoldOut'},second]}]){
    assert.throws(()=>parseOrderSandbox(invalid,orderId,full),/Unexpected operator response/);
  }
  assert.throws(()=>parseOrderSandbox({...windowed,steps:[first]},orderId,selective),/Unexpected operator response/);
  assert.throws(()=>parseOrderSandbox({...earlyRecovery,steps:[earlyRecovery.steps[0]!,{...second,skippedAfterTerminal:false}]},orderId,fault),/Unexpected operator response/);
  assert.throws(()=>parseOrderSandbox({...redelivery,steps:[first,second]},orderId,duplicate),/Unexpected operator response/);
});

test('order sandbox uses exact scoped authorized GET routes and omits credentials, referrer, caching and request body',async()=>{
  const signal=new AbortController().signal;
  const params=['replay?stock=3','replay?stock=3&anchor=1&through=2',
    'fault?stock=3&attempt=1&kind=PaymentRecovery','fault?stock=3&attempt=2&kind=DuplicateEvent'];
  const bodies=[normal,windowed,earlyRecovery,redelivery];
  let calls=0;
  const request:typeof fetch=async(input,init)=>{
    if(String(input).endsWith('/session'))return Response.json({accessToken:token,expiresAt:new Date(600_000).toISOString()},{status:201});
    assert.equal(input,'https://api.invalid/api/workspaces/'+workspace+'/demo/orders/'+orderId+'/'+params[calls]);
    assert.equal(init?.method,'GET');assert.equal(init?.credentials,'omit');assert.equal(init?.redirect,'error');
    assert.equal(init?.cache,'no-store');assert.equal(init?.referrerPolicy,'no-referrer');assert.equal(init?.body,undefined);
    assert.equal(init?.signal,signal);assert.equal(new Headers(init?.headers).get('Authorization'),'Bearer '+token);
    return Response.json(bodies[calls++]);
  };
  const c=new OperatorClient('https://api.invalid',workspace,request,()=>0);
  await c.start(proof,signal);
  for(const [index,mode] of [full,selective,fault,duplicate].entries())
    assert.deepEqual(await c.orderSandbox(orderId,mode,signal),bodies[index]);
  await assert.rejects(c.orderSandbox('../customer',full,signal),/valid synthetic order UUID/);
  for(const input of [{...full,stock:-1},{...full,stock:1001},{...full,stock:NaN},{...full,stock:1.5},
    {...selective,anchor:0},{...selective,through:1},{...selective,through:4},
    {...fault,attempt:0},{...fault,attempt:4},{...fault,kind:'PaymentRecovery&other=1'},
    {...full,mode:'Unknown'}]){
    await assert.rejects(c.orderSandbox(orderId,input as OrderSandboxRequest,signal));
  }
  assert.equal(calls,4);
});

test('order sandbox fails closed on opaque gateway errors, oversized data, cancellation and expiry during read',async()=>{
  let now=0,reads=0,next:Response;
  const request:typeof fetch=async(input)=>String(input).endsWith('/session')
    ? Response.json({accessToken:token,expiresAt:new Date(600_000).toISOString()},{status:201})
    : (reads++,next);
  const c=new OperatorClient('https://api.invalid',workspace,request,()=>now);
  const controller=new AbortController();
  await c.start(proof,controller.signal);
  next=new Response('sensitive foreign order',{status:404});
  await assert.rejects(c.orderSandbox(orderId,full,controller.signal),{message:'Synthetic order unavailable.'});
  next=new Response('private policy detail',{status:403});
  await assert.rejects(c.orderSandbox(orderId,full,controller.signal),{message:'Operator authorization denied.'});
  next=new Response(' '.repeat(8192)+JSON.stringify(normal));
  await assert.rejects(c.orderSandbox(orderId,full,controller.signal),/Unexpected operator response/);
  next=new Response(new ReadableStream({start(stream){
    stream.enqueue(new TextEncoder().encode(JSON.stringify(normal)));stream.close();controller.abort();
  }}));
  await assert.rejects(c.orderSandbox(orderId,full,controller.signal),/could not be confirmed/);
  const signal=new AbortController().signal;
  next=new Response(new ReadableStream({pull(stream){
    now=600_000;stream.enqueue(new TextEncoder().encode(JSON.stringify(normal)));stream.close();
  }}));
  await assert.rejects(c.orderSandbox(orderId,full,signal),/session expired/);
  await assert.rejects(c.orderSandbox(orderId,full,signal),/session expired/);
  assert.equal(reads,5);
});
