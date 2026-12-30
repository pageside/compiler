/** @jsxImportSource preact */
import { Component, createContext, Fragment, options, type ComponentChildren } from 'preact'
import { memo, useDeferredValue } from 'preact/compat'
import { useContext, useId, useMemo, useReducer, useState } from 'preact/hooks'
import { renderToString } from 'preact-render-to-string'

const Level = createContext(0)
const Tree = memo(({ depth, children }: { depth: number; children?: ComponentChildren }) => {
  const level = useContext(Level)
  const [id, value] = [useId(), useDeferredValue(depth)]
  return <li id={id} class={`l${level}`} style={{ '--depth': value, paddingLeft: level * 4 }}>{children}<Level.Provider value={level + 1}>{depth > 0 && <ul>{[1, 2].map(n => <Tree key={n} depth={depth - 1}>{n}</Tree>)}</ul>}</Level.Provider></li>
})
const Broken = () => {
  throw new Error('on purpose')
}
class Safe extends Component<{ children: ComponentChildren }, { error?: Error }> {
  static getDerivedStateFromError = (error: Error) => ({ error })
  render = () => this.state.error ? <em>{this.state.error.message}</em> : this.props.children
}
const App = () => {
  const [on, toggle] = useReducer((was: boolean) => !was, true)
  const [names] = useState(() => ['<a>', '"b"'])
  return <Fragment><button onClick={toggle} disabled={!on}>{on && 'On'}</button>{useMemo(() => names.map(n => <p title={n}>{n}</p>), [names])}<input value="x" checked /><Tree depth={4}>0</Tree><Safe><Broken /></Safe></Fragment>
}

;(options as { errorBoundaries?: boolean }).errorBoundaries = true
html = renderToString(<App />)
