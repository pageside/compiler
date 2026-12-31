import { createCache, extractStyle, StyleProvider } from '@ant-design/cssinjs'
import { Alert, Avatar, Badge, Breadcrumb, Button, Card, Checkbox, Collapse, ConfigProvider, DatePicker, Descriptions, Flex, Form, Input, InputNumber, Menu, Pagination, Progress, Radio, Rate, Result, Segmented, Select, Skeleton, Slider, Statistic, Steps, Switch, Table, Tabs, Tag, theme, Timeline, Tree, Typography } from 'antd'
import dayjs from 'dayjs'
import sv from 'antd/locale/sv_SE'
import { renderToString } from 'react-dom/server.browser'

const cache = createCache()
const rows = Array.from({ length: 23 }, (_, key) => ({ key, name: `Order ${key}`, total: key * 12.5 }))

html = renderToString(
  <StyleProvider cache={cache}>
    <ConfigProvider locale={sv} theme={{ algorithm: [theme.darkAlgorithm, theme.compactAlgorithm], token: { colorPrimary: '#0a7', borderRadius: 3 } }}>
      <Menu mode="inline" defaultOpenKeys={['a']} items={[{ key: 'a', label: 'A', children: [{ key: 'b', label: 'B' }] }, { type: 'divider' }, { key: 'c', label: 'C', disabled: true }]} />
      <Breadcrumb items={[{ title: 'Home', href: '/' }, { title: 'Orders' }]} />
      <Table dataSource={rows} pagination={{ pageSize: 10, current: 2 }} rowSelection={{ selectedRowKeys: [11] }} columns={[{ title: 'Name', dataIndex: 'name', sorter: true }, { title: 'Total', dataIndex: 'total', align: 'right', render: (v: number) => v.toFixed(2) }]} />
      <Form layout="vertical" initialValues={{ name: 'Åsa', on: true, day: dayjs('2026-01-02') }}>
        <Form.Item name="name" label="Name" rules={[{ required: true }]}><Input prefix="@" allowClear showCount maxLength={20} /></Form.Item>
        <Form.Item name="day" label="Day"><DatePicker /></Form.Item>
        <Form.Item name="on" valuePropName="checked"><Checkbox>On</Checkbox></Form.Item>
        <Select mode="multiple" defaultValue={['a']} options={[{ value: 'a', label: 'A' }, { value: 'b', label: 'B' }]} /><InputNumber defaultValue={1234.5} precision={2} />
      </Form>
      <Flex gap="small" wrap><Button type="primary" danger>Remove</Button><Button loading>Wait</Button><Tag color="magenta">m</Tag><Badge count={120} dot={false}><Avatar shape="square">U</Avatar></Badge></Flex>
      <Tabs items={[{ key: '1', label: 'One', children: 'First' }, { key: '2', label: 'Two' }]} /><Collapse defaultActiveKey="1" items={[{ key: '1', label: 'Open', children: 'In it' }]} />
      <Progress percent={42} /><Progress type="circle" percent={75} /><Slider range defaultValue={[20, 50]} marks={{ 0: '0', 100: '100' }} /><Rate allowHalf defaultValue={2.5} /><Switch defaultChecked />
      <Steps current={1} items={[{ title: 'a' }, { title: 'b' }, { title: 'c' }]} /><Timeline items={[{ content: 'x' }, { content: 'y', color: 'red' }]} /><Segmented options={['Day', 'Week']} />
      <Radio.Group defaultValue={1} options={[{ value: 1, label: 'x' }, { value: 2, label: 'y' }]} /><Pagination total={500} defaultCurrent={6} showSizeChanger />
      <Descriptions title="Of it" bordered items={[{ key: 'a', label: 'A', children: '1' }]} /><Statistic title="Sum" value={1128893.126} precision={2} /><Skeleton active avatar />
      <Card title="Card" extra="more"><Alert showIcon type="info" title="Note" /></Card><Result status="404" title="404" /><Typography.Paragraph copyable>Copy <Typography.Text code>it</Typography.Text></Typography.Paragraph>
      <Tree defaultExpandAll checkable treeData={[{ key: '0', title: '0', children: [{ key: '0-0', title: '0-0' }] }]} />
    </ConfigProvider>
  </StyleProvider>,
) + extractStyle(cache)
