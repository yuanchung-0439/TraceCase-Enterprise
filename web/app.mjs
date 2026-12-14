import {modules,states,actions,cases,transition} from './cases.mjs'

const $ = selector => document.querySelector(selector)
const key = 'relay.cases.v1'
let data = cases
try {
  data = JSON.parse(localStorage.getItem(key)) ?? cases
} catch {
  alert('無法讀取本機紀錄，將顯示範例。')
}
let group = -1
const icons = [
  'M3 9V3h6m6 0h6v6M3 15v6h6m6 0h6v-6M6 12h12',
  'M12 2l9 4v6q0 6-9 10-9-4-9-10V6zM8 12l3 3 5-6',
  'M7 2h10q2 0 2 2v16q0 2-2 2H7q-2 0-2-2V4q0-2 2-2M11 18h2',
  'M1 12h5l3-9 5 18 4-13 2 4h3'
]

function render() {
  $('#cards').innerHTML = modules.map((name,i)=>{
    const items = data.filter(item=>item.group===i)
    const done = items.filter(item=>item.state===2).length
    return `<button aria-pressed="${group===i}"><span class="line"><svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round" stroke-linecap="round"><path d="${icons[i]}"/></svg>${name}</span>
    <span class="line stats"><strong>${items.length-done}</strong>未結案<em>結案率 ${Math.round(done/items.length*100)}%</em></span>
    <progress value="${done}" max="${items.length}"></progress></button>`
  }).join('')
  $('#cards').querySelectorAll('button').forEach((btn,i)=>btn.onclick=()=>{
    group = group===i ? -1 : i
    render()
  })
  $('#all').textContent = group===-1 ? '全部模組' : modules[group]+' ×'
  const query = $('input').value.trim().toLowerCase()
  const status = $('select').value
  const items = data.filter(x=>(group===-1 || x.group===group) &&
    (!status || x.state===Number(status)) &&
    [x.title,x.asset,x.id].some(s=>s.toLowerCase().includes(query)))
  $('#list').replaceChildren()
  for (const item of items) {
    const row = document.createElement('button')
    row.className = 'row'
    for (const value of [item.id,item.title,modules[item.group],item.asset,item.risk+'風險',states[item.state],'›']) {
      const span = document.createElement('span')
      span.textContent = value
      row.append(span)
    }
    row.children[4].className = 'risk '+item.risk
    row.children[5].className = 'state s'+item.state
    row.onclick = ()=>openCase(item)
    $('#list').append(row)
  }
  if (!items.length) $('#list').textContent = '沒有符合條件的案件'
}

function openCase(item) {
  $('#ref').textContent = [item.id,modules[item.group],item.asset,states[item.state]].join(' / ')
  $('#title').textContent = item.title
  $('#detail').replaceChildren()
  function block(label,text) {
    const heading = document.createElement('h3')
    const body = document.createElement('p')
    heading.textContent = label
    body.textContent = text
    $('#detail').append(heading,body)
  }
  block('預期行為',item.expected)
  block('觀察紀錄',item.observed)
  for (const entry of item.history) {
    block(new Date(entry.at).toLocaleString('zh-TW')+'　'+states[entry.from]+' → '+states[entry.to],entry.note)
  }
  $('form').hidden = item.state===2
  $('form').reset()
  $('#buttons').replaceChildren()
  for (const [label,next] of actions[item.state]) {
    const btn = document.createElement('button')
    btn.textContent = label
    btn.value = next
    $('#buttons').append(btn)
  }
  $('form').onsubmit = event=>{
    event.preventDefault()
    try {
      const updated = transition(item,Number(event.submitter.value),$('textarea').value)
      const result = data.map(x=>x.id===item.id ? updated : x)
      localStorage.setItem(key,JSON.stringify(result))
      data = result
      $('dialog').close()
      render()
    } catch(error) { alert(error.message) }
  }
  $('dialog').showModal()
}

$('#all').onclick = ()=>{ group=-1; render() }
$('#close').onclick = ()=>$('dialog').close()
$('input').oninput = render
$('select').onchange = render
$('#export').onclick = ()=>{
  const report = {project:'RT-2026-04',demo:true,exportedAt:new Date().toISOString(),modules,states,cases:data}
  const link = document.createElement('a')
  link.href = URL.createObjectURL(new Blob([JSON.stringify(report,null,2)],{type:'application/json'}))
  link.download = 'relay-RT-2026-04.json'
  link.click()
  setTimeout(()=>URL.revokeObjectURL(link.href),1000)
}
render()
