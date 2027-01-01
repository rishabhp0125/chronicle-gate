import { type PolicyDraft, validateDraft } from './policyDraft.ts';

function id(value: unknown): value is string {
  return typeof value === 'string' && /^[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(value) &&
    value !== '00000000-0000-0000-0000-000000000000';
}
function object(value: unknown, keys: string[]): Record<string, unknown> {
  if (typeof value !== 'object' || value === null || Array.isArray(value) ||
      Object.keys(value).length !== keys.length || !keys.every(k=>Object.hasOwn(value,k)))
    throw new Error('Unexpected operator response.');
  return value as Record<string, unknown>;
}
function httpsOrigin(input: string): string {
  let url: URL;
  try { url = new URL(input); } catch { throw new Error('Operator console requires a valid HTTPS origin.'); }
  if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' || url.search || url.hash)
    throw new Error('Operator console requires a valid HTTPS origin.');
  return url.origin;
}
export function operatorOrigin(configured: string, page: string): string {
  const securePage = httpsOrigin(page);
  return configured.trim() ? httpsOrigin(configured.trim()) : securePage;
}
export type GatewayRule = {
  effect: 'allow' | 'deny'; role: 'reader' | 'policy-admin' | null;
  scope: 'workspace' | 'actor-owned'; fields: string[]; maskedFields: string[];
};
export function operatorDraft(draft: PolicyDraft): {rules: GatewayRule[]} {
  const clean = validateDraft(draft);
  if (clean.rules.length > 32) throw new Error('Operator gateway accepts at most 32 rules.');
  return {rules: clean.rules.map((r,i): GatewayRule => {
    if (r.resource !== 'customer' || r.action !== 'read' || r.requiredPurpose !== 'support' ||
        (r.requiredRole !== null && r.requiredRole !== 'reader' && r.requiredRole !== 'policy-admin') ||
        [...r.fields,...r.maskedFields].some(f=>f!=='name'&&f!=='email'))
      throw new Error('Rule '+(i+1)+': operator gateway requires customer/read/support, approved roles, name/email fields.');
    return {effect:r.effect,role:r.requiredRole,scope:r.scope==='workspace'?'workspace':'actor-owned',
      fields:r.fields,maskedFields:r.maskedFields};
  })};
}
export type PolicyReview = {
  reviewId: string; versionId: string; generation: number; cases: number;
  baselineAllowed: number; candidateAllowed: number; changed: number;
};
export function parseReview(value: unknown, expectedVersion: string): PolicyReview {
  const {reviewId,versionId,generation,cases,baselineAllowed,candidateAllowed,changed} =
    object(value,['reviewId','versionId','generation','cases','baselineAllowed','candidateAllowed','changed']);
  const int = (x: unknown): x is number => typeof x==='number' && Number.isSafeInteger(x) && x>=0;
  if (!id(reviewId)||!id(versionId)||versionId.toLowerCase()!==expectedVersion.toLowerCase()||
      !int(generation)||!int(cases)||cases<1||cases>64||!int(baselineAllowed)||baselineAllowed>cases||
      !int(candidateAllowed)||candidateAllowed>cases||!int(changed)||changed>cases||
      Math.abs(baselineAllowed-candidateAllowed)>changed)
    throw new Error('Unexpected operator response.');
  return {reviewId,versionId,generation,cases,baselineAllowed,candidateAllowed,changed};
}
const lineageKinds = ['Source','Dataset','LogicalRecord','Field','Transformation','Destination','DerivedOutput'] as const;
const lineageRelations = ['Contains','Reads','Transforms','Writes','Derives'] as const;
const lineageDirections = ['upstream','downstream'] as const;
export const lineageDepths = [1,2,3,4] as const;
export const lineageEdgeLimit = 128;
const lineageByteLimit = 65_536;
type LineageKind = typeof lineageKinds[number];
type LineageRelation = typeof lineageRelations[number];
type LineageNode = {nodeId:string;kind:LineageKind};
type LineageEdge = {
  edgeId:string;sourceId:string;sourceKind:LineageKind;targetId:string;targetKind:LineageKind;
  relation:LineageRelation;confidence:'Observed'|'Inferred';evidenceEventId:string|null;
};
export type LineageTraversal = {direction:typeof lineageDirections[number];depth:typeof lineageDepths[number]};
export type LineageNeighborhood = {root:LineageNode;neighbors:LineageEdge[];truncated:boolean} &
  (LineageTraversal|{direction?:never;depth?:never});

function member<T extends string>(values:readonly T[],value:unknown):value is T {
  return values.some(item=>item===value);
}
function validTraversal(traversal:LineageTraversal):boolean {
  return lineageDirections.includes(traversal.direction)&&lineageDepths.includes(traversal.depth);
}

function reachableLineage(edges:LineageEdge[],rootId:string,traversal:LineageTraversal):boolean {
  let frontier=new Set([rootId]);
  const reached=new Set(frontier);
  let edgeCount=0;
  for(let hop=0;hop<traversal.depth&&frontier.size>0;hop++){
    const next=new Set<string>();
    for(const edge of edges){
      const from=traversal.direction==='downstream'?edge.sourceId:edge.targetId;
      const to=traversal.direction==='downstream'?edge.targetId:edge.sourceId;
      if(!frontier.has(from))continue;
      edgeCount++;
      if(!reached.has(to)){
        reached.add(to);
        next.add(to);
      }
    }
    frontier=next;
  }
  return edgeCount===edges.length;
}

export function parseLineage(value:unknown,expectedNode:string,traversal?:LineageTraversal):LineageNeighborhood {
  const keys=['root','neighbors','truncated'];
  if(traversal)keys.push('direction','depth');
  const {root,neighbors,truncated,direction,depth}=object(value,keys);
  const {nodeId,kind}=object(root,['nodeId','kind']);
  if(!id(nodeId)||nodeId.toLowerCase()!==expectedNode.toLowerCase()||!member(lineageKinds,kind)||
      !Array.isArray(neighbors)||neighbors.length>lineageEdgeLimit||typeof truncated!=='boolean'||
      (truncated&&neighbors.length!==lineageEdgeLimit)||
      (traversal&&(!validTraversal(traversal)||direction!==traversal.direction||depth!==traversal.depth)))
    throw new Error('Unexpected operator response.');
  const rootId=nodeId.toLowerCase();
  const kinds=new Map<string,LineageKind>([[rootId,kind]]);
  const edgeIds=new Set<string>();
  const edges=neighbors.map((value):LineageEdge=>{
    const {edgeId,sourceId,sourceKind,targetId,targetKind,relation,confidence,evidenceEventId}=
      object(value,['edgeId','sourceId','sourceKind','targetId','targetKind','relation','confidence','evidenceEventId']);
    if(!id(edgeId)||!id(sourceId)||!id(targetId)||!member(lineageKinds,sourceKind)||
        !member(lineageKinds,targetKind)||!member(lineageRelations,relation)||
        (confidence!=='Observed'&&confidence!=='Inferred')||
        (confidence==='Observed'?!id(evidenceEventId):evidenceEventId!==null))
      throw new Error('Unexpected operator response.');
    const edge=edgeId.toLowerCase(),source=sourceId.toLowerCase(),target=targetId.toLowerCase();
    if(source===target||(!traversal&&source!==rootId&&target!==rootId)||edgeIds.has(edge)||
        (kinds.has(source)&&kinds.get(source)!==sourceKind)||(kinds.has(target)&&kinds.get(target)!==targetKind))
      throw new Error('Unexpected operator response.');
    edgeIds.add(edge);kinds.set(source,sourceKind);kinds.set(target,targetKind);
    return {edgeId:edge,sourceId:source,sourceKind,targetId:target,targetKind,relation,confidence,
      evidenceEventId:typeof evidenceEventId==='string'?evidenceEventId.toLowerCase():null};
  });
  const neighborhood={root:{nodeId:rootId,kind},neighbors:edges,truncated};
  if(!traversal)return neighborhood;
  if(!reachableLineage(edges,rootId,traversal))throw new Error('Unexpected operator response.');
  return {...neighborhood,direction:traversal.direction,depth:traversal.depth};
}

export const orderModes = ['Full','Selective','Fault'] as const;
export const orderFaultKinds = ['PaymentOutage','PaymentRecovery','DuplicateEvent'] as const;
const orderStates = ['Pending','Paid','SoldOut','Exhausted'] as const;
export const orderMaxStock = 1000;
export const orderMaxAttempts = 3;
const orderMaxQuantity = 100;
const orderByteLimit = 8192;
export type OrderSandboxRequest =
  {mode:'Full';stock:number} |
  {mode:'Selective';stock:number;anchor:number;through:number} |
  {mode:'Fault';stock:number;attempt:number;kind:typeof orderFaultKinds[number]};
type OrderState = typeof orderStates[number];
export type OrderSandboxStep = {
  attempt:number;observedEventId:string;observedState:OrderState;observedConsumedUnits:number;
  simulatedState:OrderState;simulatedConsumedUnits:number;simulatedStockAfter:number;
  skippedAfterTerminal:boolean;duplicateIgnored:boolean;
};
export type OrderSandboxResult = {
  orderId:string;mode:typeof orderModes[number];assumedStock:number;steps:OrderSandboxStep[];
};
function boundedInt(value:unknown,min:number,max:number):value is number {
  return typeof value==='number'&&Number.isInteger(value)&&value>=min&&value<=max;
}
function orderPath(orderId:string, request:OrderSandboxRequest):string {
  if(!id(orderId))throw new Error('Enter a valid synthetic order UUID.');
  if(!boundedInt(request.stock,0,orderMaxStock))throw new Error('Enter hypothetical stock from 0 to 1000.');
  const query=new URLSearchParams({stock:String(request.stock)});
  if(request.mode==='Selective'){
    if(!boundedInt(request.anchor,1,orderMaxAttempts-1)||
      !boundedInt(request.through,request.anchor+1,orderMaxAttempts))
      throw new Error('Choose a non-empty replay window after an observed pending attempt.');
    query.set('anchor',String(request.anchor));query.set('through',String(request.through));
  }else if(request.mode==='Fault'){
    if(!boundedInt(request.attempt,1,orderMaxAttempts)||!member(orderFaultKinds,request.kind))
      throw new Error('Choose a supported fault and an observed attempt from 1 to 3.');
    query.set('attempt',String(request.attempt));query.set('kind',request.kind);
  }else if(request.mode!=='Full')throw new Error('Choose a supported simulation mode.');
  return 'orders/'+orderId.toLowerCase()+(request.mode==='Fault'?'/fault?':'/replay?')+query;
}
export function parseOrderSandbox(value:unknown,expectedOrder:string,request:OrderSandboxRequest):OrderSandboxResult {
  orderPath(expectedOrder,request);
  const {orderId,mode,assumedStock,steps}=object(value,['orderId','mode','assumedStock','steps']);
  if(!id(orderId)||orderId.toLowerCase()!==expectedOrder.toLowerCase()||mode!==request.mode||
    assumedStock!==request.stock||!Array.isArray(steps)||steps.length<1||steps.length>orderMaxAttempts||
    (request.mode==='Selective'&&steps.length!==request.through-request.anchor)||
    (request.mode==='Fault'&&request.attempt>steps.length))
    throw new Error('Unexpected operator response.');
  const evidence=new Set<string>();
  let previous:OrderSandboxStep|undefined;
  const start=request.mode==='Selective'?request.anchor+1:1;
  const verified=steps.map((raw,index):OrderSandboxStep=>{
    const {attempt,observedEventId,observedState,observedConsumedUnits,simulatedState,simulatedConsumedUnits,
      simulatedStockAfter,skippedAfterTerminal,duplicateIgnored}=object(raw,['attempt','observedEventId','observedState',
      'observedConsumedUnits','simulatedState','simulatedConsumedUnits','simulatedStockAfter',
      'skippedAfterTerminal','duplicateIgnored']);
    if(!boundedInt(attempt,1,orderMaxAttempts)||attempt!==start+index||!id(observedEventId)||!member(orderStates,observedState)||!member(orderStates,simulatedState)||
      !boundedInt(observedConsumedUnits,0,orderMaxQuantity)||!boundedInt(simulatedConsumedUnits,0,orderMaxQuantity)||
      !boundedInt(simulatedStockAfter,0,request.stock)||typeof skippedAfterTerminal!=='boolean'||typeof duplicateIgnored!=='boolean'||
      evidence.has(observedEventId.toLowerCase())||(observedState==='Paid')!==(observedConsumedUnits>0)||
      (simulatedState==='Paid')!==(simulatedConsumedUnits>0)||previous&&previous.observedState!=='Pending'||
      (observedState==='Pending'&&attempt===orderMaxAttempts)||(observedState==='Exhausted'&&attempt!==orderMaxAttempts))
      throw new Error('Unexpected operator response.');
    const terminal=previous!==undefined&&previous.simulatedState!=='Pending';
    if(skippedAfterTerminal!==terminal||(terminal&&request.mode!=='Fault')||
      (terminal&&(simulatedState!==previous?.simulatedState||simulatedConsumedUnits!==previous?.simulatedConsumedUnits))||
      (!terminal&&((simulatedState==='Pending'&&attempt===orderMaxAttempts)||(simulatedState==='Exhausted'&&attempt!==orderMaxAttempts)))||
      simulatedStockAfter!==request.stock-simulatedConsumedUnits||
      duplicateIgnored!==(request.mode==='Fault'&&request.kind==='DuplicateEvent'&&request.attempt===attempt&&!terminal))
      throw new Error('Unexpected operator response.');
    evidence.add(observedEventId.toLowerCase());
    previous={attempt,observedEventId:observedEventId.toLowerCase(),observedState,observedConsumedUnits,
      simulatedState,simulatedConsumedUnits,simulatedStockAfter,skippedAfterTerminal,duplicateIgnored};
    return previous;
  });
  return {orderId:orderId.toLowerCase(),mode:request.mode,assumedStock:request.stock,steps:verified};
}

async function readBoundedBody(response:Response,byteLimit:number):Promise<unknown> {
  const reader=response.body?.getReader();
  if(!reader)throw new Error('Unexpected operator response.');
  const decoder=new TextDecoder('utf-8',{fatal:true});
  let size=0,body='';
  try{
    for(;;){
      const {done,value}=await reader.read();
      if(done)break;
      size+=value.byteLength;
      if(size>byteLimit)throw new Error('Response limit exceeded.');
      body+=decoder.decode(value,{stream:true});
    }
    return JSON.parse(body+decoder.decode()) as unknown;
  }catch{
    void reader.cancel().catch(()=>{});
    throw new Error('Unexpected operator response.');
  }finally{reader.releaseLock();}
}

export class OperatorGatewayError extends Error {
  readonly status: number;
  constructor(status: number, missing = 'Lineage node unavailable.') {
    super(status===401||status===403?'Operator authorization denied.':
      status===409?'The review or draft is stale or unavailable. Review again.':
      status===404?missing:
      status===429?'Operator request limit reached. Try later.':'Operator gateway did not accept the request.');
    this.status=status;
  }
}
export class OperatorClient {
  #token = '';
  #expiry = 0;
  readonly #prefix: string;
  readonly #request: typeof fetch;
  readonly #clock: ()=>number;

  constructor(origin: string, workspace: string, request: typeof fetch=(input,init)=>globalThis.fetch(input,init), clock=Date.now) {
    if (!id(workspace)) throw new Error('Enter the configured workspace UUID.');
    this.#prefix=httpsOrigin(origin)+'/api/workspaces/'+workspace.toLowerCase()+'/demo/';
    this.#request=request;
    this.#clock=clock;
  }
  forget(){this.#token='';this.#expiry=0;}
  async #get(path:string,signal:AbortSignal):Promise<Response>{
    const authorization=this.#bearer();
    let response:Response;
    try{
      response=await this.#request(this.#prefix+path,{
        method:'GET',headers:{Accept:'application/json',Authorization:authorization},
        credentials:'omit',redirect:'error',cache:'no-store',referrerPolicy:'no-referrer',signal,
      });
    }catch{throw new Error('Operator request could not be confirmed.');}
    if(signal.aborted||response.status!==200){
      void response.body?.cancel().catch(()=>{});
      if(signal.aborted)throw new Error('Operator request could not be confirmed.');
      throw new OperatorGatewayError(response.status);
    }
    return response;
  }
  async customerLineageRoot(signal:AbortSignal):Promise<string>{
    const response=await this.#get('customer',signal);
    void response.body?.cancel().catch(()=>{});
    const root=response.headers.get('cg-lineage-root-id');
    if(root===null)throw new Error('Customer lineage is unavailable. Confirm capture and header visibility.');
    if(!id(root))throw new Error('Unexpected operator response.');
    return root.toLowerCase();
  }
  async lineage(nodeId:string,signal:AbortSignal,traversal?:LineageTraversal):Promise<LineageNeighborhood>{
    if(!id(nodeId))throw new Error('Enter a valid lineage node UUID.');
    const root=nodeId.toLowerCase();
    if(traversal&&!validTraversal(traversal))throw new Error('Choose a lineage direction and a depth from 1 to 4.');
    const query=traversal?'?'+new URLSearchParams({direction:traversal.direction,depth:String(traversal.depth)}):'';
    const response=await this.#get('lineage/'+root+query,signal);
    const value=await readBoundedBody(response,lineageByteLimit);
    if(signal.aborted)throw new Error('Operator request could not be confirmed.');
    return parseLineage(value,root,traversal);
  }
  async orderSandbox(orderId:string,request:OrderSandboxRequest,signal:AbortSignal):Promise<OrderSandboxResult>{
    const path=orderPath(orderId,request);
    let response:Response;
    try{response=await this.#get(path,signal);}
    catch(error){
      if(error instanceof OperatorGatewayError&&error.status===404)throw new OperatorGatewayError(404,'Synthetic order unavailable.');
      throw error;
    }
    const value=await readBoundedBody(response,orderByteLimit);
    if(signal.aborted)throw new Error('Operator request could not be confirmed.');
    this.#bearer(); // Do not return private evidence once the in-memory session has expired or been forgotten.
    return parseOrderSandbox(value,orderId,request);
  }
  async #post(path:'session'|'session/revoke'|'policy/drafts'|'policy/simulate'|'policy/activate',
      authorization:string, expected:number, signal:AbortSignal, body?:object):Promise<unknown>{
    let response:Response;
    try {
      response=await this.#request(this.#prefix+path,{
        method:'POST',headers:{Accept:'application/json',Authorization:authorization,...(body?{'Content-Type':'application/json'}:{})},
        body:body?JSON.stringify(body):undefined,credentials:'omit',redirect:'error',cache:'no-store',
        referrerPolicy:'no-referrer',signal,
      });
    } catch { throw new Error('Operator request could not be confirmed.'); }
    if(signal.aborted)throw new Error('Operator request could not be confirmed.');
    if(response.status!==expected)throw new OperatorGatewayError(response.status);
    if(expected===204)return;
    let value:unknown;
    try{value=await response.json();}catch{throw new Error('Unexpected operator response.');}
    if(signal.aborted)throw new Error('Operator request could not be confirmed.');
    return value;
  }
  async start(bootstrap:string,signal:AbortSignal):Promise<number>{
    this.forget();
    if(!/^[a-f0-9]{64}$/i.test(bootstrap))throw new Error('Enter the 64-hex-character operator bootstrap.');
    const {accessToken,expiresAt}=object(await this.#post('session','ChronicleGateDemo '+bootstrap,201,signal),['accessToken','expiresAt']);
    const expiry=typeof expiresAt==='string'?Date.parse(expiresAt):NaN;
    const now=this.#clock();
    if(typeof accessToken!=='string'||accessToken.length>8193||!/^[a-z0-9_-]+\.[a-z0-9_-]+\.[a-z0-9_-]+$/i.test(accessToken)||
      !Number.isFinite(expiry)||expiry<=now||expiry>now+660_000)throw new Error('Unexpected operator response.');
    this.#token=accessToken;this.#expiry=expiry;
    return expiry;
  }
  #bearer():string{
    if(!this.#token||this.#clock()>=this.#expiry){this.forget();throw new Error('Operator session expired. Start a new session.');}
    return 'Bearer '+this.#token;
  }
  async save(draft:PolicyDraft,signal:AbortSignal):Promise<string>{
    const {versionId}=object(await this.#post('policy/drafts',this.#bearer(),201,signal,operatorDraft(draft)),['versionId']);
    if(!id(versionId))throw new Error('Unexpected operator response.');
    return versionId;
  }
  async simulate(versionId:string,signal:AbortSignal):Promise<PolicyReview>{
    if(!id(versionId))throw new Error('A saved policy version is required.');
    return parseReview(await this.#post('policy/simulate',this.#bearer(),200,signal,{versionId}),versionId);
  }
  async activate(reviewId:string,signal:AbortSignal):Promise<void>{
    if(!id(reviewId))throw new Error('A reviewed policy version is required.');
    await this.#post('policy/activate',this.#bearer(),204,signal,{reviewId});
  }
  async revoke(signal:AbortSignal):Promise<void>{
    try{await this.#post('session/revoke',this.#bearer(),204,signal);}
    finally{this.forget();}
  }
}
