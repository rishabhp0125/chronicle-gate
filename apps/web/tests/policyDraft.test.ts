import assert from 'node:assert/strict';
import { test } from 'node:test';
import { validateDraft, parseDraft, formatDraft, newRule } from '../src/policyDraft.ts';
const id = '11111111-1111-4111-8111-111111111111';
const allow = newRule('allow',id);
const deny = newRule('deny','22222222-2222-4222-8222-222222222222');
test('round trips valid draft including scoped allow, masks and broad deny',()=>{
 const d={rules:[{...allow,fields:['name','email'],maskedFields:['email']},deny]};
 assert.deepEqual(parseDraft(formatDraft(d)),d);
 assert.deepEqual(validateDraft({rules:[]}),{rules:[]});
});
test('rejects untrusted or malformed selectors and projections',()=>{
 for(const bad of [{...allow,resource:'*'},{...allow,requiredRole:null},{...allow,fields:[]},
   {...allow,maskedFields:['unknown']},{...allow,fields:['name','name']},{...deny,fields:['name']},
   {...allow,unknown:'secret'},{...allow,ruleId:'00000000-0000-0000-0000-000000000000'}]){
   assert.throws(()=>validateDraft({rules:[bad]}));
 }
 assert.throws(()=>validateDraft({rules:[allow,allow]}));
 assert.throws(()=>validateDraft({rules:Array.from({length:129},()=>allow)}));
});
test('rejects invalid JSON, additional fields, and oversized input',()=>{
 assert.throws(()=>parseDraft('{'));
 assert.throws(()=>parseDraft('{"rules":[],"workspace":"unknown"}'));
 assert.throws(()=>parseDraft(' '.repeat(2_500_001)));
});
