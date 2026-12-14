import test from 'node:test'
import assert from 'node:assert/strict'
import {cases,modules,transition} from '../web/cases.mjs'

test('each module has cases with unique identifiers',()=>{
  assert.equal(new Set(cases.map(x=>x.id)).size,cases.length)
  modules.forEach((_,i)=>assert.ok(cases.some(x=>x.group===i)))
})

test('rejected remediation retains evidence through closure',()=>{
  const original = cases[0]
  const reviewed = transition(original,1,' first ')
  const rejected = transition(reviewed,0,'failed')
  const closed = transition(transition(rejected,1,'second'),2,'passed')
  assert.equal(closed.state,2)
  assert.deepEqual(closed.history.map(x=>x.note),['first','failed','second','passed'])
  assert.equal(original.history.length,0)
  assert.throws(()=>transition(closed,0,'reopen'))
})

test('review cannot be skipped and notes are mandatory',()=>{
  assert.throws(()=>transition(cases[0],2,'skip'))
  for (const note of ['  ','x'.repeat(501)]) assert.throws(()=>transition(cases[0],1,note))
})
