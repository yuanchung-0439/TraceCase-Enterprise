import { scenarios, actor, task, explore, initial, replay } from './engine.mjs'

const $ = selector => document.querySelector(selector)
const number = n => n.toLocaleString('en-US')
let id = 'capacity'
let count, original, fixed, order, cursor, manual

function run() {
  count = Number($('#count').value)
  original = explore(id, false, count)
  fixed = explore(id, true, count)
  $('#rule').textContent = scenarios[id].rule
  $('#fix').textContent = '修正方式　' + scenarios[id].fix
  for (const button of document.querySelectorAll('nav button')) {
    button.setAttribute('aria-pressed', button.value === id)
  }
  $('#metrics').innerHTML = [
    ['完整排程', original.paths], ['原版相異狀態', original.states],
    ['原版違規排程', original.failures], ['修正版違規排程', fixed.failures]
  ].map(([label,n]) => '<article>' + label + '<strong>' + number(n) + '</strong></article>').join('')
  reset(false)
}

function reset(custom) {
  manual = custom
  order = manual ? [] : [...original.witness]
  cursor = order.length
  draw()
}

function snapshot(frame, title) {
  const s = frame?.state ?? initial(count)
  const status = frame?.failed ? '違規' : '符合規則'
  const extra = id === 'cancel' ? '　' + (s.cancelled ? '已取消' : '未取消') + ' · 取消後啟動 ' + s.late : ''
  return `<article class="${frame?.failed ? 'bad' : 'ok'}">${title}　·　${status}
    <strong>${scenarios[id].unit}　${s.total}</strong>
    ${frame ? '代理 ' + actor(frame.i) + '　' + frame.action : '尚未執行'}${extra}</article>`
}

function draw() {
  const a = replay(id, false, count, order)
  const b = replay(id, true, count, order)
  $('#mode').textContent = manual ? '手動' : '最短反例'
  $('#hint').textContent = manual
    ? '點選代理旁的「＋」安排下一步。從中途新增時，會以新分支取代後續步驟。'
    : '顯示首次違規所需的最少步驟。空白列代表該代理尚未參與。'
  $('#lanes').replaceChildren()
  for (let i = 0; i < count; i++) {
    const lane = document.createElement('div')
    const progress = a[cursor-1]?.state.pc[i] ?? 0
    lane.innerHTML = `<b>${actor(i)}　${task(id,i)}</b><div class="track"></div>`
    const track = lane.querySelector('.track')
    for (let j = 0; j < count * 3; j++) {
      const cell = document.createElement(order[j] === i ? 'button' : 'span')
      if (order[j] === i) {
        const phase = a[j].state.pc[i]
        cell.textContent = ['讀','計','交'][phase-1]
        cell.title = '步驟 ' + (j+1) + ' · ' + a[j].action
        cell.className = j >= cursor ? 'future' : cursor === j+1 ? 'active' : ''
        cell.onclick = () => { cursor = j + 1; draw() }
      }
      track.append(cell)
    }
    if (manual) {
      const add = document.createElement('button')
      add.textContent = '＋'
      add.setAttribute('aria-label','安排代理 ' + actor(i))
      add.disabled = progress === 3
      add.onclick = () => {
        order = [...order.slice(0,cursor), i]
        cursor++
        draw()
      }
      lane.append(add)
    }
    $('#lanes').append(lane)
  }
  $('#prev').disabled = !cursor
  $('#next').disabled = cursor === order.length
  $('#undo').hidden = !manual
  $('#undo').disabled = !order.length
  $('output').textContent = cursor + ' / ' + order.length
  $('#compare').innerHTML = snapshot(a[cursor-1], '原版') + snapshot(b[cursor-1], '修正版')
  $('#rows').replaceChildren()
  a.forEach((frame,j) => {
    const row = document.createElement('button')
    row.innerHTML = `<b>${j+1} · ${actor(frame.i)}</b><span>${frame.action}</span><span>${b[j].action}</span>`
    row.setAttribute('aria-pressed', j+1 === cursor)
    row.onclick = () => { cursor = j+1; draw() }
    $('#rows').append(row)
  })
  if (!order.length) $('#rows').textContent = '尚無步驟'
}

for (const [key,spec] of Object.entries(scenarios)) {
  const button = document.createElement('button')
  button.textContent = spec.name
  button.value = key
  button.onclick = () => { id = key; run() }
  $('nav').append(button)
}
$('#count').onchange = run
$('#manual').onclick = () => reset(true)
$('#witness').onclick = () => reset(false)
$('#prev').onclick = () => { cursor--; draw() }
$('#next').onclick = () => { cursor++; draw() }
$('#undo').onclick = () => { order.pop(); cursor = order.length; draw() }
$('#export').onclick = () => {
  const report = { version: 1, id, count, order, cursor, original, fixed,
    before: replay(id,false,count,order), after: replay(id,true,count,order) }
  const link = document.createElement('a')
  link.href = URL.createObjectURL(new Blob([JSON.stringify(report,null,2)], { type: 'application/json' }))
  link.download = 'relay-' + id + '.json'
  link.click()
  setTimeout(() => URL.revokeObjectURL(link.href), 1000)
}
run()
const scenario = location.hash.slice(1)
if (Object.hasOwn(scenarios, scenario)) {
  id = scenario
  run()
}
