import test from 'node:test'
import assert from 'node:assert/strict'
import { sample, fit, experiment, evaluate, gate, calibrate, encode, logit } from '../web/engine.mjs'

const run = experiment()

test('training is deterministic and does not mutate observations', () => {
  const rows = sample(41, 2400)
  assert.deepEqual(fit(rows), run.model)
  assert.deepEqual(rows, sample(41, 2400))
})

test('noise changes observations while preserving paired labels', () => {
  assert.deepEqual(run.test.map(r => r.label), run.stress.map(r => r.label))
  assert.notDeepEqual(run.test.map(r => r.x), run.stress.map(r => r.x))
})

test('interaction terms and signed contributions reconstruct the logit', () => {
  const x = encode([1, 0, 1, 1, 0, 1])
  assert.deepEqual(x.slice(6), [1, 0, 0])
  assert.equal(logit(x, { weights: x, bias: -2 }), 3)
})

test('threshold is inclusive and undefined ratios cannot pass the gate', () => {
  const rows = [0, 1].flatMap(label => [0.1, 0.5].map(risk => ({ risk, label })))
  assert.deepEqual(evaluate(rows, 0.5),
    { TP: 1, FP: 1, FN: 1, TN: 1, precision: 0.5, recall: 0.5, fpr: 0.5, cost: 6 })
  assert.equal(evaluate(rows, 0.9).precision, null)
  assert.equal(gate(evaluate([], 0.5)), false)
  assert.equal(gate({ recall: 0.85, fpr: 0.1 }), true)
})

test('calibration uses highest threshold among minimum cost candidates', () => {
  assert.equal(calibrate([{ risk: 0.36, label: 1 }, { risk: 0.2, label: 0 }]), 0.36)
})

test('standard and stressed inputs land on opposite sides of acceptance limits', () => {
  assert.equal(gate(evaluate(run.test, run.threshold)), true)
  assert.equal(gate(evaluate(run.stress, run.threshold)), false)
})
