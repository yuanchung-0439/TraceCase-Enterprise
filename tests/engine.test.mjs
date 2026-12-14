import test from 'node:test'
import assert from 'node:assert/strict'
import { scenarios, initial, step, replay, explore } from '../web/engine.mjs'

// Independent enumeration: do not merge equivalent prefixes or use the solver's transitions.
function enumerate(id, count) {
  const orders = Array.from({length: count}, () => [])
  let paths = 0
  let failures = 0
  let shortest = Infinity
  function visit(t) {
    if (t === count * 3) {
      paths++
      const first = Math.min(...orders.map(o => o[2]))
      const commits = orders.map(([read,,commit], i) => {
        if (id === 'cancel') return i && read < orders[0][2] && commit > orders[0][2]
        return commit > first && (id === 'duplicate' || read < first)
      })
      if (commits.some(Boolean)) {
        failures++
        shortest = Math.min(shortest, ...orders.filter((_,i) => commits[i]).map(o => o[2]+1))
      }
      return
    }
    for (const list of orders) {
      if (list.length === 3) continue
      list.push(t)
      visit(t+1)
      list.pop()
    }
  }
  visit(0)
  return { paths, failures, shortest }
}

for (const id in scenarios) {
  for (const count of [2,3,4]) {
    test(id + ' / ' + count + ' agents matches exhaustive event ordering', () => {
      const { paths, failures, witness } = explore(id, false, count)
      assert.deepEqual({ paths, failures, shortest: witness.length }, enumerate(id, count))
      const frames = replay(id, false, count, witness)
      assert.equal(frames.findIndex(f => f.failed), witness.length - 1)
      assert.equal(replay(id, true, count, witness).some(f => f.failed), false)
      const fixed = explore(id, true, count)
      assert.equal(fixed.failures, 0)
      assert.equal(fixed.witness, null)
      assert.equal(fixed.paths, paths)
    })
  }
}

test('valid work still commits after repair', () => {
  for (const id in scenarios) {
    const frames = replay(id, true, 2, [1,1,1,0,0,0])
    assert.equal(frames.at(-1).state.total, 1)
  }
})

test('branches do not mutate existing snapshots', () => {
  const root = initial(2)
  step('capacity', false, root, 0)
  assert.deepEqual(root, initial(2))
})

test('invalid configurations and impossible actor sequences fail', () => {
  assert.throws(() => explore('capacity', true, 5))
  assert.throws(() => explore('unknown', false, 2))
  for (const order of [[0,0,0,0], [2], [-1], ['0']]) {
    assert.throws(() => replay('cancel', true, 2, order))
  }
})
