// Runs in Node, beside the scripts. C# calls the function that this gives with the name of something in `can`, and what that takes. It gives an
// array with the value, or with undefined, what was thrown, its message and where it happened. What is new goes here, and C# stays the same.
const vm = require('node:vm')

/** Without a folder, scripts only find the language. With one, they are where Node's own code is, and have all of Node. */
const scope = folder === null ? vm.createContext(vm.constants.DONT_CONTEXTIFY) : globalThis
const own = { filename: 'Pageside.Engine' }
const inScope = code => (scope === globalThis ? vm.runInThisContext(code, own) : vm.runInContext(code, scope, own))
const importModuleDynamically = folder === null ? undefined : vm.constants.USE_MAIN_CONTEXT_DEFAULT_LOADER

// So that arrays, errors and functions from here have the same prototypes as those that scripts make.
const ArrayOfScope = inScope('Array')
const arrayOf = inScope('values => [...values]')
const errorOf = inScope('message => new Error(message)')
const functionOf = inScope('(name, length, run) => Object.defineProperties((...args) => run(args), { name: { value: name }, length: { value: length } })')
const fromCSharp = value => (Array.isArray(value) && !(value instanceof ArrayOfScope) ? arrayOf(value.map(fromCSharp)) : value)

if (folder === null) {
  // V8 has one that writes nowhere.
  delete scope.console
  for (const name of ['uncaughtException', 'unhandledRejection']) process.on(name, () => {})
} else {
  globalThis.require = require('node:module').createRequire(require('node:path').join(folder, 'script.js'))
  // Each of these would end the whole program, and not only the script.
  for (const name of ['uncaughtException', 'unhandledRejection']) process.on(name, error => console.error(error))
  for (const name of ['exit', 'reallyExit', 'abort']) process[name] = () => { throw new Error(`A script can't use process.${name}.`) }
}

/** Node says that the code here comes from the file of the program. */
const here = new Error().stack.split('\n')[1].replace(/^ *at (?:.*\()?|:\d+:\d+\)?$/g, '')
const isOurs = line => line.startsWith('    at ') && (line.includes(`${here}:`) || /\(?(?:Pageside\.Engine|node:(?:vm|internal\/[\w/]+)):/.test(line))

/** How much to add to the column of an error on the first line, when a script can't be read. V8 doesn't do it in that text. */
const offsets = new WeakMap()
function read(code, filename, columnOffset, made) {
  try {
    return new vm.Script(code, {
      filename, columnOffset, importModuleDynamically, displayErrors: true, cachedData: made === undefined ? undefined : Buffer.from(made, 'latin1'),
    })
  } catch (error) {
    offsets.set(error, columnOffset)
    throw error
  }
}

/** What an error says, and where it happened, without the functions here and in Node that called the script. */
function describe(error) {
  const isError = error !== null && typeof error === 'object' && error.message !== undefined
  const message = isError ? `${error.name}: ${error.message}` : String(error)
  let details = isError && typeof error.stack === 'string' && error.stack ? error.stack : message
  // When a script can't be read, the place is first, then the line, and under it a mark.
  const place = /^(.*:(\d+))\n.*\n( *)\^+\n(?:.*\n)*?\n?(?=\w*Error: )/.exec(details)
  if (place) {
    const column = place[3].length + 1 + (place[2] === '1' ? offsets.get(error) ?? 0 : 0)
    details = `${details.slice(place[0].length).split('\n    at ')[0]}\n    at ${place[1]}:${column}`
  }
  details = details.split('\n').filter(line => !isOurs(line)).join('\n')
  return [message, details]
}

const can = {
  /** `made` is what V8 made of the code before, as text with a byte in each character. */
  execute(code, filename, columnOffset, made) {
    const script = read(code, filename, columnOffset, made)
    return scope === globalThis ? script.runInThisContext({ displayErrors: false }) : script.runInContext(scope, { displayErrors: false })
  },
  compile: (code, filename, columnOffset) => read(code, filename, columnOffset).createCachedData().toString('latin1'),
  invoke: (name, ...args) => scope[name](...args.map(fromCSharp)),
  define(name, length) {
    const value = functionOf(name, length, args => {
      const [isError, result] = callCSharp(name, ...args)
      if (isError) throw typeof result === 'string' ? errorOf(result) : result[0]
      return fromCSharp(result)
    })
    Object.defineProperty(scope, name, { value, writable: true, configurable: true })
  },
  get: (object, name) => object[name],
  text: String,
  number: Number,
  big: BigInt,
  describe,
  /** The array gets what the promise gave, if it is done. */
  watch(promise) {
    const answer = []
    promise.then(value => answer.push(false, value), error => answer.push(true, error))
    return answer
  },
  /** Tells C# when the function is done, if it gives a promise. */
  start(id, name, ...args) {
    const answer = (...values) => callCSharp(id, ...values)
    Promise.resolve(scope[name](...args.map(fromCSharp))).then(value => answer(value), error => answer(undefined, error, ...describe(error)))
  },
}

return (what, ...args) => {
  try {
    return [can[what](...args)]
  } catch (error) {
    try {
      return [undefined, error, ...describe(error)]
    } catch {
      return [undefined, error, 'The script threw something that has no text.', 'The script threw something that has no text.']
    }
  }
}
