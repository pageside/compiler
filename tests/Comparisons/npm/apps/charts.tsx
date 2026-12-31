import { scaleBand, scaleLinear, scaleLog, scaleTime } from 'd3-scale'
import { area, curveBasis, curveMonotoneX, curveNatural, line, pie, stack, stackOffsetWiggle } from 'd3-shape'
import { Cross, Curve, Dot, LabelList, Legend, Line, LineChart, Polygon, Rectangle, Sector, Surface, Symbols, Text, Trapezoid, XAxis } from 'recharts'
import { renderToString } from 'react-dom/server.browser'

const data = Array.from({ length: 24 }, (_, at) => ({ name: `Day ${at}`, a: Math.round(500 + 400 * Math.sin(at / 3)), b: (at * 7919) % 613, c: at ** 2 }))
const x = scaleBand(data.map(d => d.name), [0, 600]).padding(.1)
const y = scaleLinear([0, 913], [300, 0]).nice()
const time = scaleTime([new Date(2026, 2, 1), new Date(2026, 9, 31)], [0, 600])
const points = data.map(d => ({ x: x(d.name)!, y: y(d.a) }))
const at = (d: typeof data[number]) => x(d.name)!

// The charts themselves only draw in the browser, when they know how large they are.
html = renderToString(
  <>
    <LineChart width={600} height={300} data={data}><XAxis dataKey="name" /><Legend /><Line dataKey="a" /><LabelList /></LineChart>
    <Surface width={600} height={300}>
      {(['linear', 'monotone', 'step', 'basis', 'natural', 'bumpX'] as const).map(type => <Curve key={type} type={type} points={points} stroke="#84d" />)}
      {data.map(d => <Rectangle key={d.name} x={at(d)} y={y(d.b)} width={x.bandwidth()} height={300 - y(d.b)} radius={[4, 4, 0, 0]} fill={`hsl(${d.b} 50% 50%)`} />)}
      {pie<typeof data[number]>().value(d => d.b).padAngle(.02)(data.slice(0, 6)).map(p => <Sector key={p.index} cx={150} cy={150} innerRadius={40} outerRadius={90} startAngle={p.startAngle * 180 / Math.PI} endAngle={p.endAngle * 180 / Math.PI} cornerRadius={3} />)}
      {(['circle', 'cross', 'diamond', 'square', 'star', 'triangle', 'wye'] as const).map((type, n) => <Symbols key={type} type={type} cx={n * 20} cy={10} size={90} />)}
      <Dot cx={1} cy={2} r={3} /><Cross x={5} y={5} top={0} left={0} width={9} height={9} /><Polygon points={points.slice(0, 5)} /><Trapezoid x={0} y={0} upperWidth={9} lowerWidth={20} height={7} /><Text width={50} angle={30}>Many words in it</Text>
      {[curveBasis, curveMonotoneX, curveNatural].map((curve, n) => <path key={n} d={line(at, d => y(d.a)).curve(curve)(data)!} />)}
      {stack<typeof data[number]>().keys(['a', 'b', 'c']).offset(stackOffsetWiggle)(data).map(s => <path key={s.key} d={area<typeof s[number]>(d => at(d.data), d => y(d[0]), d => y(d[1])).digits(5)(s)!} />)}
      {y.ticks(7).map(t => <text key={t} y={y(t)}>{y.tickFormat(7, 's')(t)}</text>)}{time.ticks(9).map(t => <text key={+t} x={time(t)}>{time.tickFormat()(t)}</text>)}
      {scaleLog([1, 1e6], ['#f00', '#00f']).ticks(20).map(t => <circle key={t} fill={scaleLog([1, 1e6], ['#f00', 'hsl(240 90% 40%)'])(t)} />)}
    </Surface>
  </>,
)
