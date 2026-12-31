import { Component, createContext, forwardRef, Fragment, lazy, memo, Suspense, use, useCallback, useEffect, useId, useMemo, useReducer, useRef, useState, useSyncExternalStore, type ReactNode } from 'react'
import { renderToString } from 'react-dom/server.browser'

enum Status { Open, Paid = 4, Sent }
interface Order { id: number; name: string; total: number; status: Status; tags?: string[] }

const Theme = createContext<{ color: string } | null>(null)
const orders: Order[] = Array.from({ length: 40 }, (_, id) => ({
  id, name: `Order <${id}> & "co"`, total: (id * 7919) % 1000 / 7, status: [Status.Open, Status.Paid, Status.Sent][id % 3]!, tags: id % 4 ? ['å', '😀'] : undefined,
}))
const money = new Intl.NumberFormat('sv-SE', { style: 'currency', currency: 'SEK' })
const Later = lazy(() => new Promise<never>(() => {}))
const store = { subscribe: () => () => {}, get: () => orders.length }

const Row = memo(function Row({ order: { id, name, total, status, tags = [] }, ...rest }: { order: Order; className?: string }) {
  const theme = use(Theme)
  return (
    <tr key={id} {...rest} style={{ color: theme?.color, marginTop: id, lineHeight: 1.5, WebkitLineClamp: 2, '--id': id } as object}>
      <td>{name}</td>
      <td data-total={total}>{money.format(total)}</td>
      <td>{Status[status]}{' '}{tags.map((tag, at) => <b key={at}>{tag}</b>)}</td>
    </tr>
  )
})

const Field = forwardRef<HTMLInputElement, { label: string; children?: ReactNode }>(({ label, children }, ref) => {
  const id = useId()
  return <p><label htmlFor={id}>{label}</label><input id={id} ref={ref} defaultValue={label} autoFocus readOnly required={false} aria-invalid={false} tabIndex={0} />{children}</p>
})

class Counter extends Component<{ from: number }, { count: number }> {
  static defaultProps = { from: 3 }
  state = { count: this.props.from }
  #double = () => this.state.count * 2
  static getDerivedStateFromProps = (_: object, state: { count: number }) => ({ count: state.count + 1 })
  render() {
    return <output onClick={() => this.setState({ count: 0 })}>{this.#double()}</output>
  }
}

function useTotal(rows: Order[]) {
  const [state, send] = useReducer((sum: number, more: number) => sum + more, 10)
  if (state < 100) send(30)
  return useMemo(() => rows.reduce((sum, r) => sum + r.total, state), [rows, state])
}

function App() {
  enum Step { First = 1, Second }
  enum Step { Third = Second + 1 }
  const [text, setText] = useState(() => 'a "b" & <c>')
  const count = useSyncExternalStore(store.subscribe, store.get, store.get)
  const input = useRef<HTMLInputElement>(null)
  const change = useCallback((next: string) => setText(next), [])
  const total = useTotal(orders)
  useEffect(() => change('never on the server'))
  return (
    <Theme value={{ color: 'red' }}>
      <title>{`${count} orders`}</title>
      <meta name="description" content={text} />
      <main className="a b" hidden={false} contentEditable suppressContentEditableWarning>
        {text}{0}{null}{false}{''}{[1, 'two', <i key="i">{3n.toString()}</i>]}
        <Field label="First" ref={input}><Field label="In it" /></Field>
        <Counter /><Counter from={-1} />
        <table><tbody>{orders.map(order => <Row key={order.id} order={order} className={order.id % 2 ? 'odd' : undefined} />)}</tbody></table>
        <p>{total.toFixed(3)} {Step[Step.Third]}</p>
        <Suspense fallback={<em>Wait</em>}><Later /></Suspense>
        <select defaultValue={['b', 'c']} multiple><option value="a">A</option><option value="b">B</option><option>c</option></select>
        <textarea defaultValue={'\n first line is kept'} />
        <svg viewBox="0 0 10 10"><path d="M0 0L10 10" strokeWidth={2} strokeLinecap="round" xlinkHref="#a" /></svg>
        <div dangerouslySetInnerHTML={{ __html: '<script>alert(1)</script>' }} />
        <Fragment><img src="/a.png" srcSet="/b.png 2x" alt="" /><a href="?a=1&b=2" download>Ladda ner</a></Fragment>
      </main>
    </Theme>
  )
}

html = renderToString(<html lang="sv"><body><App /></body></html>)
