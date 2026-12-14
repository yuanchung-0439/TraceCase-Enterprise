import { readFileSync } from 'node:fs'
import assert from 'node:assert/strict'
import { scenarios, explore, replay } from '../web/engine.mjs'

if (process.argv[2]) {
  const report = JSON.parse(readFileSync(process.argv[2], 'utf8'))
  const { id, count, order, cursor } = report
  assert.equal(report.version, 1)
  assert.ok(Array.isArray(order) && order.length <= 12)
  assert.ok(Number.isInteger(cursor) && cursor >= 0 && cursor <= order.length)
  assert.deepEqual(report.original, explore(id, false, count))
  assert.deepEqual(report.fixed, explore(id, true, count))
  const before = replay(id, false, count, order)
  const after = replay(id, true, count, order)
  assert.deepEqual(report.before, before)
  assert.deepEqual(report.after, after)
  console.table(before.map((frame, index) => ({
    step: index + 1, actor: frame.i, original: frame.action, fixed: after[index].action,
    violation: frame.failed
  })))
} else {
  const results = []
  for (const id in scenarios) {
    for (const count of [2, 3, 4]) {
      const { paths, failures, witness } = explore(id, false, count)
      const fixed = explore(id, true, count)
      assert.ok(failures > 0)
      assert.equal(fixed.paths, paths)
      assert.equal(fixed.failures, 0)
      results.push({ id, count, paths, failures, repaired: fixed.failures, steps: witness.length })
    }
  }
  console.table(results)
}
