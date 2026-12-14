import { experiment, evaluate, gate } from '../web/engine.mjs'

const { test, stress, threshold, model } = experiment()
const standard = evaluate(test, threshold)
const baseline = evaluate(test, null)
const noisy = evaluate(stress, threshold)
console.log(JSON.stringify({ model, threshold, baseline, standard, noisy }, null, 2))

if (!gate(standard) || standard.cost >= baseline.cost) {
  console.error('Standard evaluation failed acceptance criteria')
  process.exitCode = 1
}
