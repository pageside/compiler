import { add, differenceInBusinessDays, format, formatDistance, formatISO, intervalToDuration, parse } from 'date-fns'
import { sv } from 'date-fns/locale'
import dayjs from 'dayjs'
import 'dayjs/locale/sv'
import customParseFormat from 'dayjs/plugin/customParseFormat'
import relativeTime from 'dayjs/plugin/relativeTime'
import timezone from 'dayjs/plugin/timezone'
import utc from 'dayjs/plugin/utc'
import _ from 'lodash'
import { Color, Euler, Matrix4, Object3D, PerspectiveCamera, Quaternion, Raycaster, SphereGeometry, TorusKnotGeometry, Vector3 } from 'three'
import { z } from 'zod'

const answers: Record<string, unknown> = {}
const day = new Date(2026, 2, 28, 13, 4, 5, 678)

answers.dates = [
  format(day, "EEEE 'den' d MMMM yyyy, 'v.' I HH:mm:ss.SSS xxx", { locale: sv }), format(add(day, { days: 1, hours: 2 }), 'PPPPpppp', { locale: sv }), formatISO(add(day, { months: 11, days: 1 })),
  formatDistance(day, new Date(2025, 0, 1), { locale: sv, addSuffix: true }), intervalToDuration({ start: new Date(2020, 1, 29), end: day }), differenceInBusinessDays(day, new Date(2025, 5, 5)),
  parse('28 mars 2026 9:05 em', 'd MMMM yyyy h:mm b', day, { locale: sv }).toISOString(), day.toLocaleString('sv'), day.toUTCString(),
]

for (const plugin of [customParseFormat, relativeTime, utc, timezone]) dayjs.extend(plugin)
answers.dayjs = [
  dayjs(day).locale('sv').format('dddd D MMMM YYYY HH:mm Z'), dayjs(day).tz('America/New_York').format(), dayjs.tz('2026-03-29 02:30', 'Europe/Stockholm').toISOString(),
  dayjs('05-02-69 1:02:03 PM -05:00', 'MM-DD-YY h:mm:ss A Z').toISOString(), dayjs(day).locale('sv').from(dayjs('2026-01-01')), dayjs(day).startOf('week').add(1, 'quarter' as never).valueOf(),
]

const rows = _.range(50).map(id => ({ id, group: 'abc'[id % 3], value: (id * 7919) % 101, tags: _.times(id % 4, n => `t${n}`) }))
answers.lodash = [
  _(rows).groupBy('group').mapValues(g => _.sumBy(g, 'value')).toPairs().sortBy(1).value(), _.orderBy(rows, ['group', 'value'], ['desc', 'asc']).slice(0, 5), _.merge({ a: [{ b: 1 }] }, { a: [{ c: 2 }, 3] }),
  _.template('<% _.forEach(data.names, n => { %><li><%- n %></li><% }) %>${ data.names.length }', { variable: 'data' })({ names: ['<a>', 'b'] }), _.words('fooBar-bazÅäö 12 XMLHttp'), _.deburr('Åäöéß'), _.kebabCase('XMLHttpRequest 2'),
  _.isEqual(_.cloneDeep(rows), rows), _.cloneDeep(new Map([[{ a: 1 }, new Set([/x/gi, day])]])).size, _.chunk(_.flattenDeep([1, [2, [3, [4]]]]), 3), _.truncate('hi-diddly-ho there', { length: 12, separator: '-' }), _.padStart('é', 4, '-+'),
]

const Order = z.object({
  id: z.uuid(), email: z.email().optional(), total: z.coerce.number().min(1).multipleOf(.5), at: z.iso.datetime(), kind: z.enum(['a', 'b']).default('a'),
  lines: z.array(z.discriminatedUnion('type', [z.object({ type: z.literal('x'), n: z.int() }), z.strictObject({ type: z.literal('y'), s: z.string().trim().regex(/^\p{L}+$/u) })])).nonempty(),
}).refine(o => o.lines.length < 3, { error: 'Too many', path: ['lines'] }).transform(o => ({ ...o, count: o.lines.length }))
answers.zod = [
  Order.safeParse({ id: '6f1c8f0e-7a55-4c5b-9d3a-0a1b2c3d4e5f', total: '12.5', at: '2026-01-02T03:04:05Z', lines: [{ type: 'x', n: 1 }, { type: 'y', s: ' åäö ' }] }),
  z.treeifyError(Order.safeParse({ id: 'x', email: '@', total: .7, at: 'now', kind: 'c', lines: [{ type: 'x', n: 1.5 }, { type: 'y', s: '1', more: 1 }, { type: 'z' }] }).error!),
  z.toJSONSchema(z.object({ a: z.record(z.string(), z.tuple([z.number(), z.null()])), b: z.lazy(() => z.string().max(3).nullable()) })),
]

const camera = new PerspectiveCamera(50, 16 / 9, .1, 100)
camera.position.set(3, 4, 5)
camera.lookAt(0, .5, 0)
camera.updateMatrixWorld()
const child = new Object3D()
const parent = new Object3D().add(child)
parent.rotation.set(.1, .2, .3, 'ZYX')
child.position.set(1, 2, 3)
parent.updateMatrixWorld(true)
// Math.sin and such can have another last digit than in V8.
const round = (value: unknown): unknown => typeof value === 'number' ? Math.round(value * 1e9) / 1e9 : _.isArrayLike(value) && !_.isString(value) ? Array.from(value as unknown[], round) : value
const knot = new TorusKnotGeometry(2, .5, 32, 8)
knot.computeBoundingSphere()
const ray = new Raycaster(new Vector3(0, 0, 5), new Vector3(.01, .02, -1).normalize())
answers.three = [
  new Vector3(1, 2, 3).project(camera).toArray(), child.matrixWorld.toArray(), new Matrix4().makeRotationFromQuaternion(new Quaternion().setFromEuler(new Euler(1, 2, 3))).invert().toArray(),
  Array.from(new SphereGeometry(1, 6, 4).attributes.normal!.array), knot.boundingSphere!.radius, Array.from(knot.index!.array).slice(0, 30), ray.ray.distanceToPoint(new Vector3(1, 1, 1)),
  new Color('hsl(200, 50%, 40%)').offsetHSL(.1, 0, .1).getHexString(), new Color('rebeccapurple').convertSRGBToLinear().toArray(),
].map(round)

html = JSON.stringify(answers, null, 1)
