// What the apps need besides the language. The engine and Node get the same, so that the packages make the same choices in both.
{
  const nothing = () => {}
  let seed = 1
  Math.random = () => (seed = (seed * 16807) % 2147483647) / 2147483647
  Date.now = () => Date.UTC(2026, 0, 2, 3, 4, 5)

  Object.assign(globalThis, {
    html: undefined,
    // React says here what is wrong in an app.
    warnings: [],
    self: globalThis,
    global: globalThis,
    navigator: { userAgent: '', language: 'en-US', languages: ['en-US'], platform: '' },
    process: { env: {}, browser: true },
    setTimeout: () => 1,
    setInterval: () => 1,
    clearTimeout: nothing,
    clearInterval: nothing,
    queueMicrotask: run => void Promise.resolve().then(run),
    performance: { now: () => 0, mark: nothing, measure: nothing },
    MessageChannel: class {
      port1 = {}
      port2 = { postMessage: nothing }
    },
    AbortController: class {
      signal = { aborted: false, addEventListener: nothing, removeEventListener: nothing }
      abort() {}
    },
    TextEncoder: class {
      encode = text => Uint8Array.from(unescape(encodeURIComponent(text)), c => c.charCodeAt(0))
    },
    TextDecoder: class {
      decode = bytes => decodeURIComponent(escape(String.fromCharCode(...bytes)))
    },
    URLSearchParams: class {
      #all = []
      constructor(from = '') {
        for (const pair of typeof from === 'string' ? from.replace(/^\?/, '').split('&').filter(Boolean) : []) this.#all.push(pair.split('=').map(decodeURIComponent))
      }
      get = name => this.#all.find(p => p[0] === name)?.[1] ?? null
      getAll = name => this.#all.filter(p => p[0] === name).map(p => p[1])
      has = name => this.#all.some(p => p[0] === name)
      append = (name, value) => this.#all.push([name, String(value)])
      forEach = run => this.#all.forEach(([name, value]) => run(value, name))
      toString = () => this.#all.map(p => p.map(encodeURIComponent).join('=')).join('&')
      [Symbol.iterator] = () => this.#all[Symbol.iterator]()
    },
    URL: class {
      constructor(address, base = '') {
        const [, origin = '', pathname = '/', search = '', hash = ''] = /^(\w+:\/\/[^/?#]*)?([^?#]*)(\?[^#]*)?(#.*)?$/.exec(address)
        Object.assign(this, { origin: origin || /^\w+:\/\/[^/?#]*/.exec(base)?.[0], pathname: pathname || '/', search, hash, searchParams: new URLSearchParams(search) })
        this.href = this.origin + this.pathname + search + hash
      }
      toString() {
        return this.href
      }
    },
  })
  const warn = (...args) => void warnings.push(args.map(String).join(' '))
  globalThis.console = { log: nothing, info: nothing, debug: nothing, group: nothing, groupCollapsed: nothing, groupEnd: nothing, warn, error: warn }
}
