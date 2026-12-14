import { readFileSync } from 'node:fs'
import { assess, markdown } from '../web/assessment.mjs'

try {
  const read = path => JSON.parse(readFileSync(path,'utf8'))
  const result = assess(read(process.argv[2] ?? new URL('../web/evidence-42.json',import.meta.url)),
    process.argv[3] ? read(process.argv[3]) : undefined)
  process.stdout.write(markdown(result))
  if (result.status !== 'passed') process.exitCode = 1
} catch (error) {
  console.error(error.message)
  process.exitCode = 2
}
