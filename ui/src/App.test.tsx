import { fireEvent, render, screen, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { HomeView } from './App'
import { emptyHome, homeReducer, type HomeState } from './lib/homeState'
import type { DeviceSnapshot, HomeConfig } from './lib/types'
import { describeAction, describeMatch } from './pages/AutomationsPage'
import { niceTicks } from './components/charts/useSize'
import { LineChart } from './components/charts/LineChart'
import { BarChart } from './components/charts/BarChart'
import { formatMoney, formatPower } from './lib/format'

const updateDevice = vi.fn((..._args: unknown[]) => Promise.resolve({}))
const saveRoom = vi.fn((..._args: unknown[]) => Promise.resolve({}))
const deleteRoom = vi.fn((..._args: unknown[]) => Promise.resolve())
const deleteDevice = vi.fn((..._args: unknown[]): Promise<void> => Promise.resolve())
const deviceUsages = vi.fn((..._args: unknown[]): Promise<{ id: string; name: string }[]> => Promise.resolve([]))
const saveAutomation = vi.fn((..._args: unknown[]): Promise<unknown> => Promise.resolve({}))
vi.mock('./lib/api', () => ({
  ApiError: class extends Error {
    constructor(
      message: string,
      readonly status: number,
    ) {
      super(message)
    }
  },
  api: {
    updateDevice: (...args: unknown[]) => updateDevice(...args),
    saveRoom: (...args: unknown[]) => saveRoom(...args),
    deleteRoom: (...args: unknown[]) => deleteRoom(...args),
    deleteDevice: (...args: unknown[]) => deleteDevice(...args),
    saveAutomation: (...args: unknown[]) => saveAutomation(...args),
    energy: () => Promise.reject(new Error('offline')),
    history: () => Promise.resolve({ points: [] }),
    automations: () => Promise.resolve([]),
    deviceUsages: (...args: unknown[]) => deviceUsages(...args),
    home: () => Promise.reject(new Error('n/a')),
    mqttTraffic: () =>
      Promise.resolve({
        capacity: 400,
        messages: [
          { seq: 1, time: '2026-12-18T10:00:00Z', direction: 'in', topic: 'hall/sensor/temp/state', payload: '21.4', retained: false },
          { seq: 2, time: '2026-12-18T10:00:01Z', direction: 'in', topic: 'homeassistant/sensor/hall/temp/config', payload: '{}', retained: true },
        ],
      }),
  },
}))

const lamp: DeviceSnapshot = {
  descriptor: {
    id: 'tasmota:lamp',
    name: 'Sonoff Basic',
    adapterId: 'tasmota',
    capabilities: [{ id: 'relay:on_off', kind: 'on_off', component: 'relay', writable: true }],
    metadata: {},
  },
  online: true,
  lastSeen: '2026-12-18T10:00:00Z',
  state: { 'relay:on_off': false },
}
const sensor: DeviceSnapshot = {
  descriptor: {
    id: 'mqtt:sensor',
    name: 'Hall sensor',
    adapterId: 'mqtt',
    capabilities: [
      { id: 'temp:measurement', kind: 'measurement', component: 'temp', writable: false, unit: '°C', deviceClass: 'temperature' },
      { id: 'pressure:measurement', kind: 'measurement', component: 'pressure', writable: false, unit: 'hPa', deviceClass: 'atmospheric_pressure' },
      { id: 'wifi_signal:measurement', kind: 'measurement', component: 'wifi_signal', writable: false, unit: 'dBm', deviceClass: 'signal_strength' },
      { id: 'uptime:measurement', kind: 'measurement', component: 'uptime', writable: false, unit: 's', deviceClass: 'duration' },
    ],
    metadata: { topic: 'hall', 'name.pressure': 'Air pressure' },
  },
  online: true,
  lastSeen: '2026-12-18T10:00:00Z',
  state: { 'temp:measurement': 21.4, 'pressure:measurement': 1013, 'wifi_signal:measurement': -64, 'uptime:measurement': 3720 },
}

const config = (adopted: boolean, rooms: Record<string, string> = {}): HomeConfig => ({
  ...emptyHome.config,
  rooms: [{ id: 'kitchen', name: 'Kitchen', icon: 'chef', order: 0 }],
  devices: {
    'tasmota:lamp': { name: 'Counter lights', roomId: 'kitchen', adopted, favourite: false, componentNames: {} },
    'mqtt:sensor': { roomId: rooms['mqtt:sensor'], adopted: true, favourite: false, componentNames: {} },
  },
})

function homeWith(adopted = true, rooms: Record<string, string> = {}): HomeState {
  let s = homeReducer(emptyHome, { type: 'snapshot', devices: [lamp, sensor] })
  s = homeReducer(s, { type: 'config', config: config(adopted, rooms) })
  return s
}

beforeEach(() => {
  window.location.hash = ''
  updateDevice.mockClear()
  saveRoom.mockClear()
  deleteRoom.mockClear()
  deleteDevice.mockClear()
  saveAutomation.mockClear()
})

describe('HomeView', () => {
  it('shows rooms as cards with climate and device chips', () => {
    render(<HomeView home={homeWith(true, { 'mqtt:sensor': 'kitchen' })} status="live" onCommand={() => {}} />)
    const kitchen = screen.getByRole('region', { name: 'Kitchen' })
    expect(within(kitchen).getByRole('button', { name: 'Open Counter lights' })).toBeInTheDocument()
    expect(within(kitchen).getByRole('button', { name: 'Open Hall sensor' })).toBeInTheDocument()
    expect(kitchen).toHaveTextContent('21,4°')
    expect(screen.getByLabelText('House status')).toHaveTextContent('2 of 2 online')
    expect(screen.getByRole('status', { name: 'Connection' })).toHaveTextContent(/live/i)
  })

  it('opens a room panel with its devices and goes back to the overview', () => {
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    expect(screen.getByLabelText('House overview')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Show Kitchen' }))
    const panel = screen.getByRole('region', { name: 'Kitchen details' })
    expect(within(panel).getByRole('button', { name: 'Open Counter lights' })).toBeInTheDocument()
    expect(within(panel).getByText('Online')).toBeInTheDocument()
    fireEvent.click(within(panel).getByRole('button', { name: 'Back to house overview' }))
    expect(screen.queryByRole('region', { name: 'Kitchen details' })).not.toBeInTheDocument()
  })

  it('hides offline devices that are in no room', () => {
    const h = homeReducer(homeWith(), { type: 'availability_changed', deviceId: 'mqtt:sensor', online: false, timestamp: '2026-12-18T10:01:00Z' })
    render(<HomeView home={h} status="live" onCommand={() => {}} />)
    expect(screen.queryByRole('button', { name: 'Open Hall sensor' })).not.toBeInTheDocument()
    // The pill still counts every device, like the Network page.
    expect(screen.getByLabelText('House status')).toHaveTextContent('1 of 2 online')
  })

  it('places unplaced devices in suggested rooms, creating missing rooms', async () => {
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: /Place 1 in suggested rooms/ }))
    await vi.waitFor(() => expect(updateDevice).toHaveBeenCalledWith('mqtt:sensor', { roomId: 'hallway' }))
    expect(saveRoom).toHaveBeenCalledWith(expect.objectContaining({ id: 'hallway', name: 'Hallway' }))
    expect(updateDevice).not.toHaveBeenCalledWith('tasmota:lamp', expect.anything())
  })

  it('toggles a device from its room chip', () => {
    const onCommand = vi.fn()
    render(<HomeView home={homeWith()} status="live" onCommand={onCommand} />)
    fireEvent.click(within(screen.getByRole('region', { name: 'Kitchen' })).getByRole('switch', { name: 'Counter lights power' }))
    expect(onCommand).toHaveBeenCalledWith('tasmota:lamp', 'relay:on_off', true)
  })

  it('offers new devices in the discovery tray and adds them to a room', () => {
    render(<HomeView home={homeWith(false)} status="live" onCommand={() => {}} />)
    const tray = screen.getByRole('region', { name: 'New devices' })
    expect(tray).toHaveTextContent('1 new device found')
    fireEvent.change(within(tray).getByLabelText('Room for Counter lights'), { target: { value: 'kitchen' } })
    fireEvent.click(within(tray).getByRole('button', { name: 'Add Counter lights' }))
    expect(updateDevice).toHaveBeenCalledWith('tasmota:lamp', { adopted: true, roomId: 'kitchen' })
  })

  it('opens the device drawer with controls and history', async () => {
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: 'Open Hall sensor' }))
    const drawer = screen.getByRole('dialog', { name: 'Hall sensor details' })
    expect(within(drawer).getByLabelText('Room')).toBeInTheDocument()
    expect(await within(drawer).findByRole('img', { name: /^Temperature, latest 21.4/ })).toBeInTheDocument()
    fireEvent.click(within(drawer).getByRole('button', { name: 'Close' }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('navigates between pages and switches theme', () => {
    render(<HomeView home={homeWith()} status="reconnecting" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: /devices/i }))
    expect(window.location.hash).toBe('#/devices')
    expect(screen.getByRole('heading', { level: 1, name: 'Devices' })).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Switch to light theme' }))
    expect(document.documentElement.dataset.theme).toBe('light')
  })
})

describe('automation sentences', () => {
  it('reads like plain English', () => {
    const h = homeWith()
    expect(describeMatch(h, { deviceId: 'mqtt:sensor', capabilityId: 'temp:measurement', above: 25 })).toBe('Hall sensor temp rises above 25 °C')
    expect(describeAction(h, { deviceId: 'tasmota:lamp', capabilityId: 'relay:on_off', value: true, delayMs: 5000 })).toBe('turn on Counter lights after 5s')
  })
})

describe('charts', () => {
  it('picks round axis ticks', () => {
    expect(niceTicks(0, 37)).toEqual([0, 10, 20, 30, 40])
    expect(niceTicks(18.2, 23.9)).toEqual([18, 20, 22, 24])
  })

  it('draws a line chart and an empty state', () => {
    const { rerender } = render(<LineChart points={[]} label="Temp" formatValue={String} />)
    expect(screen.getByText('No history yet')).toBeInTheDocument()
    rerender(<LineChart points={[{ t: 0, v: 1 }, { t: 60_000, v: 3 }]} label="Temp" formatValue={(v) => `${v} °C`} />)
    expect(screen.getByRole('img', { name: 'Temp, latest 3 °C' })).toBeInTheDocument()
  })

  it('labels each bar for screen readers', () => {
    render(<BarChart bars={[{ key: 'a', label: 'Mon', value: 2 }, { key: 'b', label: 'Tue', value: 5 }]} label="Daily kWh" formatValue={(v) => `${v} kWh`} />)
    expect(screen.getByLabelText('Tue: 5 kWh')).toBeInTheDocument()
  })
})

describe('formatting', () => {
  it('formats rands and watts', () => {
    expect(formatMoney(12.5)).toMatch(/R\s?12[,.]50/)
    expect(formatPower(60)).toBe('60 W')
    expect(formatPower(3000)).toBe('3,0 kW')
  })
})

describe('small numbers', () => {
  it('keeps tiny kWh readable', async () => {
    const { formatKwh } = await import('./lib/format')
    const { formatTick } = await import('./components/charts/useSize')
    expect(formatKwh(0.0021)).toBe('0,002 kWh')
    expect(formatKwh(2.345)).toBe('2,35 kWh')
    const labels = niceTicks(0, 0.0021).map(formatTick)
    expect(new Set(labels).size).toBe(labels.length)
    expect(labels).toContain('0,002')
  })
})

describe('names and rooms', () => {
  it('prettifies raw firmware names but keeps human ones', async () => {
    const { prettyName } = await import('./lib/homeState')
    expect(prettyName('led-strip')).toBe('LED strip')
    expect(prettyName('hallway-sensor')).toBe('Hallway sensor')
    expect(prettyName('garage_pi')).toBe('Garage Pi')
    expect(prettyName('co2_monitor')).toBe('CO2 monitor')
    expect(prettyName('Lounge LED Strip')).toBe('Lounge LED Strip')
  })

  it('suggests rooms from the reported area or the device name', async () => {
    const { suggestRoom } = await import('./lib/rooms')
    const h = homeWith()
    expect(suggestRoom(h, 'mqtt:sensor')).toEqual({ roomId: 'hallway', name: 'Hallway', icon: 'home', exists: false })
    const withArea = homeReducer(h, { type: 'device_added', device: { ...sensor.descriptor, metadata: { area: 'Kitchen' } }, timestamp: 't' })
    expect(suggestRoom(withArea, 'mqtt:sensor')).toMatchObject({ roomId: 'kitchen', exists: true })
    const lounge = homeReducer(h, { type: 'device_added', device: { ...sensor.descriptor, id: 'x', name: 'Lounge Bulb' }, timestamp: 't' })
    expect(suggestRoom(lounge, 'x')).toMatchObject({ roomId: 'living-room', name: 'Living room' })
  })
})

describe('device information', () => {
  it('shows every reading of a room and the Wi-Fi health of its devices', () => {
    render(<HomeView home={homeWith(true, { 'mqtt:sensor': 'kitchen' })} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: 'Show Kitchen' }))
    const panel = screen.getByRole('region', { name: 'Kitchen details' })
    expect(within(panel).getByText('Air pressure')).toBeInTheDocument()
    expect(within(panel).getByText(/^1.?013 hPa$/)).toBeInTheDocument()
    expect(within(panel).getByRole('img', { name: 'Wi-Fi Good, -64 dBm' })).toBeInTheDocument()
    // Diagnostics are not listed as room readings.
    expect(within(panel).queryByText('Wifi signal')).not.toBeInTheDocument()
  })

  it('puts diagnostics in the drawer apart from readings', () => {
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getAllByRole('button', { name: 'Open Hall sensor' })[0])
    const drawer = screen.getByRole('dialog', { name: 'Hall sensor details' })
    expect(within(drawer).getByRole('img', { name: 'Wi-Fi Good, -64 dBm' })).toBeInTheDocument()
    expect(within(drawer).getByText('1 h 2 min')).toBeInTheDocument()
    // The reading tile and the history chip both use the part's own name.
    expect(within(drawer).getByText('Air pressure', { selector: '.reading-tile span' })).toBeInTheDocument()
    expect(within(drawer).getByRole('tab', { name: 'Air pressure' })).toBeInTheDocument()
    expect(within(drawer).getByRole('tab', { name: 'Uptime' })).toBeInTheDocument()
  })

  it('lists devices and live MQTT traffic on the Network page', async () => {
    window.location.hash = '#/network'
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    expect(screen.getByRole('heading', { level: 1, name: 'Network' })).toBeInTheDocument()
    const table = screen.getByRole('region', { name: 'Devices on the network' })
    expect(within(table).getByRole('button', { name: 'Open Hall sensor' })).toHaveTextContent('1 h 2 min')
    const log = await screen.findByRole('log', { name: 'Messages' })
    expect(await within(log).findByText('hall/sensor/temp/state')).toBeInTheDocument()
    expect(within(log).getByRole('button', { name: 'Hall sensor' })).toBeInTheDocument()
    expect(within(log).queryByText(/homeassistant/)).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('checkbox', { name: /Hide discovery/ }))
    expect(within(log).getByText('homeassistant/sensor/hall/temp/config')).toBeInTheDocument()
  })

  it('formats uptime and signal strength', async () => {
    const { formatUptime, signalBars } = await import('./lib/devices')
    expect(formatUptime(42)).toBe('42 s')
    expect(formatUptime(3720)).toBe('1 h 2 min')
    expect(formatUptime(93784)).toBe('1 d 2 h')
    expect([-50, -64, -70, -80, -90].map(signalBars)).toEqual([4, 3, 2, 1, 0])
  })
})

describe('QA fixes', () => {
  it('renders the device drawer above the app shell and forgets a device after confirming', async () => {
    const onForgotten = vi.fn()
    const { container } = render(<HomeView home={homeWith()} status="live" onCommand={() => {}} onDeviceForgotten={onForgotten} />)
    fireEvent.click(screen.getAllByRole('button', { name: 'Open Hall sensor' })[0])
    const drawer = screen.getByRole('dialog', { name: 'Hall sensor details' })
    // Portalled to <body>, outside the shell's stacking context.
    expect(container.contains(drawer)).toBe(false)
    expect(within(drawer).getByText('Connects via')).toBeInTheDocument()
    expect(within(drawer).getByText(/^MQTT/)).toBeInTheDocument()
    fireEvent.click(within(drawer).getByRole('button', { name: 'Forget Hall sensor' }))
    expect(deleteDevice).not.toHaveBeenCalled()
    fireEvent.click(within(drawer).getByRole('button', { name: 'Forget device' }))
    await vi.waitFor(() => expect(onForgotten).toHaveBeenCalledWith('mqtt:sensor'))
    expect(deleteDevice).toHaveBeenCalledWith('mqtt:sensor')
  })

  it('shows unknown values of an offline device as a dash', () => {
    const bulb: DeviceSnapshot = {
      descriptor: {
        id: 'mqtt:bulb',
        name: 'Bulb',
        adapterId: 'mqtt',
        capabilities: [
          { id: 'light:on_off', kind: 'on_off', component: 'light', writable: true },
          { id: 'light:brightness', kind: 'brightness', component: 'light', writable: true },
          { id: 'light:color_rgb', kind: 'color_rgb', component: 'light', writable: true },
        ],
        metadata: {},
      },
      online: false,
      lastSeen: '2026-12-18T10:00:00Z',
      state: {},
    }
    let h = homeReducer(emptyHome, { type: 'snapshot', devices: [bulb] })
    h = homeReducer(h, { type: 'config', config: { ...emptyHome.config, devices: { 'mqtt:bulb': { adopted: true, favourite: false, componentNames: {}, roomId: 'kitchen' } }, rooms: [{ id: 'kitchen', name: 'Kitchen', icon: 'chef', order: 0 }] } })
    render(<HomeView home={h} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: 'Open Bulb' }))
    const drawer = screen.getByRole('dialog', { name: 'Bulb details' })
    expect(within(drawer).getByText('—')).toBeInTheDocument()
    expect(within(drawer).getByRole('button', { name: 'Set colour #ffffff' })).toBeDisabled()
  })

  it('sends a custom colour once the user stops dragging', async () => {
    vi.useFakeTimers()
    try {
      const { ColorPicker } = await import('./components/Controls')
      const onChange = vi.fn()
      render(<ColorPicker label="Colour" value="#ffffff" onChange={onChange} />)
      const input = screen.getByLabelText('Colour custom')
      fireEvent.change(input, { target: { value: '#ff0000' } })
      fireEvent.change(input, { target: { value: '#ff0011' } })
      fireEvent.change(input, { target: { value: '#ff0022' } })
      expect(onChange).not.toHaveBeenCalled()
      vi.advanceTimersByTime(300)
      expect(onChange).toHaveBeenCalledTimes(1)
      expect(onChange).toHaveBeenCalledWith('#ff0022')
    } finally {
      vi.useRealTimers()
    }
  })

  it('adds a room with a unique id after the last one and asks before deleting', async () => {
    window.location.hash = '#/settings'
    const h = homeReducer(homeWith(), {
      type: 'config',
      config: { ...config(true), rooms: [{ id: 'kitchen', name: 'Kitchen', icon: 'chef', order: 4 }] },
    })
    render(<HomeView home={h} status="live" onCommand={() => {}} />)
    expect(screen.getByText('1 device')).toBeInTheDocument()
    // Same name (ignoring case) is refused before it reaches the hub.
    fireEvent.change(screen.getByLabelText('New room name'), { target: { value: 'kitchen' } })
    fireEvent.click(screen.getByRole('button', { name: /Add/ }))
    expect(await screen.findByRole('alert')).toHaveTextContent('already a room called')
    expect(saveRoom).not.toHaveBeenCalled()
    fireEvent.change(screen.getByLabelText('New room name'), { target: { value: 'Kitchen!' } })
    fireEvent.click(screen.getByRole('button', { name: /Add/ }))
    await vi.waitFor(() => expect(saveRoom).toHaveBeenCalledWith({ id: 'kitchen-2', name: 'Kitchen!', icon: 'home', order: 5 }))

    saveRoom.mockRejectedValueOnce(new Error('a room needs a name'))
    fireEvent.change(screen.getByLabelText('New room name'), { target: { value: 'Study' } })
    fireEvent.click(screen.getByRole('button', { name: /Add/ }))
    expect(await screen.findByRole('alert')).toHaveTextContent('a room needs a name')

    fireEvent.click(screen.getByRole('button', { name: 'Delete Kitchen' }))
    expect(deleteRoom).not.toHaveBeenCalled()
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await vi.waitFor(() => expect(deleteRoom).toHaveBeenCalledWith('kitchen'))
  })

  it('blocks saving an automation with an empty condition and shows hub errors inline', async () => {
    window.location.hash = '#/automations'
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Create your first automation' }))
    const editor = screen.getByRole('dialog', { name: 'New automation' })
    fireEvent.change(within(editor).getByPlaceholderText('Hallway motion light'), { target: { value: 'Night' } })
    fireEvent.change(within(editor).getByLabelText('Trigger device'), { target: { value: 'tasmota:lamp' } })
    fireEvent.change(within(editor).getByLabelText('Action 1 device'), { target: { value: 'tasmota:lamp' } })
    fireEvent.click(within(editor).getByRole('button', { name: '+ Add a condition' }))
    fireEvent.click(within(editor).getByRole('button', { name: 'Save automation' }))
    expect(saveAutomation).not.toHaveBeenCalled()
    expect(within(editor).getByRole('alert')).toHaveTextContent(/condition/)
    fireEvent.click(within(editor).getByRole('button', { name: 'Remove condition 1' }))
    saveAutomation.mockRejectedValueOnce(new Error('an automation needs at least one action'))
    fireEvent.click(within(editor).getByRole('button', { name: 'Save automation' }))
    expect(await within(editor).findByText(/an automation needs at least one action/)).toBeInTheDocument()
    expect(saveAutomation).toHaveBeenCalledWith(expect.objectContaining({ id: 'night', name: 'Night' }))
  })

  it('keeps the phone bottom bar to five items with the rest under More', () => {
    render(<HomeView home={homeWith()} status="live" onCommand={() => {}} />)
    fireEvent.click(screen.getByRole('button', { name: 'More' }))
    const sheet = screen.getByRole('dialog', { name: 'More pages' })
    fireEvent.click(within(sheet).getByRole('button', { name: 'Activity' }))
    expect(window.location.hash).toBe('#/activity')
    expect(screen.queryByRole('dialog', { name: 'More pages' })).not.toBeInTheDocument()
  })
})
