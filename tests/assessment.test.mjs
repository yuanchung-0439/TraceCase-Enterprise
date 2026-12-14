import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { assess, defaults, failures, markdown, measure, paired, validate } from '../web/assessment.mjs'

const data = name => JSON.parse(readFileSync(new URL('../web/'+name+'.json',import.meta.url)))
const sample = data('evidence-42')

test('chronological evidence reproduces the study counts', () => {
  const r = assess(sample)
  assert.equal(r.baseline.total,13393)
  assert.equal(r.baseline.correct,9878)
  assert.equal(r.baseline.unknown,301)
  assert.equal(r.validation.total,9666)
  assert.equal(r.selected,90)
  assert.equal(r.overall.wrong,288)
  assert.equal(r.overall.unseenAccepted,58)
  assert.equal(r.overall.deferred,5416)
  assert.deepEqual(r.monthly.map(m => m.failed),[['unseen'],['unseen'],[]])
  assert.equal(r.status,'blocked')
})

test('changing only the test cohort cannot tune the threshold', () => {
  const bins = sample.bins.filter(b=>b[0]==='val')
  bins.push(['test','2021-01',99,'correct',99],['test','2021-01',10,'unseen',1])
  const r = assess({...sample,bins})
  assert.equal(r.selected,90)
  assert.equal(r.status,'passed')
})

test('bad months block even when the overall result passes', () => {
  const bins = sample.bins.filter(b=>b[0]==='val')
  bins.push(['test','2021-01',90,'correct',100],['test','2021-01',90,'unseen',1],
    ['test','2021-02',92,'correct',100],['test','2021-02',10,'unseen',10])
  const r = assess({...sample,bins})
  assert.deepEqual(r.overall.failed,[])
  assert.equal(r.status,'blocked')
})

test('missing denominators fail closed, scores on the boundary are accepted', () => {
  const metrics = measure([['test','2021-01',90,'correct',3]],90)
  assert.equal(metrics.accepted,3)
  assert.deepEqual(failures(metrics,defaults),['unseen'])
  assert.equal(measure([],70).accuracy,null)
})

test('infeasible validation withholds test results, exploration stays labelled', () => {
  const pack = data('evidence-43')
  const r = assess(pack)
  assert.equal(r.status,'infeasible')
  assert.equal(r.overall,undefined)
  assert.match(markdown(assess(pack,defaults,90)),/探索模式/)
  assert.equal(assess(data('evidence-44')).selected,81)
})

test('reject overlapping periods, invalid bins and duplicate keys', () => {
  for (const row of [['test','2019-03',50,'wrong',1],['test','2021-01',101,'correct',2],
    ['test','2021-01',0,'wrong',-1],sample.bins[0]]) {
    assert.throws(()=>validate({...sample,bins:[...sample.bins,row]}))
  }
  assert.throws(()=>assess(sample,{...defaults,review:101}))
})

test('paired comparison preserves discordant cases and handles ties', () => {
  const pair = paired(data('images').resnet_ce)
  assert.equal(pair.total,1197)
  assert.equal(pair.delta,4)
  assert.ok(Math.abs(pair.p-0.5412561893463135)<1e-12)
  assert.equal(paired({both:10,improved:0,regressed:0,neither:0}).p,1)
})
