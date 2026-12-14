import { readFileSync } from 'node:fs'
import { audit, parseLog } from '../web/audit.mjs'

try {
  const report = audit(parseLog(readFileSync(process.argv[2] ?? 0, 'utf8')), Number(process.argv[3] ?? 2))
  console.log(JSON.stringify(report, null, 2))
  if (report.flagged || report.unfinished) process.exitCode = 1
} catch (error) {
  console.error(error.message)
  process.exitCode = 2
}
