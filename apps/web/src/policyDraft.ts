export type RuleEffect = 'allow' | 'deny';
export type RowScope = 'workspace' | 'actorOwned';
export type DraftRule = {
  ruleId: string;
  effect: RuleEffect;
  resource: string;
  action: string;
  requiredRole: string | null;
  requiredPurpose: string | null;
  scope: RowScope;
  fields: string[];
  maskedFields: string[];
};
export type PolicyDraft = { rules: DraftRule[] };
export const MAX_RULES = 128;
export const MAX_DRAFT_CHARS = 2_500_000;
const name = /^[a-z0-9:_-]{1,64}$/;
const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const keys = ['ruleId','effect','resource','action','requiredRole','requiredPurpose','scope','fields','maskedFields'];

function object(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}
function exact(value: Record<string, unknown>, expected: string[]): boolean {
  return Object.keys(value).length === expected.length && expected.every(k => Object.hasOwn(value,k));
}
function validName(value: unknown): value is string { return typeof value === 'string' && name.test(value); }
function names(value: unknown): value is string[] {
  return Array.isArray(value) && value.length <= 64 && value.every(validName) && new Set(value).size === value.length;
}

export function validateDraft(value: unknown): PolicyDraft {
  if (!object(value) || !exact(value, ['rules']) || !Array.isArray(value.rules) || value.rules.length > MAX_RULES)
    throw new Error('Draft must contain only a rules array (maximum 128).');
  const ids = new Set<string>();
  const rules = value.rules.map((v: unknown, i: number): DraftRule => {
    const error = (message: string): never => { throw new Error('Rule ' + (i+1) + ': ' + message); };
    if (!object(v) || !exact(v,keys)) return error('Unknown or missing properties.');
    const { ruleId,effect,resource,action,requiredRole,requiredPurpose,scope,fields,maskedFields } = v;
    if (typeof ruleId !== 'string' || !guid.test(ruleId) || ruleId === '00000000-0000-0000-0000-000000000000' || ids.has(ruleId.toLowerCase()))
      return error('Rule ID must be a unique nonempty UUID.');
    ids.add(ruleId.toLowerCase());
    if (effect !== 'allow' && effect !== 'deny') return error('Choose allow or deny.');
    if (scope !== 'workspace' && scope !== 'actorOwned') return error('Choose a row scope.');
    if (!validName(resource) || !validName(action) || (requiredRole !== null && !validName(requiredRole)) ||
        (requiredPurpose !== null && !validName(requiredPurpose)))
      return error('Selectors must be exact lowercase names, 1–64 characters.');
    if (!names(fields) || !names(maskedFields)) return error('Fields must be unique bounded names (maximum 64).');
    if (effect === 'allow' && (requiredRole === null || requiredPurpose === null || fields.length === 0 ||
        maskedFields.some(f => !fields.includes(f))))
      return error('Allow requires role, purpose, fields and masks within fields.');
    if (effect === 'deny' && (fields.length || maskedFields.length)) return error('Deny rejects a row; leave fields and masks empty.');
    return {ruleId,effect,resource,action,requiredRole,requiredPurpose,scope,fields:[...fields],maskedFields:[...maskedFields]};
  });
  return {rules};
}
export function parseDraft(text: string): PolicyDraft {
  if (text.length > MAX_DRAFT_CHARS) throw new Error('Draft text exceeds the size limit.');
  let value: unknown;
  try { value = JSON.parse(text); } catch { throw new Error('Invalid JSON.'); }
  return validateDraft(value);
}
export function newRule(effect: RuleEffect, ruleId: string): DraftRule {
  return {ruleId,effect,resource:'customer',action:'read',requiredRole:effect==='allow'?'support':null,
    requiredPurpose:effect==='allow'?'support':null,scope:'actorOwned',fields:effect==='allow'?['name']:[],maskedFields:[]};
}
export function formatDraft(draft: PolicyDraft): string { return JSON.stringify(draft,null,2); }
