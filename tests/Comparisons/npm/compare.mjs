// Compares the compiler, the minifier and the engine with other programs, on packages from npm. known.txt has the differences that are known
// and don't matter, and it is an error if there are others.
//
//   npm ci --ignore-scripts
//   node compare.mjs               The packages have to be installed first, and .NET too.
//   node compare.mjs antd          Only the files and apps with this in their names. Shows how they differ.
//   node compare.mjs memory        Only how much memory the apps take.
//   node compare.mjs --update      Writes known.txt and memory.txt again.
//
// 1. Each file in the packages is compiled and minified. esbuild has to understand the JavaScript. What TypeScript and JSX became has to be the
//    same as from esbuild, and CSS has to be the same as from esbuild or as the CSS that it was made of. Lightning CSS reads them all, so that
//    it doesn't matter how they are written. All files together must not be larger than from esbuild.
// 2. The apps in apps/ are bundled, in development and production, minified or not. In the engine and in V8 they have to give the same HTML as
//    when esbuild bundles them and V8 runs them. V8 comes with Node, and is only used here.
// 3. The apps are rendered many times in the engine. memory.txt has how much memory a page takes, and it is an error if it is clearly more.
import { spawn } from 'node:child_process'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { extname, join } from 'node:path'
import { createInterface } from 'node:readline'
import { fileURLToPath } from 'node:url'
import vm from 'node:vm'
import { build, transform } from 'esbuild'
import { transform as transformCss } from 'lightningcss'

// The apps write dates.
process.env.TZ = 'Europe/Stockholm'
const here = fileURLToPath(new URL('.', import.meta.url))
const packages = join(here, 'node_modules')
const made = join(here, '../../../artifacts/npm')
const known = join(here, 'known.txt')
const memory = join(here, 'memory.txt')
const isUpdate = process.argv.includes('--update')
const part = process.argv.slice(2).find(a => a !== '--update')
const isChosen = name => !part || name.includes(part)
const differences = new Map()

/** Runs ours.cs. It is built again first, since dotnet run doesn't see when only the projects that it uses have changed. */
async function* ours(...args) {
  const child = spawn('dotnet', ['run', '--no-cache', '-c', 'Release', join(here, 'ours.cs'), '--', ...args], { stdio: ['ignore', 'pipe', 'inherit'] })
  const ended = new Promise(done => child.on('close', done))
  for await (const line of createInterface({ input: child.stdout })) {
    if (!line.startsWith('{')) throw new Error(line)
    yield JSON.parse(line)
  }
  if (await ended) throw new Error('ours.cs ended with an error.')
}

/** Says where two texts begin to differ. */
function compare(name, a, b) {
  if (a === b) return
  let at = 0
  while (a[at] === b[at]) at++
  const around = text => JSON.stringify(text.slice(Math.max(0, at - 80), at + 120))
  differences.set(name, `ours:   ${around(a)}\n  theirs: ${around(b)}`)
}

// 1. The files

const loaders = { '.ts': 'ts', '.mts': 'ts', '.tsx': 'tsx' }
const quiet = { logLevel: 'silent', legalComments: 'none', target: 'esnext', jsx: 'automatic' }
const browsers = ['chrome111', 'firefox114', 'safari16.4']
const version = (major, minor = 0) => (major << 16) | (minor << 8)
const targets = { chrome: version(111), firefox: version(114), safari: version(16, 4) }

/** The same without differences that mean nothing: esbuild imports jsx as jsx, and we as _jsx. */
const plain = async (code, loader) => (await transform(code, { ...quiet, loader, minifyWhitespace: true })).code
  .replace(/\b(\w+) as _\1\b/g, '$1').replace(/\b_(jsxs?|Fragment|createElement)\b/g, '$1')

function plainCss(code) {
  // Two times, since it finds more to put together in what it has written itself.
  for (let time = 0; time < 2; time++) code = transformCss({ filename: 'a.css', code: Buffer.from(code), minify: true, targets, errorRecovery: true }).code.toString()
  // It doesn't look into var() and calc(), or into properties that it doesn't know.
  return code.replace(/"(?:[^"\\]|\\.)*"|\/\*[^]*?\*\/\n?|\btransparent\b|\byellow\b|(?<![\w.#-])0(?:px|rem)\b|(?<=--[\w-]+:)\s+|(?<=\()\s+|\s+(?=\))|\s*[*/,]\s*/g, found =>
    found.startsWith('/*') ? '' : found === 'transparent' ? '#0000' : found === 'yellow' ? '#ff0' : found.startsWith('0') ? '0' : found.startsWith('"') ? found : found.trim())
    .replace(/([\w-]+:[^;{}]+;)\1+/g, '$1')
}

const counts = { files: 0, translated: 0, css: 0 }
const sizes = { JavaScript: [0, 0], CSS: [0, 0] }

async function compareFile({ path, code, minified, error }) {
  const source = readFileSync(join(packages, path), 'utf8')
  const isCss = extname(path) === '.css'
  const loader = isCss ? 'css' : loaders[extname(path)] ?? 'jsx'
  const theirs = await transform(source, { ...quiet, loader, legalComments: 'inline', minify: true, target: isCss ? browsers : 'esnext' }).then(r => r.code, () => null)
  // Some files are made to be wrong, or are templates.
  if (theirs === null) return
  counts.files++
  if (error) return differences.set(path, error)
  const size = sizes[isCss ? 'CSS' : 'JavaScript']
  size[0] += Buffer.byteLength(minified)
  size[1] += Buffer.byteLength(theirs)
  if (isCss) {
    counts.css++
    const ours = plainCss(minified)
    // esbuild and Lightning CSS don't move rules out of other rules in the same way, and either is right.
    return ours !== plainCss(theirs) && compare(path, ours, plainCss(source))
  }
  const wrong = await transform(minified, { ...quiet, loader: 'js' }).then(() => null, e => e.message)
  if (wrong) return differences.set(path, `esbuild can't read what we minified. ${wrong}`)
  if (code !== null) {
    counts.translated++
    compare(path, await plain(code, 'js').catch(e => e.message), await plain(source, loader))
  }
}

async function compareFiles() {
  const running = new Set()
  for await (const file of ours('files', packages)) {
    if (!isChosen(file.path)) continue
    const work = compareFile(file).catch(e => differences.set(file.path, String(e))).finally(() => running.delete(work))
    running.add(work)
    if (running.size > 64) await Promise.race(running)
  }
  await Promise.all(running)
  console.log(`${counts.files} files. ${counts.translated} of them have TypeScript or JSX, and ${counts.css} are CSS.`)
  for (const [kind, [our, their]] of Object.entries(sizes)) {
    console.log(`Minified ${kind}: ${Math.round(our / 1000)} kB from us, and ${Math.round(their / 1000)} kB from esbuild.`)
    if (our > their) differences.set(`the size of ${kind}`, 'It is larger than from esbuild.')
  }
}

// 2. The apps

const host = new vm.Script(readFileSync(join(here, 'host.js'), 'utf8'))

/** React writes in development where in the script a component is, and that isn't the same place. */
const withoutPlaces = html => html?.replace(/ data-c?stck="[^"]*"/g, '') ?? 'It gave no HTML.'

/** Runs a script in V8, with nothing around it but what the engine has too. */
async function run(script) {
  const context = vm.createContext()
  host.runInContext(context)
  vm.runInContext(script, context)
  await new Promise(setImmediate)
  return { html: withoutPlaces(context.html), warnings: context.warnings }
}

async function compareApps() {
  mkdirSync(made, { recursive: true })
  const references = new Map()
  let count = 0
  for await (const { app, mode, isMinified, file, html, error } of ours('apps', join(here, 'apps'), made)) {
    const name = `apps/${app}.tsx, ${mode}${isMinified ? ', minified' : ''}`
    if (!isChosen(name)) continue
    count++
    if (error) {
      differences.set(name, error)
      continue
    }
    const key = `${app}.${mode}`
    if (!references.has(key)) {
      references.set(key, build({
        entryPoints: [join(here, 'apps', `${app}.tsx`)], outfile: join(made, `${key}.esbuild.js`), bundle: true, format: 'iife', platform: 'neutral', ...quiet, legalComments: undefined, logLevel: 'error',
        conditions: ['worker', 'module', mode], mainFields: ['module', 'main'], define: { 'process.env.NODE_ENV': JSON.stringify(mode) },
        alias: Object.fromEntries(['stream', 'tty', 'util'].map(n => [n, './missing.cjs'])), absWorkingDir: here,
      }).then(() => run(readFileSync(join(made, `${key}.esbuild.js`), 'utf8'))))
    }
    const theirs = await references.get(key).catch(e => ({ html: `It went wrong. ${e.stack}`, warnings: [] }))
    writeFileSync(join(made, `${key}.html`), theirs.html)
    for (const warning of part && !isMinified ? theirs.warnings : []) console.log(`${name} warns: ${warning}`)
    compare(`${name}, in the engine`, withoutPlaces(html), theirs.html)
    compare(`${name}, in V8`, await run(readFileSync(file, 'utf8')).then(r => r.html, e => e.stack), theirs.html)
  }
  console.log(`${references.size / 2} apps, each bundled in ${count / (references.size / 2)} ways.`)
}

// 3. The memory

const linesOf = file => readFileSync(file, { encoding: 'utf8', flag: 'a+' }).split('\n')

async function measureMemory() {
  const before = new Map(linesOf(memory).filter(l => l && !l.startsWith('#')).map(l => [l.slice(0, l.lastIndexOf(' ')), +l.slice(l.lastIndexOf(' ') + 1)]))
  const now = []
  for await (const { app, isNew, bytes } of ours('memory', join(here, 'apps'))) {
    const [name, size] = [`apps/${app}.tsx${isNew ? ' with new styles' : ''}`, Math.round(bytes / 1000)]
    now.push(`${name} ${size}`)
    console.log(`A page with ${name} takes ${size} kB.`)
    // It is almost the same each time, but not when .NET itself is another.
    if (!(size < before.get(name) * 1.1)) differences.set(`the memory of ${name}`, `It takes ${size} kB, and it was ${before.get(name)} kB.`)
    else if (size < before.get(name) * 0.9) console.log(`That is less than the ${before.get(name)} kB that it was, so run with --update.`)
  }
  if (isUpdate) writeFileSync(memory, [...linesOf(memory).filter(l => l.startsWith('#')), ...now.sort(), ''].join('\n'))
}

// The answer

if (part !== 'memory') await compareApps()
if (part !== 'memory' && !part?.startsWith('apps/')) await compareFiles()
if (!part || part === 'memory') await measureMemory()
if (isUpdate) for (const name of differences.keys()) if (name.startsWith('the memory')) differences.delete(name)
const names = [...differences.keys()].sort()
const lines = linesOf(known)
if (isUpdate && !part) {
  writeFileSync(known, [...lines.filter(l => l.startsWith('#')), ...names, ''].join('\n'))
  console.log(`known.txt has ${names.length} differences now.`)
} else {
  const isKnown = new Set(lines)
  const unknown = names.filter(n => !isKnown.has(n))
  for (const name of part ? names : unknown) console.log(`${name}\n  ${differences.get(name)}`)
  const gone = part ? [] : lines.filter(l => l && !l.startsWith('#') && !differences.has(l))
  if (gone.length) console.log(`These don't differ any more, so run with --update:\n${gone.join('\n')}`)
  console.log(unknown.length ? `${unknown.length} new differences.` : 'Nothing differs that didn\'t before.')
  process.exitCode = unknown.length ? 1 : 0
}
