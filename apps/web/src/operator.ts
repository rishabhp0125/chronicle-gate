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
export class OperatorGatewayError extends Error {
  readonly status: number;
  constructor(status: number) {
    super(status===401||status===403?'Operator authorization denied.':
      status===409?'The review or draft is stale or unavailable. Review again.':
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

  constructor(origin: string, workspace: string, request: typeof fetch=fetch, clock=Date.now) {
    if (!id(workspace)) throw new Error('Enter the configured workspace UUID.');
    this.#prefix=httpsOrigin(origin)+'/api/workspaces/'+workspace.toLowerCase()+'/demo/';
    this.#request=request;
    this.#clock=clock;
  }
  forget(){this.#token='';this.#expiry=0;}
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
