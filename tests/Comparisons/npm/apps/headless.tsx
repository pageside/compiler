import { FloatingArrow, FloatingPortal, useFloating } from '@floating-ui/react'
import { Disclosure, DisclosureButton, DisclosurePanel, Listbox, ListboxButton, ListboxOption, ListboxOptions, Switch, Tab, TabGroup, TabList, TabPanel, TabPanels } from '@headlessui/react'
import * as Dialog from '@radix-ui/react-dialog'
import * as Select from '@radix-ui/react-select'
import * as Tabs from '@radix-ui/react-tabs'
import clsx from 'clsx'
import { motion } from 'framer-motion'
import { Check, ChevronDown, icons } from 'lucide-react'
import { Button, Calendar, CalendarCell, CalendarGrid, ComboBox, Heading, Input, Label, ListBox, ListBoxItem, NumberField, Popover, Slider, SliderOutput, SliderThumb, SliderTrack } from 'react-aria-components'
import { CalendarDate } from '@internationalized/date'
import { useRef } from 'react'
import { renderToString } from 'react-dom/server.browser'

function Floating() {
  const arrow = useRef(null)
  const { refs, floatingStyles, context } = useFloating({ placement: 'bottom-start', open: true })
  return <><button ref={refs.setReference}>Over</button><FloatingPortal>gone</FloatingPortal><div ref={refs.setFloating} style={floatingStyles}><FloatingArrow ref={arrow} context={context} /></div></>
}

html = renderToString(
  <>
    <Dialog.Root defaultOpen><Dialog.Trigger>Open</Dialog.Trigger><Dialog.Title>Title</Dialog.Title><Dialog.Close asChild><a href="#x">Close</a></Dialog.Close></Dialog.Root>
    <Tabs.Root defaultValue="b" orientation="vertical"><Tabs.List loop><Tabs.Trigger value="a">A</Tabs.Trigger><Tabs.Trigger value="b">B</Tabs.Trigger></Tabs.List><Tabs.Content value="b">In B</Tabs.Content></Tabs.Root>
    <Select.Root defaultValue="1" name="n"><Select.Trigger><Select.Value placeholder="Choose" /><Select.Icon><ChevronDown /></Select.Icon></Select.Trigger></Select.Root>
    <Disclosure defaultOpen>{({ open }) => <><DisclosureButton className={clsx('a', { open })}>{open ? 'Hide' : 'Show'}</DisclosureButton><DisclosurePanel>Panel</DisclosurePanel></>}</Disclosure>
    <Listbox defaultValue="x"><ListboxButton>x</ListboxButton><ListboxOptions static><ListboxOption value="x">{({ selected }) => <>{selected && <Check size={12} />}x</>}</ListboxOption></ListboxOptions></Listbox>
    <Switch checked name="on" onChange={() => {}} /><TabGroup defaultIndex={1}><TabList><Tab>1</Tab><Tab>2</Tab></TabList><TabPanels><TabPanel>One</TabPanel><TabPanel>Two</TabPanel></TabPanels></TabGroup>
    <motion.div initial={{ opacity: 0, x: -20, rotate: 45 }} animate={{ opacity: 1 }} whileHover={{ scale: 1.1 }}><motion.svg viewBox="0 0 1 1"><motion.path d="M0 0" initial={{ pathLength: .5 }} /></motion.svg></motion.div>
    <Floating />{Object.entries(icons).slice(0, 200).map(([name, Icon]) => <Icon key={name} aria-label={name} strokeWidth={1} />)}
    <Calendar aria-label="Day" defaultValue={new CalendarDate(2026, 1, 2)}><Heading /><CalendarGrid>{date => <CalendarCell date={date} />}</CalendarGrid></Calendar>
    <NumberField defaultValue={1024.5} formatOptions={{ style: 'currency', currency: 'EUR' }}><Label>Total</Label><Input /><Button slot="increment">+</Button></NumberField>
    <Slider defaultValue={30}><Label>Size</Label><SliderOutput /><SliderTrack><SliderThumb /></SliderTrack></Slider>
    <ComboBox defaultSelectedKey="b"><Label>Which</Label><Input /><Popover><ListBox><ListBoxItem id="a">A</ListBoxItem><ListBoxItem id="b">B</ListBoxItem></ListBox></Popover></ComboBox>
  </>,
)
