import { experiment, evaluate, features, gate, outcome } from './engine.mjs'

const $ = selector => document.querySelector(selector)
const run = experiment()
const labels = { TP: '正確攔截', FN: '漏判', FP: '誤攔', TN: '正確放行' }
const format = n => n === null ? '—' : (n * 100).toFixed(1) + '%'
let scenario = 'test'
let selected = 'FN'
let page = 0
let threshold = run.threshold
let curve

function selectScenario(name) {
  scenario = name
  for (const id of ['test','stress']) $('#' + id).setAttribute('aria-pressed', id === name)
  $('#noise').textContent = '欄位翻轉率　' + (name === 'test' ? '2.5%' : '12%')
  curve = Array.from({ length: 99 }, (_, i) => evaluate(run[name], (i + 1) / 100))
  render()
}

function chart() {
  const x = i => 36 + i * 5
  const y = v => 12 + 135 * (1 - v)
  const marker = Math.round(threshold * 100) - 1
  const ticks = [0, 0.5, 1].map(v =>
    `<text x="0" y="${y(v)+4}">${v*100}%</text><path stroke="#e5e8f0" d="M36 ${y(v)}h490"/>`)
  const lines = ['recall','fpr'].map((key, i) => {
    const points = curve.map((m, j) => x(j)+','+y(m[key])).join(' ')
    const color = i ? '#d67426' : '#5746d9'
    return `<polyline fill="none" stroke="${color}" stroke-width="3" points="${points}"/>
      <circle fill="${color}" stroke="white" stroke-width="2" cx="${x(marker)}" cy="${y(curve[marker][key])}" r="6"/>`
  })
  $('#chart').innerHTML = `<svg viewBox="0 0 538 160" role="img" aria-label="門檻與召回率、誤攔率的關係">
    ${ticks.join('')}<path d="M${x(marker)} 5v148" stroke="#67677c" stroke-dasharray="4 3"/>${lines.join('')}</svg>`
}

function render() {
  const stats = evaluate(run[scenario], threshold)
  const base = evaluate(run[scenario], null)
  $('#status').textContent = gate(stats) ? '✓　符合驗收條件' : '！ 未達驗收條件'
  $('.banner').classList.toggle('fail', !gate(stats))
  $('#value').textContent = threshold.toFixed(2)
  $('input').value = Math.round(threshold * 100)
  $('#reset').textContent = '建議值 ' + run.threshold.toFixed(2) + ' ↺'
  $('#metrics').innerHTML = [['recall','召回率'],['fpr','誤攔率'],['precision','精確率'],['cost','錯誤成本 · 5 × 漏判 + 誤攔']]
    .map(([key,name]) => {
      const show = key === 'cost' ? String : format
      return `<article>${name}<strong>${show(stats[key])}</strong>固定規則　${show(base[key])}</article>`
    }).join('')
  chart()
  for (const [id,name] of Object.entries(labels)) {
    const btn = $('#' + id)
    btn.innerHTML = `<strong>${stats[id]}</strong>${name} · ${id}`
    btn.setAttribute('aria-pressed', id === selected)
    btn.onclick = () => { selected = id; render() }
  }
  page = 0
  showRows()
}

function showRows() {
  const items = run[scenario].filter(r => outcome(r, threshold) === selected)
  $('#heading').textContent = labels[selected] + '事件 · ' + items.length
  $('#prev').disabled = !page
  $('#next').disabled = (page + 1) * 5 >= items.length
  $('#rows').replaceChildren()
  for (const r of items.slice(page * 5, page * 5 + 5)) {
    const btn = document.createElement('button')
    const observed = features.slice(0,6).filter((_,i) => r.x[i]).join('、') || '無風險標記'
    btn.innerHTML = `<code>${r.id}</code><span>${observed}</span><span>規則${r.baseline ? '攔截' : '放行'}</span><b>${r.risk.toFixed(4)}　›</b>`
    btn.onclick = () => explain(r)
    $('#rows').append(btn)
  }
  if (!items.length) $('#rows').textContent = '目前門檻下沒有此類事件。'
}

function explain(r) {
  $('#title').textContent = r.id + ' · ' + labels[selected]
  const contributions = run.model.weights.map((w,i) => w * r.x[i])
  const total = contributions.reduce((sum,n) => sum+n,run.model.bias)
  $('#detail').innerHTML = `<p>標註應${r.label ? '攔截' : '放行'}　·　模型${r.risk >= threshold ? '攔截' : '放行'}　·　門檻 ${threshold.toFixed(2)}</p>
    <h3>對數勝算貢獻</h3>截距 <b>${run.model.bias.toFixed(3)}</b>
    ${contributions.map((n,i) => n ? '<div>'+features[i]+'<b>'+(n>0?'+':'')+n.toFixed(3)+'</b></div>' : '').join('')}
    <h3>風險分數　σ(${total.toFixed(3)}) = ${r.risk.toFixed(4)}</h3>
    <p>各項貢獻相加後經 sigmoid 轉換。標註使用完整紀錄，模型只能看到含雜訊的欄位。</p>`
  $('dialog').showModal()
}

$('#close').onclick = () => $('dialog').close()
$('#prev').onclick = () => { page--; showRows() }
$('#next').onclick = () => { page++; showRows() }
$('#reset').onclick = () => { threshold = run.threshold; render() }
$('input').oninput = e => { threshold = Number(e.target.value) / 100; render() }
$('#test').onclick = () => selectScenario('test')
$('#stress').onclick = () => selectScenario('stress')
$('#export').onclick = () => {
  const events = run[scenario]
  const metrics = evaluate(events, threshold)
  const report = { synthetic: true, scenario, threshold, recommended: run.threshold, features,
    model: run.model, metrics, accepted: gate(metrics), baseline: evaluate(events,null), events }
  const link = document.createElement('a')
  link.href = URL.createObjectURL(new Blob([JSON.stringify(report)], { type: 'application/json' }))
  link.download = 'relay-' + scenario + '.json'
  link.click()
  setTimeout(() => URL.revokeObjectURL(link.href), 1000)
}
selectScenario('test')
