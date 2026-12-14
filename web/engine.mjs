// Binary features are ordered identically in the generator, fit and explanation.
export const features = [
  '涉及敏感資料', '跨工作區', '對外傳送', '缺少核准', '變更資料', '來源未驗證',
  '敏感且外傳', '跨區且未核准', '寫入且未核准'
]

export function encode([sensitive, cross, external, pending, write, untrusted]) {
  return [sensitive, cross, external, pending, write, untrusted,
    sensitive * external, cross * pending, write * pending]
}

// Generate the policy verdict from complete records, then simulate logging errors.
export function sample(seed, size, noise = 0.025) {
  let state = seed
  function chance(p) {
    state = (Math.imul(state, 1664525) + 1013904223) >>> 0
    return Number(state / 2 ** 32 < p)
  }
  return Array.from({ length: size }, (_, i) => {
    const truth = [0.35, 0.2, 0.25, 0.32, 0.4, 0.22].map(chance)
    const [s, c, e, p, w, u] = truth
    const label = Number(Boolean((s && e) || (c && p) || (w && p && (u || s)) || (c && u && s)))
    const x = encode(truth.map(bit => bit ^ chance(noise)))
    return { id: 'EV-' + (1001 + i), x, label }
  })
}

const sigmoid = z => 1 / (1 + Math.exp(-z))
export const logit = (x, model) =>
  x.reduce((sum, value, i) => sum + value * model.weights[i], model.bias)

export function fit(rows, epochs = 400, penalty = 0.001) {
  const model = { bias: 0, weights: features.map(() => 0) }
  for (let epoch = 0; epoch < epochs; epoch++) {
    const gradient = features.map(() => 0)
    let intercept = 0
    for (const { x, label } of rows) {
      const error = sigmoid(logit(x, model)) - label
      intercept += error
      for (let j = 0; j < x.length; j++) gradient[j] += error * x[j]
    }
    model.bias -= 2 * intercept / rows.length
    model.weights = model.weights.map((w, i) => w - 2 * (gradient[i] / rows.length + penalty * w))
  }
  return model
}

export function score(rows, model) {
  return rows.map(row => ({
    ...row,
    risk: sigmoid(logit(row.x, model)),
    baseline: Boolean(row.x[6] || row.x[7] || row.x[8])
  }))
}

export const outcome = (row, threshold) =>
  (threshold === null ? row.baseline : row.risk >= threshold)
    ? (row.label ? 'TP' : 'FP') : (row.label ? 'FN' : 'TN')

export function evaluate(rows, threshold) {
  const counts = { TP: 0, FN: 0, FP: 0, TN: 0 }
  for (const row of rows) counts[outcome(row, threshold)]++
  const { TP, FN, FP, TN } = counts
  return {
    ...counts,
    recall: TP + FN ? TP / (TP + FN) : null,
    precision: TP + FP ? TP / (TP + FP) : null,
    fpr: TN + FP ? FP / (TN + FP) : null,
    cost: FN * 5 + FP
  }
}

export function calibrate(validation) {
  const trials = Array.from({ length: 99 }, (_, i) => (i + 1) / 100)
  return trials.map(t => ({ t, ...evaluate(validation, t) }))
    .sort((a, b) => a.cost - b.cost || b.t - a.t)[0].t
}

export function experiment() {
  const model = fit(sample(41, 2400))
  const threshold = calibrate(score(sample(73, 800), model))
  const test = score(sample(97, 1200), model)
  const stress = score(sample(97, 1200, 0.12), model)
  return { model, threshold, test, stress }
}

export function gate(metrics) {
  return metrics.recall !== null && metrics.fpr !== null &&
    metrics.recall >= 0.85 && metrics.fpr <= 0.1
}
