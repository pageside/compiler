import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query'
import i18next from 'i18next'
import { atom, createStore, Provider, useAtomValue } from 'jotai'
import { useForm } from 'react-hook-form'
import { I18nextProvider, initReactI18next, Trans, useTranslation } from 'react-i18next'
import { Link, NavLink, Outlet, Route, Routes, StaticRouter, useLocation, useParams } from 'react-router'
import Select from 'react-select'
import useSWR, { SWRConfig } from 'swr'
import { create } from 'zustand'
import { persist } from 'zustand/middleware'
import { renderToString } from 'react-dom/server.browser'

const count = atom(2)
const twice = atom(get => get(count) * 2)
const store = createStore()
store.set(count, 21)
const useCart = create(persist<{ items: string[]; add: (item: string) => void }>((set, get) => ({ items: ['a'], add: item => set({ items: [...get().items, item] }) }), { name: 'cart' }))
useCart.getState().add('b')
const client = new QueryClient()
client.setQueryData(['order', 7], { name: 'Seven', lines: [1, 2, 3] })
const i18n = i18next.createInstance()
void i18n.use(initReactI18next).init({
  lng: 'sv', fallbackLng: 'en', initAsync: false, interpolation: { escapeValue: false },
  resources: { sv: { translation: { rows_one: '{{count}} rad', rows_other: '{{count}} rader', by: 'Av <1>{{name}}</1>', sum: '{{value, number(minimumFractionDigits: 2)}}' } }, en: { translation: { only: 'Only in English' } } },
})

function Order() {
  const { id } = useParams()
  const { search } = useLocation()
  const { data, status } = useQuery({ queryKey: ['order', Number(id)], queryFn: () => ({ name: 'none', lines: [] as number[] }) })
  const { data: user, isLoading } = useSWR('/user', () => 'none')
  const { t } = useTranslation()
  const { register, formState } = useForm({ defaultValues: { name: 'Åsa', on: true } })
  return (
    <section>
      {search} {status} {data?.name} {user} {String(isLoading)} {useAtomValue(twice)} {useCart(s => s.items).join()}
      {[0, 1, 2].map(count => <p key={count}>{t('rows', { count })}</p>)}<p>{t('only')} {t('sum', { value: 1234567.891 })}</p><Trans i18nKey="by">Av <b>{{ name: 'Bo' } as never}</b></Trans>
      <form><input {...register('name', { required: true, maxLength: 9 })} /><input type="checkbox" {...register('on')} />{String(formState.isDirty)}</form>
      <Select instanceId="s" isMulti options={['a', 'b', 'c'].map(value => ({ value, label: value.toUpperCase() }))} defaultValue={[{ value: 'b', label: 'B' }]} />
    </section>
  )
}

html = renderToString(
  <StaticRouter location="/orders/7?tab=lines">
    <QueryClientProvider client={client}><Provider store={store}><I18nextProvider i18n={i18n}><SWRConfig value={{ fallback: { '/user': 'Ann' } }}>
      <NavLink to="/orders">Orders</NavLink><Link to="../other" relative="path" state={1}>Other</Link>
      <Routes><Route path="/" element={<main><Outlet /></main>}><Route path="orders/:id" element={<Order />} /><Route path="*" element="Not found" /></Route></Routes>
    </SWRConfig></I18nextProvider></Provider></QueryClientProvider>
  </StaticRouter>,
)
