export const defaults = { accuracy: 95, unseen: 15, review: 50 }
export const criteria = {
  accuracy: '自動分類正確率',
  unseen: '未見家族誤收率',
  review: '人工複核率'
}
export const pct = value => value == null ? '無資料' : (100 * value).toFixed(2) + '%'

export function validate(pack) {
  const validInt = n => Number.isSafeInteger(n) && n >= 0 && n <= 1e8
  if (pack?.version !== 1 || ![pack.seed,pack.epoch,pack.families].every(validInt) ||
      !pack.families || !Array.isArray(pack.bins) || !pack.bins.length || pack.bins.length > 20000) {
    throw Error('證據格式或版本錯誤')
  }
  const seen = new Set(), months = { val: [], test: [] }
  for (const row of pack.bins) {
    if (!Array.isArray(row) || row.length !== 5) throw Error('分組欄位數錯誤')
    const [part, month, score, kind, count] = row
    if (!['val','test'].includes(part) || typeof month !== 'string' || !/^\d{4}-(0[1-9]|1[0-2])$/.test(month) ||
        !validInt(score) || score > 100 || !['correct','wrong','unseen'].includes(kind) ||
        !validInt(count) || !count) throw Error('分組資料無效')
    const key = row.slice(0,4).join('/')
    if (seen.has(key)) throw Error('分組重複')
    seen.add(key)
    months[part].push(month)
  }
  if (!months.val.length || !months.test.length || months.val.sort().at(-1) >= months.test.sort()[0]) {
    throw Error('驗證期必須早於測試期，且兩期不可為空')
  }
  return pack
}

export function measure(rows, threshold) {
  let total = 0, unknown = 0, correct = 0, wrong = 0, unseenAccepted = 0
  for (const [, , score, kind, n] of rows) {
    total += n
    if (kind === 'unseen') unknown += n
    if (score < threshold) continue
    if (kind === 'correct') correct += n
    else if (kind === 'wrong') wrong += n
    else unseenAccepted += n
  }
  const accepted = correct + wrong + unseenAccepted
  return { total, unknown, accepted, correct, wrong, unseenAccepted, deferred: total - accepted,
    accuracy: accepted ? correct / accepted : null,
    unseen: unknown ? unseenAccepted / unknown : null,
    review: total ? (total - accepted) / total : null }
}

export function failures(metrics, policy) {
  return Object.keys(criteria).filter(key => metrics[key] == null ||
    (key === 'accuracy' ? metrics[key] < policy[key]/100 : metrics[key] > policy[key]/100))
}

export function assess(input, policy = defaults, manual = null) {
  const pack = validate(input)
  for (const key of Object.keys(criteria)) {
    if (!Number.isInteger(policy[key]) || policy[key] < 0 || policy[key] > 100) throw Error('驗收條件須為 0 至 100 的整數')
  }
  if (manual !== null && (!Number.isInteger(manual) || manual < 0 || manual > 100)) throw Error('門檻無效')
  const val = pack.bins.filter(row => row[0] === 'val')
  const test = pack.bins.filter(row => row[0] === 'test')
  const trials = Array.from({length:101}, (_, t) => measure(val, t))
  const selected = trials.findIndex(m => !failures(m, policy).length)
  const best = trials.filter(m => m.accuracy !== null && m.accuracy >= policy.accuracy/100 &&
    m.unseen !== null && m.unseen <= policy.unseen/100).at(0)
  const reason = best ? '符合前兩項品質要求至少需複核 ' + pct(best.review) + '（' + best.deferred +
    ' 筆），超出 ' + policy.review + '% 上限。' : '沒有門檻能同時達到正確率與未見家族誤收率要求。'
  const base = { seed:pack.seed, epoch:pack.epoch, families:pack.families, policy, manual,
    selected, validationMonths:[...new Set(val.map(row => row[1]))].sort() }
  if (selected < 0 && manual === null) return { ...base, status:'infeasible', reason }
  const threshold = manual ?? selected
  const check = rows => {
    const metrics = measure(rows, threshold)
    return { ...metrics, failed:failures(metrics, policy) }
  }
  const monthly = [...new Set(test.map(row => row[1]))].sort().map(month =>
    ({ month, ...check(test.filter(row => row[1] === month)) }))
  const overall = check(test)
  const blocked = overall.failed.length || monthly.some(m => m.failed.length)
  return { ...base, threshold, validation:trials[threshold], overall, monthly,
    baseline:measure(test, 0), status:manual !== null ? 'explore' : blocked ? 'blocked' : 'passed' }
}

export const statuses = {
  infeasible:'驗證期無可行門檻', blocked:'暫緩採用', passed:'符合驗收條件', explore:'探索模式'
}

export function markdown(r) {
  const lines = ['# MalChronos ｜ 家族分類紅隊驗收', '',
    'MLP · seed ' + r.seed + ' · epoch ' + r.epoch + ' · 訓練家族 ' + r.families,
    '', '結論　' + statuses[r.status], '',
    '自動分類正確率 ≥ ' + r.policy.accuracy + '%，未見家族誤收率 ≤ ' + r.policy.unseen +
    '%，人工複核率 ≤ ' + r.policy.review + '%。驗證期為 ' + r.validationMonths.join('、') + '。']
  if (r.overall) {
    lines.push('', '採用門檻 ' + r.threshold + '%。' + (r.manual !== null ? '手動探索，不作為驗收結論。' :
      '以驗證期選出最低可行門檻，測試全期與各月均須達標。'), '',
      '| 範圍 | 筆數 | 自動分類正確率 | 未見誤收 | 誤收率 | 送審數 | 複核率 | 未達項目 |',
      '|---|---:|---:|---:|---:|---:|---:|---|')
    for (const [name,m] of [['驗證期',r.validation],['測試期',r.overall],...r.monthly.map(m=>[m.month,m])]) {
      lines.push('| ' + [name,m.total,pct(m.accuracy),m.unseenAccepted+'/'+m.unknown,pct(m.unseen),m.deferred,
        pct(m.review),failures(m,r.policy).map(k=>criteria[k]).join('、') || '無'].join(' | ') + ' |')
    }
    lines.push('', '測試期自動分類中，已知家族錯判 ' + r.overall.wrong + ' 筆，未見家族誤收 ' + r.overall.unseenAccepted + ' 筆。')
  } else lines.push('', '驗證期內沒有同時符合三項限制的整數門檻，未進行測試期驗收。',r.reason)
  lines.push('', '僅評估家族標籤。分數取最大 softmax，未經機率校準。未見家族依訓練標籤判定，無法據此評估良惡性偵測率。','')
  return lines.join('\n')
}

// Exact two-sided McNemar test under the binomial null on discordant pairs.
export function paired({both, improved, regressed, neither}) {
  const n = improved + regressed
  const total = both + n + neither
  let term = 2 ** (-n)
  let tail = term
  for (let k = 1; k <= Math.min(improved,regressed); k++) {
    term *= (n-k+1)/k
    tail += term
  }
  return { total, before:(both+regressed)/total, after:(both+improved)/total,
    delta:improved-regressed, p:Math.min(1,2*tail) }
}
