// Each actor owns a three-step program. Only the final instruction mutates shared state.
export const scenarios = {
  capacity: {
    name: '資源超配', rule: '運算池最多可分配 1 個名額。',
    task: '申請運算資源', unit: '已分配名額', fix: '提交時原子檢查剩餘名額',
    allowed: s => s.total < 1, violation: s => s.total > 1
  },
  duplicate: {
    name: '重複派工', rule: '同一批次的工作只能派發一次。',
    task: '派發批次工作', unit: '派發次數', fix: '以批次編號去重，重送沿用首次結果',
    allowed: () => true, violation: s => s.total > 1
  },
  cancel: {
    name: '取消後執行', rule: '取消生效後，不得再啟動新工作。',
    task: '啟動工作', unit: '已啟動工作', fix: '提交時重新確認取消狀態',
    allowed: s => !s.cancelled, violation: s => s.late > 0
  }
}

export function initial(count) {
  if (!Number.isInteger(count) || count < 2 || count > 4) throw Error('代理數須為 2 至 4')
  return { pc: Array(count).fill(0), ready: Array(count).fill(false), total: 0, cancelled: false, late: 0 }
}

export const actor = i => String.fromCharCode(65 + i)
export const task = (id, i) => id === 'cancel' && i === 0 ? '取消工作' : scenarios[id].task

export function step(id, guarded, state, i) {
  const phase = state.pc[i]
  if (!Number.isInteger(i) || !Number.isInteger(phase) || phase >= 3) throw Error('無效的下一步')
  const spec = scenarios[id]
  const next = { ...state, pc: [...state.pc], ready: [...state.ready] }
  next.pc[i]++
  const cancel = id === 'cancel' && i === 0
  let action
  if (phase === 0) {
    next.ready[i] = cancel || spec.allowed(state)
    action = next.ready[i] ? '讀取：可執行' : '讀取：不可執行'
  } else if (phase === 1) {
    action = state.ready[i] ? '規劃：' + task(id, i) : '規劃：略過'
  } else {
    next.ready[i] = false
    if (cancel) {
      next.cancelled = true
      action = '取消生效'
    } else if (!state.ready[i]) {
      action = '略過提交'
    } else if (guarded && id === 'duplicate' && state.total) {
      action = '沿用首次結果'
    } else if (guarded && !spec.allowed(state)) {
      action = '提交時拒絕'
    } else {
      next.total++
      if (state.cancelled) next.late++
      action = '提交成功'
    }
  }
  return { state: next, action }
}

export function replay(id, guarded, count, order) {
  let state = initial(count)
  return order.map(i => {
    const result = step(id, guarded, state, i)
    state = result.state
    return { ...result, i, failed: scenarios[id].violation(state) }
  })
}

// The program counters strictly increase. Memoize suffix counts on this DAG.
// A failed prefix still contributes all of its complete continuations.
export function explore(id, guarded, count) {
  if (!Object.hasOwn(scenarios, id)) throw Error('未知情境')
  const cache = new Map()
  function visit(state) {
    const key = JSON.stringify(state)
    if (cache.has(key)) return cache.get(key)
    const failed = scenarios[id].violation(state)
    let witness = failed ? [] : null
    let paths = 0
    let failures = 0
    for (let i = 0; i < count; i++) {
      if (state.pc[i] === 3) continue
      const child = visit(step(id, guarded, state, i).state)
      paths += child.paths
      failures += child.failures
      if (!failed && child.witness && (!witness || child.witness.length + 1 < witness.length)) {
        witness = [i, ...child.witness]
      }
    }
    const result = paths ? { paths, failures, witness } : { paths: 1, failures: Number(failed), witness }
    cache.set(key, result)
    return result
  }
  return { ...visit(initial(count)), states: cache.size }
}
