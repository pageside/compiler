import { Accordion, Anchor, Badge, Button, Code, createTheme, Grid, Group, MantineProvider, MultiSelect, NumberInput, Pagination, Paper, PasswordInput, Progress, RingProgress, SegmentedControl, SimpleGrid, Slider, Stack, Stepper, Table, Tabs, TextInput, Timeline, Title } from '@mantine/core'
import { renderToString } from 'react-dom/server.browser'

html = renderToString(
  <MantineProvider defaultColorScheme="dark" theme={createTheme({ primaryColor: 'teal', defaultRadius: 'md', fontFamily: 'serif' })}>
    <Title order={2}>Orders</Title><Group justify="space-between" mt={{ base: 4, sm: 'xl' }}><Button variant="gradient" gradient={{ from: 'red', to: 'blue', deg: 45 }}>Save</Button><Badge color="lime.4" variant="light">New</Badge><Anchor href="/a">a</Anchor></Group>
    <SimpleGrid cols={{ base: 1, md: 3 }}>{[1, 2, 3].map(n => <Paper key={n} shadow="xs" p="md" withBorder>{n}</Paper>)}</SimpleGrid><Grid><Grid.Col span={{ base: 12, md: 4 }}>x</Grid.Col></Grid>
    <Stack><TextInput label="Name" error="Wrong" withAsterisk /><PasswordInput label="Secret" /><NumberInput defaultValue={1234.5} thousandSeparator=" " /><MultiSelect data={['a', 'b']} defaultValue={['b']} label="Many" /><Slider defaultValue={40} marks={[{ value: 20, label: '20 %' }]} /></Stack>
    <Tabs defaultValue="b"><Tabs.List><Tabs.Tab value="a">A</Tabs.Tab><Tabs.Tab value="b">B</Tabs.Tab></Tabs.List><Tabs.Panel value="b">In B</Tabs.Panel></Tabs>
    <Accordion defaultValue="x"><Accordion.Item value="x"><Accordion.Control>X</Accordion.Control><Accordion.Panel>In X</Accordion.Panel></Accordion.Item></Accordion>
    <Stepper active={1}><Stepper.Step label="1" /><Stepper.Step label="2" /></Stepper><Timeline active={0}><Timeline.Item title="t" /></Timeline><SegmentedControl data={['a', 'b']} />
    <Progress value={30} striped /><RingProgress sections={[{ value: 40, color: 'cyan' }]} label="40" /><Pagination total={10} defaultValue={5} /><Code block>{'a < b'}</Code>
    <Table striped data={{ head: ['a', 'b'], body: [[1, 2], [3, 4]] }} />
  </MantineProvider>,
)
