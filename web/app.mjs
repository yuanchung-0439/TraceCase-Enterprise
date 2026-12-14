import { assess, criteria, defaults, markdown, paired, pct, statuses, validate } from './assessment.mjs'

const $ = s => document.querySelector(s)
const num = n => n.toLocaleString('en-US')
const get = async path => {
  const res = await fetch(path)
  if (!res.ok) throw Error('讀取失敗 ' + path)
  return res.json()
}
const packs = new Map()
let pairs, report, policy = defaults, selectedMonth, view = 'time'
const range = $('input[type=range]')
const card = (title, value, note, warn = false) =>
  `<article class="${warn ? 'warn' : ''}">${title}<strong>${value}</strong><small>${note}</small></article>`

function drawMonths(result) {
  const months = $('#months')
  months.replaceChildren()
  if (!result.monthly) {
    months.textContent = '驗證期無解，測試期保留。可使用右側門檻進行探索。'
    $('#detail').replaceChildren()
    return
  }
  const focus = result.monthly.find(m => m.month === selectedMonth) ?? result.monthly[0]
  for (const m of result.monthly) {
    const button = document.createElement('button')
    button.setAttribute('aria-pressed',focus === m)
    button.className = m.failed.includes('unseen') ? 'red' : ''
    button.innerHTML = `<span>${m.month}</span><progress max="100" value="${(m.unseen ?? 0)*100}"></progress><b>${pct(m.unseen)}</b>`
    button.onclick = () => { selectedMonth = m.month; drawMonths(result) }
    months.append(button)
  }
  $('#detail').innerHTML = `<b>${focus.month}　·　${num(focus.total)} 筆</b>
    <p>未見家族 ${focus.unknown} 筆中誤收 ${focus.unseenAccepted} 筆。自動分類正確率 ${pct(focus.accuracy)}，送審 ${num(focus.deferred)} 筆（${pct(focus.review)}）。</p>
    <b>${focus.failed.length ? '未達標　'+focus.failed.map(k=>criteria[k]).join('、') : '三項均達標'}</b>`
}

function draw(manual = null) {
  const pack = packs.get($('#seed').value)
  const r = assess(pack,policy,manual)
  $('#meta').textContent = ($('#seed').value === 'custom' ? '匯入資料' : 'BODMAS · MLP') +
    '　/　' + pack.families + ' 個訓練家族　/　驗證期 ' + r.validationMonths.join('、')
  const v = $('#verdict')
  v.className = r.status
  const o = r.overall
  const reasons = o ? [...new Set([o,...r.monthly].flatMap(m => m.failed))].map(k=>criteria[k]) : []
  const message = !o ? r.reason :
    (manual === null ? '驗證期選定 ' : '手動試算 ') + r.threshold + '%　·　' +
    (reasons.length ? '全期或單月未達標　' + reasons.join('、') : '測試全期與各月均符合條件')
  v.innerHTML = '<b>'+statuses[r.status]+'</b><span>'+message+'</span>'
  $('#metrics').innerHTML = o ? [
    card('測試樣本',num(o.total),num(o.unknown)+' 筆來自未見家族'),
    card(criteria.accuracy,pct(o.accuracy),num(o.correct)+' / '+num(o.accepted)+' 筆正確',o.failed.includes('accuracy')),
    card(criteria.unseen,pct(o.unseen),num(o.unseenAccepted)+' / '+num(o.unknown)+' 筆誤收',o.failed.includes('unseen')),
    card(criteria.review,pct(o.review),num(o.deferred)+' 筆送審',o.failed.includes('review'))
  ].join('') : ''
  drawMonths(r)
  range.value = r.threshold ?? 90
  $('output').textContent = r.threshold === undefined ? '未選定' : r.threshold+'%'
  $('#restore').disabled = manual === null
  $('#flow').innerHTML = o ? [
    ['自動採用',o.accepted],['其中已知家族錯判',o.wrong],
    ['其中未見家族誤收',o.unseenAccepted],['人工複核',o.deferred]
  ].map(([name,n])=>'<div>'+name+'<b>'+num(n)+'</b></div>').join('') :
    '移動滑桿檢視不同分數下的結果。'
  report = markdown(r)
}

function refresh() {
  selectedMonth = null
  draw()
  $('#runs').replaceChildren()
  for (const [id,pack] of packs) {
    const r = assess(pack,policy)
    const row = document.createElement('button')
    row.setAttribute('aria-pressed',id === $('#seed').value)
    row.innerHTML = `<b>${id === 'custom' ? '匯入 · ' : ''}Seed ${r.seed}</b>
      <span>門檻 ${r.selected < 0 ? '—' : r.selected+'%'}</span>
      <span>未見誤收 ${pct(r.overall?.unseen)}</span><span>${statuses[r.status]}</span>`
    row.onclick = () => { $('#seed').value = id; refresh() }
    $('#runs').append(row)
  }
}

function showPair() {
  const select = $('#model')
  const name = select.selectedOptions[0].text
  const counts = pairs[select.value]
  const { total, before, after, delta, p } = paired(counts)
  const test = '精確 McNemar 雙尾檢定 p = ' + p.toPrecision(4)
  const statement = '同一批 ' + num(total) + ' 張影像，修正 ' + counts.improved + ' 張、退步 ' +
    counts.regressed + ' 張，淨增加 ' + delta + ' 張正確。'
  const interpretation = p < 0.05 ? '這批影像的配對差異達到 5% 顯著水準。' : '這批影像不足以支持兩版正確率有差異的結論。'
  const caveat = '檢定假設樣本對之間獨立。相似變種可能相關，單次訓練也無法反映不同種子下的穩定性。'
  $('#photo').innerHTML = `<div class="banner"><b>換版結果</b>${statement}</div>
    <div class="cards">${card('原版正確率',pct(before),name)}${card('新版正確率',pct(after),'ImageNet 微調')}
    ${card('修正',counts.improved,'原錯 → 新對')}${card('退步',counts.regressed,'原對 → 新錯',true)}</div>
    <section class="panel"><h2>配對檢定</h2><p>兩版皆正確 ${counts.both} 張，皆錯 ${counts.neither} 張。檢定使用結果不同的 ${counts.improved+counts.regressed} 張。</p>
    <h3>${test}</h3><p>${interpretation}${caveat}</p></section>`
  report = ['# Malimg 換版回歸',name + ' → ResNet-18 ImageNet 微調',pct(before)+' → '+pct(after),statement,
    '兩版皆對 '+counts.both+' 張，皆錯 '+counts.neither+' 張。',test,interpretation,caveat].join('\n\n')
}

function resetInputs() {
  for (const key in policy) $('#'+key).value = policy[key]
}

function switchView(next) {
  resetInputs()
  view = next
  $('#temporal').hidden = view !== 'time'
  $('#paired').hidden = view === 'time'
  for (const key of ['time','images']) $('#'+key).setAttribute('aria-pressed',key === view)
  $('#notice').textContent = ''
  if (view === 'images') showPair()
  else refresh()
}

function addPack(key,pack) {
  packs.set(key, validate(pack))
  if (packs.size > $('#seed').length) $('#seed').add(new Option('',key))
  const option = [...$('#seed').options].find(opt => opt.value === key)
  option.textContent = (key === 'custom' ? '匯入 · ' : '') + 'Seed ' + pack.seed
}

async function init() {
  for (const seed of ['42','43','44']) addPack(seed, await get('evidence-'+seed+'.json'))
  pairs = await get('images.json')
  $('#seed').onchange = refresh
  $('#time').onclick = () => switchView('time')
  $('#images').onclick = () => switchView('images')
  $('#model').onchange = showPair
  $('form').onsubmit = e => {
    e.preventDefault()
    policy = Object.fromEntries(Object.keys(criteria).map(k=>[k,Number($('#'+k).value)]))
    $('#notice').textContent = ''
    refresh()
  }
  $('form').oninput = () => { $('#notice').textContent = '條件已修改，請按「執行驗收」套用。' }
  $('#reset').onclick = () => {
    for (const key in defaults) $('#'+key).value = defaults[key]
    $('form').requestSubmit()
  }
  range.oninput = () => draw(Number(range.value))
  $('#restore').onclick = () => draw()
  $('#upload').onclick = () => $('#file').click()
  $('#file').onchange = async e => {
    const file = e.target.files[0]
    if (!file) return
    try {
      if (file.size > 2*1024*1024) throw Error('檔案超過 2 MiB')
      addPack('custom', JSON.parse(await file.text()))
      resetInputs()
      $('#seed').value = 'custom'
      $('#notice').textContent = ''
      refresh()
    } catch (error) { $('#notice').textContent = '匯入失敗　'+error.message }
    finally { e.target.value = '' }
  }
  $('#save').onclick = () => {
    const link = document.createElement('a')
    link.href = URL.createObjectURL(new Blob([report],{type:'text/markdown;charset=utf-8'}))
    link.download = 'malchronos-'+view+'.md'
    link.click()
    setTimeout(()=>URL.revokeObjectURL(link.href),1000)
  }
  refresh()
}
init().catch(e => { $('#notice').textContent = e.message })
