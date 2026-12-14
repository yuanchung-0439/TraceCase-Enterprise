import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { parseLog, audit } from '../web/audit.mjs'

const sample = readFileSync(new URL('../web/example.jsonl',import.meta.url),'utf8').trim().split('\n')
const check = (rows,n=2) => audit(parseLog(rows.join('\n')), n)
test('batch cost excludes concurrency-only fees and retries after failure', () => {
  const result = check(sample)
  assert.equal(result.total,6240)
  assert.equal(result.extra,2000)
  assert.equal(result.flagged,3)
  assert.equal(result.peak,3)
  assert.equal(check(sample,3).flagged,2)
  assert.equal(check(sample,1).extra,2000)
})
test('out of order and duplicate delivery do not inflate fees', () => {
  const result = check([...sample,...sample].reverse())
  assert.equal(result.repeated,17)
  assert.equal(result.extra,2000)
  assert.equal(result.total,6240)
})
test('a cancelled duplicate is charged only once', () => {
  const cancellation = JSON.stringify({id:'stop',type:'cancel',job:'invoice-084',at:'2026-12-10T09:00:20.000Z'})
  const result = check([...sample,cancellation])
  assert.equal(result.extra,2000)
  assert.deepEqual(result.records[0].flags,['cancel','duplicate'])
})
test('incomplete runs stay open without an invented charge', () => {
  const result = check([sample[0]])
  assert.equal(result.unfinished,1)
  assert.equal(result.total,0)
})
test('invalid input fails as a batch', () => {
  for (const lines of [[],['{'],[sample[0],sample[0].replace('084','001')],[sample[3]],
    [sample[0].replace('084','<img>')],[sample[0].replace('.000Z','')]]) {
    assert.throws(() => check(lines))
  }
  assert.throws(() => check(sample,0))
})
