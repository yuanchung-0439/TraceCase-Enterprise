import { audit, parseLog, rules } from './audit.mjs'

const $ = selector => document.querySelector(selector)
const money = cents => '$' + (cents / 100).toFixed(2)
const status = { start:'開始', success:'完成', failure:'失敗', cancel:'取消生效' }
let log, report, source, page, current, matches
const example = await fetch('example.jsonl').then(r => r.text())

function render() {
  const r = report
  $('#name').textContent = source
  $('#metrics').innerHTML = [
    ['執行次數', r.records.length], ['已記錄總費用', money(r.total)],
    ['異常執行', r.flagged], ['待核對費用', money(r.extra)]
  ].map(([title,value]) => '<article>' + title + '<strong>' + value + '</strong></article>').join('')
  $('#summary').textContent = '最高同時執行 ' + r.peak + ' 件　·　未結束 ' + r.unfinished +
    ' 件　·　去除 ' + r.repeated + ' 筆重送事件。待核對費用只計入重複完成或取消後啟動的已知費用，每次執行只計一次。'
  filter()
}

function filter() {
  const keyword = $('#query').value.trim().toLowerCase()
  const type = $('#filter').value
  matches = report.records.filter(({ start, flags, end }) =>
    [start.job, start.run, start.agent].some(v => v.toLowerCase().includes(keyword)) &&
    (type === 'all' || (type === 'flag' && flags.length) || (type === 'pending' && !end) || flags.includes(type)))
  page = 0
  showPage()
}

function showPage() {
  $('#prev').disabled = page === 0
  $('#next').disabled = (page+1)*8 >= matches.length
  $('output').textContent = matches.length ? (page+1) + ' / ' + Math.ceil(matches.length/8) : '0 筆'
  $('#list').replaceChildren()
  for (const record of matches.slice(page*8,page*8+8)) {
    const { start, flags, end } = record
    const row = document.createElement('button')
    row.innerHTML = `<span><b>${start.job}</b><small>${start.run} · ${start.agent}</small></span>
      <span class="${flags.length ? 'warn' : ''}">${flags.map(k => rules[k][0]).join(' / ') || (end ? status[end.type] : '未結束')}</span>
      <b>${end ? money(end.cents) : '—'}</b>`
    row.onclick = () => {
      current?.setAttribute('aria-pressed','false')
      row.setAttribute('aria-pressed','true')
      current = row
      showDetail(record)
    }
    $('#list').append(row)
  }
  if (matches.length) $('#list button').click()
  else $('#detail').textContent = '沒有符合條件的紀錄。'
}

function showDetail({ start, end, first, peer, cancel, flags, concurrent }) {
  const evidence = [cancel, first, peer, start, end].filter(Boolean)
    .sort((a,b) => a.at.localeCompare(b.at) || a.line-b.line)
  $('#detail').innerHTML = `<h2>${start.job}</h2><p>${start.run} · ${start.agent}　啟動時並行 ${concurrent} / ${report.limit}</p>
    ${first ? '<div class="finding">同一工作已由 ' + first.run + ' 成功完成。請確認後續執行是否為預定重跑。</div>' : ''}
    ${cancel ? '<div class="finding">本次執行在工作取消後才開始。</div>' : ''}
    ${peer ? '<div class="finding">啟動時超過運算池上限。時間軸列出一筆同時執行的工作。</div>' : ''}
    ${!end ? '<p>未收到結束事件，費用未知。</p>' : ''}
    <h3>事件時間軸</h3>
    ${evidence.map(e => `<div class="event"><small>${e.at.slice(0,-1).replace('T',' ')} · 第 ${e.line} 行</small>
    ${e.run ?? e.job}　${status[e.type]} ${e.cents === undefined ? '' : money(e.cents)}</div>`).join('')}
    ${flags.length ? '<h3>處理建議</h3>' : ''}
    ${flags.map(key => '<p>'+ rules[key][1] +'</p><a target="_blank" rel="noopener" href="simulator.html#'+key+'">開啟「'+rules[key][0]+'」模擬案例 →</a>').join('')}`
}

function load(text, name, demo) {
  const parsed = parseLog(text)
  const result = audit(parsed, Number($('#limit').value))
  log = parsed
  report = result
  source = name
  $('#reset').hidden = demo
  $('#error').textContent = $('#query').value = ''
  $('#filter').value = 'all'
  render()
}

$('#load').onclick = () => $('#file').click()
$('#file').onchange = async e => {
  const file = e.target.files[0]
  if (!file) return
  try {
    if (file.size > 5 * 1024 ** 2) throw Error('檔案超過 5 MiB')
    load(await file.text(), file.name, false)
  } catch (error) {
    $('#error').textContent = '匯入失敗，保留原報告。' + error.message
  } finally { e.target.value = '' }
}
$('#limit').onchange = () => {
  try {
    report = audit(log, Number($('#limit').value))
    $('#error').textContent = ''
    render()
  } catch (error) {
    $('#limit').value = report.limit
    $('#error').textContent = error.message
  }
}
$('#save').onclick = () => {
  const link = document.createElement('a')
  link.href = URL.createObjectURL(new Blob([JSON.stringify({source,...report},null,2)], {type:'application/json'}))
  link.download = 'relay-audit.json'
  link.click()
  setTimeout(() => URL.revokeObjectURL(link.href), 1000)
}
$('#prev').onclick = () => { page--; showPage() }
$('#next').onclick = () => { page++; showPage() }
$('#filter').onchange = $('#query').oninput = filter
$('#reset').onclick = () => load(example, '範例 · 發票辨識批次', true)
$('#reset').click()
