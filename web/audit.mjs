export const rules = {
  duplicate: ['重複完成', '核對兩次輸出的交付紀錄。以工作編號去重，重試前先確認前次結果。'],
  cancel: ['取消後啟動', '核對取消事件與佇列狀態。工作者啟動前應重新確認取消狀態。'],
  capacity: ['並行超額', '確認是否共用同一運算池。將名額檢查與保留合併為一次原子操作。']
}

const validId = value => typeof value === 'string' && /^[\w.:-]{1,100}$/.test(value)

export function parseLog(text) {
  const seen = new Map()
  const events = []
  let repeated = 0
  for (const [index, line] of text.split(/\r?\n/).entries()) {
    if (!line.trim()) continue
    const fail = message => { throw Error('第 ' + (index + 1) + ' 行：' + message) }
    let row
    try { row = JSON.parse(line) } catch { fail('無法解析 JSON') }
    if (!row || !validId(row.id) || !validId(row.job)) fail('id 或 job 無效')
    const { id, job, at, type } = row
    const time = Date.parse(at)
    if (typeof at !== 'string' || !Number.isFinite(time) || new Date(time).toISOString() !== at) {
      fail('時間需為 UTC，例如 2026-12-01T08:00:00.000Z')
    }
    if (!['start','success','failure','cancel'].includes(type)) fail('未知事件類型')
    const event = { id, job, at, type }
    if (type !== 'cancel') {
      if (!validId(row.run) || !validId(row.agent)) fail('缺少有效的 run 或 agent')
      Object.assign(event, { run: row.run, agent: row.agent })
    }
    if (['success','failure'].includes(type)) {
      if (!Number.isSafeInteger(row.cents) || row.cents < 0 || row.cents > 1e9) fail('cents 需為 0 至 10 億的整數')
      event.cents = row.cents
    }
    const signature = JSON.stringify(event)
    if (seen.has(id)) {
      if (seen.get(id) !== signature) fail('相同 id 的事件內容衝突')
      repeated++
      continue
    }
    seen.set(id, signature)
    events.push({ ...event, line: index + 1 })
  }
  if (!events.length) throw Error('檔案沒有事件')
  events.sort((a,b) => a.at < b.at ? -1 : a.at > b.at ? 1 : a.line - b.line)
  return { events, repeated }
}

export function audit(log, limit) {
  if (!Number.isSafeInteger(limit) || limit < 1 || limit > 10000) throw Error('並行上限須為 1 至 10000')
  const runs = new Map(), active = new Map(), successes = new Map(), cancelled = new Map()
  let total = 0, extra = 0, peak = 0
  for (const e of log.events) {
    const fail = message => { throw Error('第 ' + e.line + ' 行：' + message) }
    if (e.type === 'cancel') {
      if (!cancelled.has(e.job)) cancelled.set(e.job, e)
      continue
    }
    if (e.type === 'start') {
      if (runs.has(e.run)) fail('run 已啟動過')
      const flags = []
      if (cancelled.has(e.job)) flags.push('cancel')
      if (active.size >= limit) flags.push('capacity')
      const record = { start:e, flags, concurrent:active.size + 1 }
      if (flags.includes('capacity')) record.peer = active.values().next().value
      if (flags.includes('cancel')) record.cancel = cancelled.get(e.job)
      runs.set(e.run, record)
      active.set(e.run, e)
      peak = Math.max(peak, active.size)
      continue
    }
    const record = runs.get(e.run)
    if (!active.has(e.run) || record.start.job !== e.job || record.start.agent !== e.agent) {
      fail('找不到相符且尚未結束的啟動事件')
    }
    active.delete(e.run)
    record.end = e
    total += e.cents
    if (e.type === 'success') {
      if (successes.has(e.job)) {
        record.flags.push('duplicate')
        record.first = successes.get(e.job)
      } else successes.set(e.job, e)
    }
    if (record.flags.includes('duplicate') || record.flags.includes('cancel')) extra += e.cents
  }
  const records = [...runs.values()].sort((a,b) =>
    Number(Boolean(b.flags.length)) - Number(Boolean(a.flags.length)) ||
    (b.end?.cents ?? 0) - (a.end?.cents ?? 0))
  return { limit, events:log.events.length, repeated:log.repeated, total, extra, peak,
    unfinished:active.size, flagged:records.filter(r => r.flags.length).length, records }
}
